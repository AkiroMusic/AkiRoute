using System.Text.Json.Nodes;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Canonicalizes imported/stored nodes before fingerprinting or config
/// generation. Legacy documents stored the VMess cipher in <c>security</c> and a
/// separate TLS flag; this maps both spellings onto one contract so the same
/// logical node imported from a share link or Clash gets the same identity and
/// the same engine output.
/// </summary>
public static class ProxyNodeNormalizer
{
    public static ProxyNode Normalize(ProxyNode source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var node = new ProxyNode
        {
            Id = source.Id,
            Name = source.Name,
            Type = source.Type?.Trim().ToLowerInvariant(),
            Address = source.Address?.Trim(),
            Port = source.Port,
            PingMs = source.PingMs,
            IsSelected = source.IsSelected,
            RawConfig = source.RawConfig,
            SourceSubscriptionId = source.SourceSubscriptionId,
            ExtraParams = CloneParams(source.ExtraParams),
        };

        NormalizeParams(node);
        return node;
    }

    private static void NormalizeParams(ProxyNode node)
    {
        if (node.ExtraParams is null)
        {
            return;
        }

        var p = node.ExtraParams;
        foreach (var key in p.Keys.ToList())
        {
            var value = p[key];
            if (value is JsonValue json && json.TryGetValue<string>(out var text) && text.Length == 0)
            {
                p.Remove(key);
            }
        }

        CanonicalBool(p, "allowInsecure");
        CanonicalBool(p, "insecure");
        CanonicalBool(p, "tls");

        if (p.TryGetValue("alterId", out var alterId) && TryInt(alterId, out var numericAlterId))
        {
            p["alterId"] = JsonValue.Create(numericAlterId);
        }

        if (node.Type == "vmess")
        {
            var cipher = Str(p, "cipher");
            var security = Str(p, "security");
            if (string.IsNullOrEmpty(cipher))
            {
                cipher = string.IsNullOrEmpty(security) || security is "tls" or "none" ? "auto" : security;
            }

            var tls = Bool(p, "tls") ?? string.Equals(security, "tls", StringComparison.Ordinal);
            p["cipher"] = JsonValue.Create(cipher);
            p["security"] = JsonValue.Create(tls ? "tls" : "none");
            p.Remove("tls");
        }
        else if (node.Type == "vless")
        {
            // Clash marks TLS with a bool; fold it into the security field.
            if (Bool(p, "tls") is bool vlessTls
                && string.IsNullOrEmpty(Str(p, "security")))
            {
                p["security"] = JsonValue.Create(vlessTls ? "tls" : "none");
            }
            p.Remove("tls");
        }
    }

    private static void CanonicalBool(Dictionary<string, JsonNode> p, string key)
    {
        if (!p.TryGetValue(key, out var value) || value is not JsonValue json)
        {
            return;
        }

        bool? flag = null;
        if (json.TryGetValue<bool>(out var b))
        {
            flag = b;
        }
        else if (json.TryGetValue<string>(out var text))
        {
            flag = text.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || text.Equals("1", StringComparison.Ordinal);
        }
        else if (json.TryGetValue<int>(out var i))
        {
            flag = i != 0;
        }

        if (flag is true)
        {
            p[key] = JsonValue.Create(true);
        }
        else if (flag is false)
        {
            p.Remove(key);
        }
    }

    private static bool TryInt(JsonNode? value, out int result)
    {
        result = 0;
        if (value is not JsonValue json)
        {
            return false;
        }
        if (json.TryGetValue<int>(out result))
        {
            return true;
        }
        if (json.TryGetValue<string>(out var text)
            && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out result))
        {
            return true;
        }
        return false;
    }

    private static string? Str(Dictionary<string, JsonNode> p, string key) =>
        p.TryGetValue(key, out var node) && node is JsonValue json && json.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool? Bool(Dictionary<string, JsonNode> p, string key)
    {
        if (!p.TryGetValue(key, out var node) || node is not JsonValue json)
        {
            return null;
        }
        if (json.TryGetValue<bool>(out var flag))
        {
            return flag;
        }
        return null;
    }

    private static Dictionary<string, JsonNode>? CloneParams(Dictionary<string, JsonNode>? source)
    {
        if (source is null)
        {
            return null;
        }

        var copy = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var pair in source)
        {
            copy[pair.Key] = pair.Value is null ? JsonValue.Create((object?)null)! : pair.Value.DeepClone();
        }
        return copy;
    }
}
