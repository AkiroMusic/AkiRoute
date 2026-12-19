using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Parses raw proxy subscription text into <see cref="ProxyNode"/> entries.
/// Supports ss, vmess, vless, trojan, and hysteria2 (aliased as "hy2") links,
/// one per whitespace-separated token. Malformed or unsupported links
/// (including tuic — the bundled engine has no TUIC outbound) are skipped —
/// parsing user-supplied input never throws.
/// </summary>
public static partial class NodeLinkParser
{
    /// <summary>
    /// Parses every link in <paramref name="rawText"/> into nodes. Direct links
    /// (separated by any whitespace) are tried first; when none parse, the whole
    /// input is treated as a Base64 subscription body — whitespace is stripped,
    /// the compact string is decoded, and the decoded links are parsed. Malformed
    /// or unsupported links are skipped silently; an empty result never throws.
    /// </summary>
    /// <returns>Valid nodes in order of appearance.</returns>
    public static List<ProxyNode> Parse(string rawText) => ParseDetailed(rawText).Nodes;

    /// <summary>Maximum accepted import text size (UTF-8 bytes).</summary>
    internal const int MaxImportBytes = 8 * 1024 * 1024;

    /// <summary>Maximum accepted nodes per import/feed.</summary>
    internal const int MaxNodesPerImport = 10_000;

    /// <summary>Maximum recorded warnings per import.</summary>
    internal const int MaxWarnings = 100;

    /// <summary>
    /// Parses import text with bounded resources and structured diagnostics.
    /// Oversized input / excess nodes are rejected or truncated before any state
    /// is committed; unsupported schemes (e.g. tuic) and malformed links are
    /// reported instead of disappearing silently.
    /// </summary>
    public static NodeImportResult ParseDetailed(string rawText)
    {
        var result = new NodeImportResult();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return result;
        }

        if (Encoding.UTF8.GetByteCount(rawText) > MaxImportBytes)
        {
            result.Warnings.Add(new NodeImportWarning(
                "Import.TooLarge", $"Import text exceeds {MaxImportBytes / (1024 * 1024)} MiB."));
            return result;
        }

        ParseTokens(rawText, result);
        if (result.Nodes.Count == 0)
        {
            var decoded = TryDecodeSubscriptionBody(rawText);
            if (decoded is not null)
            {
                ParseTokens(decoded, result);
            }
        }

