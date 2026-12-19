using System.Globalization;
using System.Text.Json.Nodes;
using Akiroute.Helpers;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Builds a complete xray core configuration document (log, inbounds, outbounds,
/// routing) from a <see cref="ProxyNode"/> plus the per-process routing rules.
/// The document is assembled exclusively from <see cref="JsonObject"/> /
/// <see cref="JsonArray"/> / <see cref="JsonValue"/> nodes so it can be handed
/// straight to <c>JsonSerializer.Serialize</c> without reflection — this is the
/// AOT-safe mechanism; no <c>JsonSerializerContext</c> is involved for the
/// dynamic output. The result targets the bundled xray 26.x (see
/// <c>AppPaths.XrayExe</c>) and follows the xray core config v1 schema.
/// </summary>
public static class XrayConfigBuilder
{
    /// <summary>
    /// Builds the full xray configuration for a single proxy node.
    /// </summary>
    /// <param name="node">The selected proxy node. Must have a non-empty
    /// <c>Address</c> and a port in the range 1-65535; protocols that require a
    /// uuid (vless, vmess) must carry it in <c>ExtraParams["uuid"]</c>.</param>
    /// <param name="processRules">Per-process routing rules. Rules with a null or
    /// blank <c>ProcessName</c> are skipped.</param>
    /// <param name="localPort">Loopback port for the SOCKS inbound; the HTTP
    /// inbound uses <c>localPort + 1</c>.</param>
    /// <param name="mode">Routing mode deciding the catch-all outbound tag.</param>
    /// <returns>A <see cref="JsonObject"/> directly serializable to the config file.</returns>
    /// <exception cref="ArgumentException">The node is null, missing its address,
    /// has an out-of-range port, is missing a protocol-required uuid, uses a
    /// protocol the bundled engine has no outbound for (TUIC), or carries the
    /// HTTP/H2 transport the engine removed (migrated to XHTTP).</exception>
    public static JsonObject Build(ProxyNode node, IReadOnlyList<ProcessRule> processRules, int localPort, ProxyMode mode)
    {
        ArgumentNullException.ThrowIfNull(processRules);
        if (node is null)
        {
            throw new ArgumentException("The proxy node must not be null.", nameof(node));
        }
        if (string.IsNullOrEmpty(node.Address))
        {
            throw new ArgumentException("The proxy node must have a non-empty address.", nameof(node));
        }
        if (node.Port is < 1 or > 65535)
        {
            throw new ArgumentException("The proxy node port must be in the range 1-65535.", nameof(node));
        }
        if (localPort is < 1 or > 65534)
        {
            throw new ArgumentException("The local port must be in the range 1-65534.", nameof(localPort));
        }

        // Canonicalize legacy field spellings (VMess cipher/TLS, truthy flags)
        // so the same logical node always produces the same engine config.
        node = ProxyNodeNormalizer.Normalize(node);

        AppPaths.EnsureDirectories();

        var config = new JsonObject
        {
            ["log"] = BuildLogSection(),
            // Explicit (JsonNode?) casts on every element: without them the
            // compiler binds Add<JsonObject>, whose RequiresDynamicCode/Requires-
            // UnreferencedCode annotations trip IL3050/IL2026 under Native AOT.
            ["inbounds"] = new JsonArray
            {
                (JsonNode?)BuildSocksInbound(localPort),
                (JsonNode?)BuildHttpInbound(localPort + 1),
            },
            ["outbounds"] = new JsonArray
            {
                (JsonNode?)BuildProxyOutbound(node),
                (JsonNode?)new JsonObject { ["protocol"] = "freedom", ["tag"] = "direct" },
                (JsonNode?)new JsonObject { ["protocol"] = "blackhole", ["tag"] = "block" },
            },
            ["routing"] = new JsonObject
            {
                ["domainStrategy"] = "IPIfNonMatch",
                ["rules"] = BuildRoutingRules(processRules, mode),
            },
        };

        return config;
    }

    /// <summary>Builds the top-level log section pointing at the app log directory.</summary>
    private static JsonObject BuildLogSection() => new()
    {
        ["loglevel"] = "info",
        ["error"] = Path.Combine(AppPaths.LogsDir, "akiroute-xray-error.log"),
        ["access"] = Path.Combine(AppPaths.LogsDir, "akiroute-xray-access.log"),
    };

    /// <summary>Builds the SOCKS inbound listening on 127.0.0.1 with UDP relay enabled.</summary>
    private static JsonObject BuildSocksInbound(int port) => new()
    {
        ["tag"] = "socks-in",
        ["listen"] = "127.0.0.1",
        ["port"] = JsonValue.Create(port),
        ["protocol"] = "socks",
        ["settings"] = new JsonObject { ["udp"] = true },
    };

    /// <summary>Builds the HTTP inbound listening on 127.0.0.1.</summary>
    private static JsonObject BuildHttpInbound(int port) => new()
    {
        ["tag"] = "http-in",
        ["listen"] = "127.0.0.1",
        ["port"] = JsonValue.Create(port),
        ["protocol"] = "http",
    };

    /// <summary>Dispatches the proxy outbound (tag "proxy") to the node's protocol builder.</summary>
    private static JsonObject BuildProxyOutbound(ProxyNode node) => node.Type switch
    {
        "vless" => BuildVlessOutbound(node),
        "vmess" => BuildVmessOutbound(node),
        "ss" => BuildSsOutbound(node),
        "trojan" => BuildTrojanOutbound(node),
        "hysteria2" => BuildHysteria2Outbound(node),
        // The bundled Xray-core has no tuic outbound (verified against the
        // packaged engine); reject at config build instead of emitting a
        // config the engine cannot load.
        "tuic" => throw new ArgumentException(
            "TUIC is not supported by the bundled Xray engine.", nameof(node)),
        _ => throw new ArgumentException($"Unsupported node type: \"{node.Type}\".", nameof(node)),
    };

    /// <summary>Builds a vless outbound: vnext users plus stream settings.</summary>
    private static JsonObject BuildVlessOutbound(ProxyNode node)
    {
        var p = EnsureParams(node);
        var uuid = RequiredString(p, "uuid", node);

        var user = new JsonObject { ["id"] = uuid, ["encryption"] = "none" };
        AddString(user, "flow", Str(p, "flow"));

        var vnext = new JsonObject
        {
            ["address"] = node.Address!,
            ["port"] = JsonValue.Create(node.Port),
            ["users"] = new JsonArray { (JsonNode?)user },
        };

        var outbound = new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "vless",
            ["settings"] = new JsonObject { ["vnext"] = new JsonArray { (JsonNode?)vnext } },
        };
        outbound["streamSettings"] = BuildStreamSettings(node, p, defaultSecurity: "none");
        return outbound;
    }

    /// <summary>Builds a vmess outbound: vnext users plus stream settings.</summary>
    private static JsonObject BuildVmessOutbound(ProxyNode node)
    {
        var p = EnsureParams(node);
        var uuid = RequiredString(p, "uuid", node);

        // Canonical form keeps the cipher in "cipher". Legacy documents stored
        // the cipher (or the TLS marker) in "security"; read both without
        // letting "tls" reach the engine as a user cipher.
        var cipher = Str(p, "cipher");
        var legacySecurity = Str(p, "security");
        if (string.IsNullOrEmpty(cipher))
        {
            cipher = string.IsNullOrEmpty(legacySecurity) || legacySecurity is "tls" or "none"
                ? "auto"
                : legacySecurity;
        }

        var user = new JsonObject
        {
            ["id"] = uuid,
            ["alterId"] = JsonValue.Create(IntParam(p, "alterId") ?? 0),
            ["security"] = cipher,
        };

        var vnext = new JsonObject
        {
            ["address"] = node.Address!,
            ["port"] = JsonValue.Create(node.Port),
            ["users"] = new JsonArray { (JsonNode?)user },
        };

        var outbound = new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "vmess",
            ["settings"] = new JsonObject { ["vnext"] = new JsonArray { (JsonNode?)vnext } },
        };
        outbound["streamSettings"] = BuildVmessStreamSettings(node, p);
        return outbound;
    }

    /// <summary>Builds an ss outbound: a plain servers array, no stream settings.</summary>
    private static JsonObject BuildSsOutbound(ProxyNode node)
    {
        var p = EnsureParams(node);
        var server = new JsonObject
        {
            ["address"] = node.Address!,
            ["port"] = JsonValue.Create(node.Port),
        };
        AddString(server, "method", Str(p, "method"));
        AddString(server, "password", Str(p, "password"));

        return new JsonObject
        {
            ["tag"] = "proxy",
            // Internal "ss" maps to the engine's outbound name "shadowsocks".
            ["protocol"] = "shadowsocks",
            ["settings"] = new JsonObject { ["servers"] = new JsonArray { (JsonNode?)server } },
        };
    }

    /// <summary>Builds a trojan outbound: a servers array plus TLS/transport settings.</summary>
    private static JsonObject BuildTrojanOutbound(ProxyNode node)
    {
        var p = EnsureParams(node);
        var server = new JsonObject
        {
            ["address"] = node.Address!,
            ["port"] = JsonValue.Create(node.Port),
        };
        AddString(server, "password", Str(p, "password"));

        var outbound = new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "trojan",
            ["settings"] = new JsonObject { ["servers"] = new JsonArray { (JsonNode?)server } },
        };
        outbound["streamSettings"] = BuildStreamSettings(node, p, defaultSecurity: "tls");
        return outbound;
    }

    /// <summary>
    /// Builds a hysteria2 outbound as the engine's "hysteria" protocol with
    /// version 2: address/port/auth/obfs belong in settings, TLS terminates
    /// through streamSettings. Certificate-skip flags are not emitted — the
    /// engine removed allowInsecure and has no insecure field on this outbound.
    /// </summary>
    private static JsonObject BuildHysteria2Outbound(ProxyNode node)
    {
        var p = EnsureParams(node);

        // Pinned Xray 26.x contract: the hysteria outbound settings carry only
        // version/address/port. Authentication belongs to the hysteria
        // transport, and salamander obfuscation belongs to finalmask.udp.
        var settings = new JsonObject
        {
            ["version"] = JsonValue.Create(2),
            ["address"] = node.Address!,
            ["port"] = JsonValue.Create(node.Port),
        };

        var hysteriaSettings = new JsonObject { ["version"] = JsonValue.Create(2) };
        AddString(hysteriaSettings, "auth", Str(p, "password"));

        var tls = new JsonObject { ["serverName"] = Str(p, "sni") ?? node.Address! };
        // Hysteria 2 is HTTP/3 based: QUIC requires the h3 ALPN to negotiate.
        tls["alpn"] = GetAlpn(p) ?? new JsonArray { (JsonNode?)JsonValue.Create("h3") };

        var stream = new JsonObject
        {
            ["network"] = "hysteria",
            ["security"] = "tls",
            ["tlsSettings"] = tls,
            ["hysteriaSettings"] = hysteriaSettings,
        };

        var obfs = Str(p, "obfs");
        if (!string.IsNullOrEmpty(obfs))
        {
            if (!string.Equals(obfs, "salamander", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Unsupported hysteria obfuscation \"{obfs}\": only salamander is supported by the bundled engine.",
                    nameof(node));
            }

            var maskSettings = new JsonObject();
            AddString(maskSettings, "password", Str(p, "obfsPassword"));
            stream["finalmask"] = new JsonObject
            {
                ["udp"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["type"] = "salamander",
                        ["settings"] = maskSettings,
                    },
                },
            };
        }

        return new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "hysteria",
            ["settings"] = settings,
            ["streamSettings"] = stream,
        };
    }

    /// <summary>
    /// Builds shared stream settings for vless/trojan: network, security,
    /// reality/tls settings, and the ws/grpc/httpupgrade transport block.
    /// </summary>
    private static JsonObject BuildStreamSettings(ProxyNode node, Dictionary<string, JsonNode> p, string defaultSecurity)
    {
        var network = Str(p, "network");
        if (string.IsNullOrEmpty(network))
        {
            network = "tcp";
        }

        var security = Str(p, "security");
        if (string.IsNullOrEmpty(security))
        {
            security = defaultSecurity;
        }

        var stream = new JsonObject { ["network"] = network, ["security"] = security };

        var serverName = Str(p, "sni") ?? Str(p, "host");
        if (security == "reality")
        {
            stream["realitySettings"] = BuildRealitySettings(p, serverName);
        }
        else if (security == "tls")
        {
            stream["tlsSettings"] = BuildTlsSettings(p, serverName);
        }

        switch (network)
        {
            case "ws":
                stream["wsSettings"] = BuildWsSettings(p);
                break;
            case "grpc":
                stream["grpcSettings"] = BuildGrpcSettings(Str(p, "serviceName"));
                break;
            case "httpupgrade":
                stream["httpupgradeSettings"] = BuildHttpUpgradeSettings(p);
                break;
            case "h2":
            case "http":
                // Defensive stop: HTTP/H2 transport was removed from the bundled
                // Xray engine (migrated to XHTTP). Import filters h2/http links
                // before a node is stored; this guards nodes that entered the
                // document through an older version.
                throw new ArgumentException(
                    "The bundled Xray engine removed HTTP/H2 transport (migrated to XHTTP); " +
                    $"this node cannot be started (network \"{network}\").", nameof(node));
        }

        return stream;
    }

    /// <summary>
    /// Builds vmess stream settings. The vmess "headerType" maps to a tcp header
    /// type, the ws path, or the httpupgrade host/path depending on the network.
    /// </summary>
    private static JsonObject BuildVmessStreamSettings(ProxyNode node, Dictionary<string, JsonNode> p)
    {
        var network = Str(p, "network");
        if (string.IsNullOrEmpty(network))
        {
            network = "tcp";
        }

        // An explicit tls boolean (Clash import) forces TLS even when the
        // security field carries the vmess cipher (e.g. "auto").
        var isTls = string.Equals(Str(p, "security"), "tls", StringComparison.Ordinal)
                    || (BoolParam(p, "tls") ?? false);
        var stream = new JsonObject { ["network"] = network, ["security"] = isTls ? "tls" : "none" };

        if (isTls)
        {
            // Mirror the shared TLS builder: explicit sni preferred over the
            // transport host, plus client fingerprint and ALPN (all saved by
            // the Clash mapper for vmess nodes too).
            var tls = new JsonObject();
            AddString(tls, "serverName", Str(p, "sni") ?? Str(p, "host"));
            AddString(tls, "fingerprint", Str(p, "fingerprint"));
            if (GetAlpn(p) is { } alpn)
            {
                tls["alpn"] = alpn;
            }
            stream["tlsSettings"] = tls;
        }

        var headerType = Str(p, "headerType");
        switch (network)
        {
            case "ws":
                stream["wsSettings"] = BuildWsSettings(p);
                break;
            case "httpupgrade":
                stream["httpupgradeSettings"] = BuildHttpUpgradeSettings(p);
                break;
            case "grpc":
                // Clash stores grpc-service-name in "serviceName"; VMess share
                // links have historically carried it in the path field.
                stream["grpcSettings"] = BuildGrpcSettings(Str(p, "serviceName") ?? Str(p, "path"));
                break;
            case "h2":
            case "http":
                // Defensive stop: HTTP/H2 transport was removed from the bundled
                // Xray engine (migrated to XHTTP). Import filters h2/http links
                // before a node is stored; this guards nodes that entered the
                // document through an older version.
                throw new ArgumentException(
                    "The bundled Xray engine removed HTTP/H2 transport (migrated to XHTTP); " +
                    $"this node cannot be started (network \"{network}\").", nameof(node));
            case "tcp" when !string.IsNullOrEmpty(headerType) && headerType != "none":
                stream["tcpSettings"] = new JsonObject
                {
                    ["header"] = new JsonObject { ["type"] = headerType },
                };
                break;
        }

        return stream;
    }

    /// <summary>Builds tlsSettings (serverName, fingerprint, allowInsecure, alpn).</summary>
    private static JsonObject BuildTlsSettings(Dictionary<string, JsonNode> p, string? serverName)
    {
        // allowInsecure is not emitted: the bundled engine removed it
        // (migrated to pinnedPeerCertSha256) and rejects configs carrying it.
        var tls = new JsonObject();
        AddString(tls, "serverName", serverName);
        AddString(tls, "fingerprint", Str(p, "fingerprint"));
        if (GetAlpn(p) is { } alpn)
        {
            tls["alpn"] = alpn;
        }
        return tls;
    }

    /// <summary>Builds realitySettings (publicKey, shortId, serverName, fingerprint, spiderX).</summary>
    private static JsonObject BuildRealitySettings(Dictionary<string, JsonNode> p, string? serverName)
    {
        var reality = new JsonObject();
        AddString(reality, "publicKey", Str(p, "publicKey"));
        AddString(reality, "shortId", Str(p, "shortId"));
        AddString(reality, "serverName", serverName);
        AddString(reality, "fingerprint", Str(p, "fingerprint"));
        AddString(reality, "spiderX", Str(p, "spiderX"));
        return reality;
    }

    /// <summary>Builds wsSettings (path plus a headers.Host).</summary>
    private static JsonObject BuildWsSettings(Dictionary<string, JsonNode> p)
    {
        var ws = new JsonObject();
        AddString(ws, "path", Str(p, "path"));
        var host = Str(p, "host");
        if (!string.IsNullOrEmpty(host))
        {
            ws["headers"] = new JsonObject { ["Host"] = host };
        }
        return ws;
    }

    /// <summary>Builds grpcSettings with the given service name.</summary>
    private static JsonObject BuildGrpcSettings(string? serviceName)
    {
        var grpc = new JsonObject();
        AddString(grpc, "serviceName", serviceName);
        return grpc;
    }

    /// <summary>
    /// Builds httpupgradeSettings (host plus path). The engine expects "host"
    /// as a plain string here — unlike httpSettings, whose host was an array —
    /// and accepts the block with host and path populated (verified against the
    /// pinned engine).
    /// </summary>
    private static JsonObject BuildHttpUpgradeSettings(Dictionary<string, JsonNode> p)
    {
        var httpUpgrade = new JsonObject();
        AddString(httpUpgrade, "host", Str(p, "host"));
        AddString(httpUpgrade, "path", Str(p, "path"));
        return httpUpgrade;
    }

    /// <summary>
    /// Builds the routing rules array: one field rule per process rule (proxy/
    /// direct/block), the CN-direct geosite rule for Rule mode, and a catch-all
    /// rule whose outbound depends on the mode.
    /// </summary>
    private static JsonArray BuildRoutingRules(IReadOnlyList<ProcessRule> processRules, ProxyMode mode)
    {
        var rules = new JsonArray();

        foreach (var rule in processRules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                continue;
            }

            var outboundTag = rule.Action switch
            {
                ProcessAction.Proxy => "proxy",
                ProcessAction.Direct => "direct",
                ProcessAction.Block => "block",
                _ => "proxy",
            };

            rules.Add((JsonNode?)new JsonObject
            {
                ["type"] = "field",
                ["process"] = new JsonArray { (JsonNode?)JsonValue.Create(rule.ProcessName) },
                ["outboundTag"] = outboundTag,
            });
        }

        if (mode == ProxyMode.Rule)
        {
            rules.Add((JsonNode?)new JsonObject
            {
                ["type"] = "field",
                ["domain"] = new JsonArray { (JsonNode?)JsonValue.Create("geosite:cn") },
                ["outboundTag"] = "direct",
            });
        }

        var catchAll = mode is ProxyMode.DirectOnly or ProxyMode.ProcessOnly ? "direct" : "proxy";
        rules.Add((JsonNode?)new JsonObject
        {
            ["type"] = "field",
            ["network"] = "tcp,udp",
            ["outboundTag"] = catchAll,
        });

        return rules;
    }

    /// <summary>Returns the node's ExtraParams or an empty dictionary when absent.</summary>
    private static Dictionary<string, JsonNode> EnsureParams(ProxyNode node) =>
        node.ExtraParams ?? new Dictionary<string, JsonNode>(StringComparer.Ordinal);

    /// <summary>Reads a required string param, throwing a clear error when blank.</summary>
    private static string RequiredString(Dictionary<string, JsonNode> p, string key, ProxyNode node)
    {
        var value = Str(p, key);
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException(
                $"Node of type \"{node.Type}\" is missing required param \"{key}\".", nameof(node));
        }
        return value;
    }

    /// <summary>Reads a param as a string, coercing numbers and booleans to text.</summary>
    private static string? Str(Dictionary<string, JsonNode> p, string key)
    {
        if (!p.TryGetValue(key, out var value) || value is not JsonValue jsonValue)
        {
            return null;
        }
        if (jsonValue.TryGetValue<string>(out var text))
        {
            return text;
        }
        if (jsonValue.TryGetValue<int>(out var number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }
        if (jsonValue.TryGetValue<bool>(out var flag))
        {
            return flag ? "1" : "0";
        }
        return null;
    }

    /// <summary>Reads a param as an int (accepting JSON numbers and numeric strings).</summary>
    private static int? IntParam(Dictionary<string, JsonNode> p, string key)
    {
        if (!p.TryGetValue(key, out var value) || value is not JsonValue jsonValue)
        {
            return null;
        }
        if (jsonValue.TryGetValue<int>(out var number))
        {
            return number;
        }
        if (jsonValue.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    /// <summary>Reads a param as a bool (accepting JSON booleans, "1"/"true", and 1/0).</summary>
    private static bool? BoolParam(Dictionary<string, JsonNode> p, string key)
    {
        if (!p.TryGetValue(key, out var value) || value is not JsonValue jsonValue)
        {
            return null;
        }
        if (jsonValue.TryGetValue<bool>(out var flag))
        {
            return flag;
        }
        if (jsonValue.TryGetValue<string>(out var text))
        {
            return text is "1" or "true";
        }
        if (jsonValue.TryGetValue<int>(out var number))
        {
            return number != 0;
        }
        return null;
    }

    /// <summary>Builds an alpn array from a comma-separated string; null when blank.</summary>
    private static JsonArray? GetAlpn(Dictionary<string, JsonNode> p)
    {
        var alpn = Str(p, "alpn");
        if (string.IsNullOrWhiteSpace(alpn))
        {
            return null;
        }

        var array = new JsonArray();
        foreach (var part in alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            array.Add((JsonNode?)JsonValue.Create(part));
        }
        return array.Count > 0 ? array : null;
    }

    /// <summary>Adds a string field to a JSON object, skipping null/blank values.</summary>
    private static void AddString(JsonObject obj, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            obj[name] = value;
        }
    }
}
