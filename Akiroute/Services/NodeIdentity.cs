using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Canonical subscription identity. Only scheme, IDN host and the default port
/// are normalized; path and query stay byte-for-byte case-sensitive (providers
/// embed tokens there) and query order is preserved.
/// </summary>
public static class SubscriptionIdentity
{
    /// <summary>Builds the canonical key, or false for invalid/non-http(s) URLs.</summary>
    public static bool TryGetKey(string? url, out string key)
    {
        key = string.Empty;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        // Credentials and fragments are never part of a subscription identity.
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        key = $"{uri.Scheme.ToLowerInvariant()}://{host}{port}{uri.PathAndQuery}";
        return true;
    }

    /// <summary>True when the URL is an http(s) feed with no embedded userinfo/fragment.</summary>
    public static bool IsValid(string? url) => TryGetKey(url, out _);
}

/// <summary>
/// Configuration identity. The fingerprint is canonicalized first (legacy VMess
/// cipher/TLS spellings, truthy insecure flags), so the same logical node from a
/// share link and from Clash produces the same identity.
/// </summary>
public static class NodeIdentity
{
    /// <summary>SHA-256 over type, case-folded address, port and every param.</summary>
    public static string ConfigurationFingerprint(ProxyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var normalized = ProxyNodeNormalizer.Normalize(node);

        var parameters = new JsonObject();
        if (normalized.ExtraParams is not null)
        {
            foreach (var pair in normalized.ExtraParams.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                parameters[pair.Key] = pair.Value?.DeepClone();
            }
        }

        var payload = new JsonObject
        {
            ["type"] = normalized.Type,
            ["address"] = normalized.Address?.ToLowerInvariant(),
            ["port"] = normalized.Port,
            ["params"] = parameters,
        }.ToJsonString();

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>Source-scoped identity: manual nodes and each feed own their entries.</summary>
    public static string ScopedKey(string? sourceSubscriptionId, ProxyNode node) =>
        (sourceSubscriptionId ?? "manual") + "|" + ConfigurationFingerprint(node);
}
