using System.Text.Json;
using System.Text.Json.Nodes;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Semantic validation shared by settings load, restore, import and save paths.
/// Null collections are normalized; structural errors block writes instead of
/// being silently "fixed", so legacy data is never rewritten without the user's
/// explicit action.
/// </summary>
public static class SettingsValidator
{
    /// <summary>Minimum selectable local port (the HTTP inbound uses port + 1).</summary>
    public const int MinPort = 1024;

    /// <summary>Maximum selectable local port; the HTTP inbound needs port + 1.</summary>
    public const int MaxPort = 65534;

    public static SettingsValidationResult ValidateAndNormalize(AppSettings candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        candidate.Normalize();

        var warnings = new List<SettingsValidationIssue>();
        var errors = new List<SettingsValidationIssue>();

        if (candidate.Port is < MinPort or > MaxPort)
        {
            errors.Add(new SettingsValidationIssue(
                "Settings.PortOutOfRange", nameof(candidate.Port),
                $"Port must be between {MinPort} and {MaxPort} (HTTP inbound uses port + 1)."));
        }

        if (candidate.SubscriptionAutoUpdateMinutes < 0)
        {
            errors.Add(new SettingsValidationIssue(
                "Settings.SubscriptionIntervalNegative", nameof(candidate.SubscriptionAutoUpdateMinutes),
                "Subscription update interval cannot be negative."));
        }

        if (candidate.AutoPingMinutes < 0)
        {
            errors.Add(new SettingsValidationIssue(
                "Settings.AutoPingIntervalNegative", nameof(candidate.AutoPingMinutes),
                "Auto-ping interval cannot be negative."));
        }

        if (candidate.TunEnabled)
        {
            warnings.Add(new SettingsValidationIssue(
                "Settings.TunReserved", nameof(candidate.TunEnabled),
                "TUN is reserved and not implemented; the flag has no effect."));
        }

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in candidate.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.NodeIdMissing", nameof(candidate.Nodes), "A node has an empty id."));
            }
            else if (!nodeIds.Add(node.Id))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.NodeIdDuplicate", nameof(candidate.Nodes), $"Duplicate node id '{node.Id}'."));
            }

            if (string.IsNullOrWhiteSpace(node.Address))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.NodeAddressMissing", nameof(candidate.Nodes),
                    $"Node '{node.Name ?? node.Id}' has no address."));
            }

            if (node.Port is < 1 or > 65535)
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.NodePortOutOfRange", nameof(candidate.Nodes),
                    $"Node '{node.Name ?? node.Id}' has an invalid port {node.Port}."));
            }

            if (string.IsNullOrWhiteSpace(node.Type) || !ProxyCapabilities.IsSupported(node.Type))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.NodeTypeUnsupported", nameof(candidate.Nodes),
                    $"Node '{node.Name ?? node.Id}' uses unsupported type '{node.Type}'."));
            }
        }

        if (!string.IsNullOrEmpty(candidate.SelectedNodeId) && !nodeIds.Contains(candidate.SelectedNodeId))
        {
            warnings.Add(new SettingsValidationIssue(
                "Settings.SelectedNodeMissing", nameof(candidate.SelectedNodeId),
                "The selected node id does not match any saved node."));
        }

        var feedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feed in candidate.Subscriptions)
        {
            if (string.IsNullOrWhiteSpace(feed.Id) || !feedIds.Add(feed.Id))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.SubscriptionIdInvalid", nameof(candidate.Subscriptions),
                    $"Subscription '{feed.Name ?? feed.Url ?? "?"}' has a missing or duplicate id."));
            }

            if (!string.IsNullOrWhiteSpace(feed.Url)
                && (!Uri.TryCreate(feed.Url.Trim(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.SubscriptionUrlInvalid", nameof(candidate.Subscriptions),
                    $"Subscription '{feed.Name ?? "?"}' has a non-http(s) URL."));
            }
        }

        var ruleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in candidate.ProcessRules)
        {
            if (string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                errors.Add(new SettingsValidationIssue(
                    "Settings.RuleNameMissing", nameof(candidate.ProcessRules),
                    "A process rule has an empty process name."));
            }
            else if (!ruleNames.Add(rule.ProcessName.Trim()))
            {
                warnings.Add(new SettingsValidationIssue(
                    "Settings.RuleDuplicate", nameof(candidate.ProcessRules),
                    $"Duplicate process rule for '{rule.ProcessName}'."));
            }
        }

        return new SettingsValidationResult(candidate, warnings, errors);
    }
}

/// <summary>
/// Deep, reflection-free settings snapshot used by the persistence queue so a
/// save never enumerates lists that another thread is mutating.
/// </summary>
public static class SettingsSnapshot
{
    public static AppSettings Capture(AppSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var json = JsonSerializer.Serialize(source, AppJsonSerializerContext.Default.AppSettings);
        return JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings) ?? new AppSettings();
    }
}
