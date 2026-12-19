using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// End-to-end protocol contracts: share-link/Clash import through the parser to
/// the engine-facing builder. Values that differ between transports (TLS SNI vs
/// WS Host, cipher vs TLS state) are deliberately distinct so a mix-up cannot
/// pass.
/// </summary>
public class ProtocolRoundTripTests
{
    private const string Uuid = "11111111-1111-1111-1111-111111111111";
    private const int LocalPort = 3333;

    [Fact]
    public void VmessShareLink_KeepsTlsFieldsAndCipher()
    {
        var payload = new JsonObject
        {
            ["v"] = "2",
            ["ps"] = "tls-example",
            ["add"] = "edge.example.com",
            ["port"] = "443",
            ["id"] = Uuid,
            ["aid"] = "0",
            ["scy"] = "aes-128-gcm",
            ["tls"] = "tls",
            ["net"] = "ws",
            ["host"] = "cdn.example.com",
            ["path"] = "/ws",
            ["sni"] = "origin.example.com",
            ["fp"] = "chrome",
            ["alpn"] = "h2",
        };
        var link = "vmess://" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString()));

        var node = Assert.Single(NodeLinkParser.Parse(link));

        Assert.Equal("aes-128-gcm", Str(node, "cipher"));
        Assert.Equal("tls", Str(node, "security"));
        Assert.Equal("origin.example.com", Str(node, "sni"));
        Assert.Equal("chrome", Str(node, "fingerprint"));
        Assert.Equal("h2", Str(node, "alpn"));

        var stream = Outbound(node)["streamSettings"]!;
        Assert.Equal("tls", stream["security"]!.GetValue<string>());
        Assert.Equal("origin.example.com", stream["tlsSettings"]!["serverName"]!.GetValue<string>());
        Assert.Equal("chrome", stream["tlsSettings"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal("h2", stream["tlsSettings"]!["alpn"]![0]!.GetValue<string>());
        Assert.Equal("cdn.example.com", stream["wsSettings"]!["headers"]!["Host"]!.GetValue<string>());

        var user = Outbound(node)["settings"]!["vnext"]![0]!["users"]![0]!;
        Assert.Equal("aes-128-gcm", user["security"]!.GetValue<string>());
    }

    [Fact]
    public void LegacyVmessCipherPlusTls_StillBuilds()
    {
        var node = Vmess(new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["security"] = JsonValue.Create("auto")!,
            ["tls"] = JsonValue.Create(true)!,
        });

        var outbound = Outbound(node);
        Assert.Equal("auto", outbound["settings"]!["vnext"]![0]!["users"]![0]!["security"]!.GetValue<string>());
        Assert.Equal("tls", outbound["streamSettings"]!["security"]!.GetValue<string>());
    }

    [Fact]
    public void LegacyVmessSecurityTlsOnly_ReducesToAutoCipher()
    {
        var node = Vmess(new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["security"] = JsonValue.Create("tls")!,
        });

        var outbound = Outbound(node);
        Assert.Equal("auto", outbound["settings"]!["vnext"]![0]!["users"]![0]!["security"]!.GetValue<string>());
        Assert.Equal("tls", outbound["streamSettings"]!["security"]!.GetValue<string>());
    }

    [Fact]
    public void ClashVmessGrpc_UsesServiceName()
    {
        var yaml = $"""
            proxies:
              - name: grpc-example
                type: vmess
                server: edge.example.com
                port: 443
                uuid: {Uuid}
                cipher: auto
                tls: true
                grpc-opts:
                  grpc-service-name: required-service
            """;

        var node = Assert.Single(ClashConfigParser.Parse(yaml));
        Assert.Equal("required-service", Str(node, "serviceName"));

        var stream = Outbound(node)["streamSettings"]!;
        Assert.Equal("grpc", stream["network"]!.GetValue<string>());
        Assert.Equal("required-service", stream["grpcSettings"]!["serviceName"]!.GetValue<string>());
    }

    [Fact]
    public void Hysteria_AuthAndSalamanderFollowPinnedEngineContract()
    {
        var node = new ProxyNode
        {
            Type = "hysteria2",
            Address = "edge.example.com",
            Port = 8443,
            ExtraParams = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
            {
                ["password"] = JsonValue.Create("secret-auth")!,
                ["sni"] = JsonValue.Create("origin.example.com")!,
                ["obfs"] = JsonValue.Create("salamander")!,
                ["obfsPassword"] = JsonValue.Create("mask-pass")!,
                ["alpn"] = JsonValue.Create("h3")!,
            },
        };

        var outbound = Outbound(node);
        var settings = outbound["settings"]!;
        Assert.Equal(2, settings["version"]!.GetValue<int>());
        Assert.Null(settings["auth"]);
        Assert.Null(settings["obfs"]);

        var stream = outbound["streamSettings"]!;
        Assert.Equal("hysteria", stream["network"]!.GetValue<string>());
        Assert.Equal("tls", stream["security"]!.GetValue<string>());
        Assert.Equal("origin.example.com", stream["tlsSettings"]!["serverName"]!.GetValue<string>());
        Assert.Equal("h3", stream["tlsSettings"]!["alpn"]![0]!.GetValue<string>());

        var hysteria = stream["hysteriaSettings"]!;
        Assert.Equal(2, hysteria["version"]!.GetValue<int>());
        Assert.Equal("secret-auth", hysteria["auth"]!.GetValue<string>());

        var mask = stream["finalmask"]!["udp"]![0]!;
        Assert.Equal("salamander", mask["type"]!.GetValue<string>());
        Assert.Equal("mask-pass", mask["settings"]!["password"]!.GetValue<string>());
    }

    [Fact]
    public void Hysteria_NoOptions_OmitsAuthAndMask()
    {
        var node = new ProxyNode { Type = "hysteria2", Address = "edge.example.com", Port = 8443 };

        var outbound = Outbound(node);
        Assert.Null(outbound["settings"]!["auth"]);
        Assert.Equal(2, outbound["streamSettings"]!["hysteriaSettings"]!["version"]!.GetValue<int>());
        Assert.Null(outbound["streamSettings"]!["hysteriaSettings"]!["auth"]);
        Assert.Null(outbound["streamSettings"]!["finalmask"]);
    }

    [Fact]
    public void Hysteria_UnsupportedMask_IsRejected()
    {
        var node = new ProxyNode
        {
            Type = "hysteria2",
            Address = "edge.example.com",
            Port = 8443,
            ExtraParams = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
            {
                ["obfs"] = JsonValue.Create("unknown-mask")!,
            },
        };

        var ex = Assert.Throws<ArgumentException>(() => Build(node));
        Assert.Contains("salamander", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Normalizer_LegacyVmessAndInsecureFlagsConverge()
    {
        var node = Vmess(new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["security"] = JsonValue.Create("auto")!,
            ["tls"] = JsonValue.Create(true)!,
            ["allowInsecure"] = JsonValue.Create("true")!,
            ["insecure"] = JsonValue.Create(false)!,
        });

        var normalized = ProxyNodeNormalizer.Normalize(node);

        Assert.Equal("auto", Str(normalized, "cipher"));
        Assert.Equal("tls", Str(normalized, "security"));
        Assert.True(normalized.ExtraParams!["allowInsecure"]!.GetValue<bool>());
        Assert.False(normalized.ExtraParams!.ContainsKey("insecure"));
        Assert.False(normalized.ExtraParams!.ContainsKey("tls"));

        var again = ProxyNodeNormalizer.Normalize(normalized);
        Assert.Equal(ParamsJson(normalized), ParamsJson(again));
    }

    private static ProxyNode Vmess(Dictionary<string, JsonNode> extra) => new()
    {
        Type = "vmess",
        Address = "edge.example.com",
        Port = 443,
        ExtraParams = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["uuid"] = JsonValue.Create(Uuid)!,
        }.Concat(extra).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
    };

    private static JsonNode Build(ProxyNode node) =>
        XrayConfigBuilder.Build(node, Array.Empty<ProcessRule>(), LocalPort, ProxyMode.Global);

    private static JsonNode Outbound(ProxyNode node) => Build(node)["outbounds"]![0]!;

    private static string ParamsJson(ProxyNode node) =>
        new JsonObject(node.ExtraParams!.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString();

    private static string? Str(ProxyNode node, string key) =>
        node.ExtraParams is not null && node.ExtraParams.TryGetValue(key, out var value) && value is JsonValue json
        && json.TryGetValue<string>(out var text)
            ? text
            : null;
}