        return result;
    }

    /// <summary>
    /// Cheap shape check modeled on HexagonProxy's <c>_is_plausible_share_uri</c>:
    /// rejects tokens that cannot be a share link before the full parse runs.
    /// vless/trojan need userinfo@host:port, hysteria2 allows auth-less
    /// host:port (short hosts included), vmess needs a base64 payload, and ss
    /// needs '@' (or a base64 payload that decodes to one).
    /// </summary>
    private static bool IsPlausibleLink(string token)
    {
        var schemeEnd = token.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || schemeEnd == token.Length - 3)
        {
            return false;
        }

        var scheme = token[..schemeEnd].ToLowerInvariant();
        var payload = token[(schemeEnd + 3)..].Trim();

        switch (scheme)
        {
            case "vless":
            case "trojan":
                // Authority must carry non-empty userinfo@host:port ("[::1]:443" included).
                if (payload.Length < 8)
                {
                    return false;
                }
                SplitBody(payload, out var authority, out _, out _);
                var at = authority.LastIndexOf('@');
                return at > 0
                    && at < authority.Length - 1
                    && authority[(at + 1)..].Contains(':');
            case "hysteria2":
            case "hy2":
                // Auth and port are both optional: "auth@host:port",
                // "auth@host", "host:port", and bare "host" — even a short
                // domain like "a.io" — all parse. The full parser validates
                // the host and defaults the port to 443.
                SplitBody(payload, out var hyAuthority, out _, out _);
                return hyAuthority.Length > 0;
            case "vmess":
                if (payload.Length < 8)
                {
                    return false;
                }
                var hash = payload.IndexOf('#');
                var vmessPayload = hash < 0 ? payload : payload[..hash];
                return IsBase64Alphabet(vmessPayload);
            case "ss":
                // SIP002 userinfo@host:port, or a legacy base64 payload that
                // decodes to "method:password@host:port".
                if (payload.Length < 8)
                {
                    return false;
                }
                SplitBody(payload, out var ssAuthority, out _, out _);
                return ssAuthority.Contains('@')
                    || (IsBase64Alphabet(ssAuthority) && TryDecodeBase64(ssAuthority)?.Contains('@') is true);
            default:
                return false;
        }
    }

    /// <summary>
    /// Interprets the whole input as a Base64 subscription body: whitespace is
    /// stripped, and the compact string (only base64 alphabet, 16+ chars) is
    /// decoded once. Returns null when the input is not a base64 body.
    /// </summary>
    private static string? TryDecodeSubscriptionBody(string rawText)
    {
        var compact = new StringBuilder(rawText.Length);
        foreach (var ch in rawText)
        {
            if (!char.IsWhiteSpace(ch))
            {
                compact.Append(ch);
            }
        }

        if (compact.Length < 16 || !IsBase64Alphabet(compact.ToString()))
        {
            return null;
        }

        return TryDecodeBase64(compact.ToString());
    }

    /// <summary>True when every character is from the base64 alphabet (A-Za-z0-9+/=_-).</summary>
    private static bool IsBase64Alphabet(string text)
    {
        foreach (var ch in text)
        {
            var isDigit = ch is >= '0' and <= '9';
            var isUpper = ch is >= 'A' and <= 'Z';
            var isLower = ch is >= 'a' and <= 'z';
            if (!isDigit && !isUpper && !isLower && ch is not ('+' or '/' or '=' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Splits raw text into whitespace-separated tokens, keeping only plausible links.</summary>
    private static void ParseTokens(string rawText, NodeImportResult result)
    {
        foreach (var token in rawText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (result.Nodes.Count >= MaxNodesPerImport)
            {
                AddWarning(result, "Import.TooManyNodes",
                    $"Import exceeds the {MaxNodesPerImport} node limit; remaining links were skipped.");
                break;
            }

            var schemeEnd = token.IndexOf("://", StringComparison.Ordinal);
            var scheme = schemeEnd > 0 ? token[..schemeEnd].ToLowerInvariant() : null;
            var knownScheme = scheme is "ss" or "vmess" or "vless" or "trojan" or "hysteria2" or "hy2";

            if (!IsPlausibleLink(token))
            {
                if (scheme is not null && !knownScheme)
                {
                    AddWarning(result, "Import.UnsupportedScheme",
                        $"Unsupported link scheme \"{scheme}\" was skipped.");
                }
                else if (knownScheme)
                {
                    AddWarning(result, "Import.InvalidLink", "A malformed link was skipped.");
                }

                continue;
            }

            if (TryParseLink(token) is { } node)
            {
                if (IsRemovedTransportNode(node))
                {
                    AddWarning(result, "Import.UnsupportedTransport",
                        "HTTP/H2 transport was removed from the bundled Xray engine " +
                        "(migrated to XHTTP); the link was skipped.");
                    continue;
                }

                result.Nodes.Add(node);
            }
            else
            {
                AddWarning(result, "Import.InvalidLink", "A malformed link was skipped.");
            }
        }
    }

    /// <summary>
    /// True when a parsed node carries a transport the bundled engine removed
    /// (HTTP/H2 — migrated to XHTTP); such links must be skipped at import
    /// instead of creating a node that can never start.
    /// </summary>
    private static bool IsRemovedTransportNode(ProxyNode node) =>
        node.ExtraParams?.TryGetValue("network", out var network) == true
        && network is System.Text.Json.Nodes.JsonValue value
        && value.TryGetValue<string>(out var text)
        && ProxyCapabilities.IsRemovedTransport(text);

    private static void AddWarning(NodeImportResult result, string code, string message)
    {
        if (result.Warnings.Count >= MaxWarnings)
        {
            return;
        }

        result.Warnings.Add(new NodeImportWarning(code, message));
    }

    /// <summary>Builds a node from a single link token; null when unsupported or malformed.</summary>
    private static ProxyNode? TryParseLink(string token)
    {
        try
        {
            return ParseLinkCore(token);
        }
        catch (Exception ex)
        {
            // Safety net: input-driven parsing must never surface an exception.
            Debug.WriteLine($"[NodeLinkParser] Skipping malformed link: {ex.Message}");
            return null;
        }
    }

    /// <summary>Dispatches a link token to its protocol parser by scheme.</summary>
    private static ProxyNode? ParseLinkCore(string token)
    {
        var schemeEnd = token.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || schemeEnd == token.Length - 3)
        {
            return null;
        }

        var scheme = token[..schemeEnd].ToLowerInvariant();
        var body = token[(schemeEnd + 3)..];

        return scheme switch
        {
            "ss" => ParseSs(body, token),
            "vmess" => ParseVmess(body, token),
            "vless" => ParseVless(body, token),
            "trojan" => ParseTrojan(body, token),
            "hysteria2" or "hy2" => ParseHysteria2(body, token),
            // "tuic" intentionally absent: the bundled engine has no TUIC
            // outbound, so importing tuic:// links would create nodes that can
            // never connect. Rejected at import time, not at start time.
            _ => null,
        };
    }

    /// <summary>Splits a URI body into its authority, query, and fragment parts.</summary>
    private static void SplitBody(string body, out string authority, out string query, out string fragment)
    {
        var questionMark = body.IndexOf('?');
        var hash = body.IndexOf('#');

        var authorityEnd = body.Length;
        if (questionMark >= 0) authorityEnd = Math.Min(authorityEnd, questionMark);
        if (hash >= 0) authorityEnd = Math.Min(authorityEnd, hash);
        authority = body[..authorityEnd];

        query = string.Empty;
        if (questionMark >= 0 && (hash < 0 || questionMark < hash))
        {
            query = body[(questionMark + 1)..(hash >= 0 ? hash : body.Length)];
        }

        fragment = hash >= 0 ? body[(hash + 1)..] : string.Empty;
    }

    /// <summary>Splits an authority into its "userinfo@host:port" components.</summary>
    private static void SplitAuthority(string authority, out string userInfo, out string hostPort)
    {
        var at = authority.IndexOf('@');
        if (at < 0)
        {
            userInfo = string.Empty;
            hostPort = authority;
        }
        else
        {
            userInfo = authority[..at];
            hostPort = authority[(at + 1)..];
        }
    }

    /// <summary>
    /// Parses a "host:port" pair, honoring bracketed IPv6 hosts like "[::1]:443".
    /// A URI path suffix ("host:port/?plugin=…", the form used by the official
    /// hysteria2 URI scheme) is stripped before parsing; a bare "/" cannot occur
    /// in a valid host or port, and base64 payloads are decoded before this runs.
    /// Returns false when the host is empty or the port is not a valid 1-65535 value.
    /// </summary>
    private static bool TryParseHostPort(string hostPort, out string address, out int port)
    {
        address = string.Empty;
        port = 0;

        if (string.IsNullOrEmpty(hostPort))
        {
            return false;
        }

        var slash = hostPort.IndexOf('/');
        if (slash >= 0)
        {
            hostPort = hostPort[..slash];
        }

        string host;
        string portText;
        if (hostPort[0] == '[')
        {
            var close = hostPort.IndexOf(']');
            if (close <= 0 || close + 2 > hostPort.Length || hostPort[close + 1] != ':')
            {
                return false;
            }
            host = hostPort[1..close];
            portText = hostPort[(close + 2)..];
        }
        else
        {
            var colon = hostPort.LastIndexOf(':');
            if (colon <= 0 || colon == hostPort.Length - 1)
            {
                return false;
            }
            host = hostPort[..colon];
            portText = hostPort[(colon + 1)..];
        }

        if (host.Length == 0 || !int.TryParse(portText, out port) || port is < 1 or > 65535)
        {
            return false;
        }

        address = host;
        return true;
    }

    /// <summary>
    /// Decodes base64 text to UTF-8, accepting both the standard alphabet (+/)
    /// and the URL-safe alphabet (-_), with or without padding. Returns null when
    /// the input is not valid base64.
    /// </summary>
    private static string? TryDecodeBase64(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        var normalized = input.Replace('-', '+').Replace('_', '/');
        var padded = (normalized.Length % 4) switch
        {
            0 => normalized,
            2 => normalized + "==",
            3 => normalized + "=",
            _ => null,
        };
        if (padded is null)
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a URL query string into key/value pairs. Values are URL-decoded
    /// (so "path=%2Fvless" becomes "/vless"); duplicate keys keep the last value.
    /// </summary>
    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair[..equals];
            var value = equals < 0 ? string.Empty : pair[(equals + 1)..];
            if (key.Length > 0)
            {
                result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves a node name from its URI fragment. The fragment is URL-decoded
    /// (it may be CJK); when absent or empty the name falls back to
    /// "&lt;Type&gt; &lt;Address&gt;:&lt;Port&gt;".
    /// </summary>
    private static string ResolveName(string fragment, string type, string address, int port)
    {
        if (fragment.Length > 0)
        {
            var decoded = Uri.UnescapeDataString(fragment);
            if (decoded.Length > 0)
            {
                return decoded;
            }
        }

        return $"{type} {address}:{port}";
    }

    /// <summary>Creates an empty ExtraParams dictionary.</summary>
    private static Dictionary<string, JsonNode> NewParams() =>
        new(StringComparer.Ordinal);

    /// <summary>Adds a string param, skipping null/empty values.</summary>
    private static void AddString(Dictionary<string, JsonNode> @params, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            @params[key] = JsonValue.Create(value)!;
        }
    }

    /// <summary>Adds a boolean param parsed from "1"/"true" (true) or anything else (false).</summary>
    private static void AddBool(Dictionary<string, JsonNode> @params, string key, string? rawValue)
    {
        if (rawValue is not null)
        {
            @params[key] = JsonValue.Create(rawValue is "1" or "true");
        }
    }

    /// <summary>Returns a decoded query value by key, or null when absent.</summary>
    private static string? GetQuery(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? value : null;

    /// <summary>Builds a fully populated ProxyNode with the given precomputed name.</summary>
    private static ProxyNode NewNode(
        string type,
        string address,
        int port,
        string name,
        string raw,
        Dictionary<string, JsonNode> extraParams) =>
        new()
        {
            Type = type,
            Address = address,
            Port = port,
            Name = name,
            RawConfig = raw,
            ExtraParams = extraParams,
        };
}
