using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Canonical subscription/node identity: path and token casing stay distinct,
/// host/default-port and IDN casing collapse, credentials/fragments are
/// rejected, and the config fingerprint is normalization-stable.
/// </summary>
public class SubscriptionIdentityTests
{
    [Fact]
    public void PathsAndTokens_AreCaseSensitive()
    {
        Assert.True(SubscriptionIdentity.TryGetKey("https://feed.example.com/TokenA?k=v", out var a));
        Assert.True(SubscriptionIdentity.TryGetKey("https://feed.example.com/tokena?k=v", out var b));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void HostAndDefaultPort_AreCanonical()
    {
        Assert.True(SubscriptionIdentity.TryGetKey("https://FEED.Example.com/sub/path", out var a));
        Assert.True(SubscriptionIdentity.TryGetKey("https://feed.example.com:443/sub/path", out var b));

        Assert.Equal(a, b);
    }

    [Fact]
    public void QueryOrder_IsPreserved()
    {
        Assert.True(SubscriptionIdentity.TryGetKey("https://feed.example.com/sub?a=1&b=2", out var a));
        Assert.True(SubscriptionIdentity.TryGetKey("https://feed.example.com/sub?b=2&a=1", out var b));

        Assert.NotEqual(a, b);
    }

    [Theory]
    [InlineData("ftp://feed.example.com/sub")]
    [InlineData("https://user:pass@feed.example.com/sub")]
    [InlineData("https://feed.example.com/sub#frag")]
    [InlineData("not a url")]
    [InlineData("")]
    public void InvalidUrls_AreRejected(string url)
    {
        Assert.False(SubscriptionIdentity.IsValid(url));
    }

    [Fact]
    public void Fingerprint_IsStableAcrossLegacyAndCanonicalVmessSpellings()
    {
        var legacy = new ProxyNode
        {
            Type = "vmess",
            Address = "Edge.Example.com",
            Port = 443,
            ExtraParams = new Dictionary<string, System.Text.Json.Nodes.JsonNode>
            {
                ["uuid"] = System.Text.Json.Nodes.JsonValue.Create("11111111-1111-1111-1111-111111111111")!,
                ["security"] = System.Text.Json.Nodes.JsonValue.Create("auto")!,
                ["tls"] = System.Text.Json.Nodes.JsonValue.Create(true)!,
            },
        };
        var canonical = new ProxyNode
        {
            Type = "vmess",
            Address = "edge.example.com",
            Port = 443,
            ExtraParams = new Dictionary<string, System.Text.Json.Nodes.JsonNode>
            {
                ["uuid"] = System.Text.Json.Nodes.JsonValue.Create("11111111-1111-1111-1111-111111111111")!,
                ["cipher"] = System.Text.Json.Nodes.JsonValue.Create("auto")!,
                ["security"] = System.Text.Json.Nodes.JsonValue.Create("tls")!,
            },
        };

        Assert.Equal(
            NodeIdentity.ConfigurationFingerprint(legacy),
            NodeIdentity.ConfigurationFingerprint(canonical));
    }

    [Fact]
    public void Fingerprint_ChangesWithCredentialsButNotDisplayName()
    {
        var a = Node("pass-a", "Name A");
        var b = Node("pass-b", "Name A");
        var c = Node("pass-a", "Name B");

        Assert.NotEqual(NodeIdentity.ConfigurationFingerprint(a), NodeIdentity.ConfigurationFingerprint(b));
        Assert.Equal(NodeIdentity.ConfigurationFingerprint(a), NodeIdentity.ConfigurationFingerprint(c));
    }

    private static ProxyNode Node(string password, string name) => new()
    {
        Name = name,
        Type = "ss",
        Address = "ss.example.com",
        Port = 8388,
        ExtraParams = new Dictionary<string, System.Text.Json.Nodes.JsonNode>
        {
            ["method"] = System.Text.Json.Nodes.JsonValue.Create("aes-256-gcm")!,
            ["password"] = System.Text.Json.Nodes.JsonValue.Create(password)!,
        },
    };
}
