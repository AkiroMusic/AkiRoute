using System.Text;
using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Bounded-import contract: unsupported schemes are reported, oversize input is
/// rejected before parsing, node counts are capped, and deeply nested Clash
/// raw configs cannot exhaust the stack.
/// </summary>
public class NodeImportValidationTests
{
    private const string Uuid = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public void UnsupportedScheme_IsReportedAndValidLinksSurvive()
    {
        var userInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:fixture-pass"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var input = $"tuic://{Uuid}:pass@tuic.example.com:443#tuic\nss://{userInfo}@ss.example.com:8388#ss";

        var result = NodeLinkParser.ParseDetailed(input);

        Assert.Single(result.Nodes);
        Assert.Contains(result.Warnings, w => w.Code == "Import.UnsupportedScheme" && w.Message.Contains("tuic"));
    }

    [Fact]
    public void OversizeInput_IsRejectedBeforeParsing()
    {
        var input = new string('a', NodeLinkParser.MaxImportBytes + 1);

        var result = NodeLinkParser.ParseDetailed(input);

        Assert.Empty(result.Nodes);
        Assert.Contains(result.Warnings, w => w.Code == "Import.TooLarge");
    }

    [Fact]
    public void NodeCount_IsCapped()
    {
        var userInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:fixture-pass"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var builder = new StringBuilder();
        for (var i = 0; i < NodeLinkParser.MaxNodesPerImport + 5; i++)
        {
            builder.Append("ss://").Append(userInfo).Append("@ss").Append(i)
                .Append(".example.com:8388#n").Append(i).Append('\n');
        }

        var result = NodeLinkParser.ParseDetailed(builder.ToString());

        Assert.Equal(NodeLinkParser.MaxNodesPerImport, result.Nodes.Count);
        Assert.Contains(result.Warnings, w => w.Code == "Import.TooManyNodes");
    }

    [Fact]
    public void DeeplyNestedClashRawConfig_DoesNotThrow()
    {
        var nested = new StringBuilder("proxies:\n  - name: deep\n    type: ss\n    server: ss.example.com\n    port: 8388\n    cipher: aes-256-gcm\n    password: pass\n    extra:\n");
        var indent = "      ";
        for (var depth = 0; depth < 40; depth++)
        {
            nested.Append(indent).Append("layer").Append(depth).Append(":\n");
            indent += "  ";
        }
        nested.Append(indent).Append("value: end\n");

        var nodes = ClashConfigParser.Parse(nested.ToString());

        var node = Assert.Single(nodes);
        Assert.NotNull(node.RawConfig);
        // The depth guard truncates the raw snapshot rather than recursing to 40.
        Assert.DoesNotContain("layer39", node.RawConfig, StringComparison.Ordinal);
    }

    [Fact]
    public void Capabilities_ExcludeTuic()
    {
        Assert.True(ProxyCapabilities.IsSupported("hysteria2"));
        Assert.False(ProxyCapabilities.IsSupported("tuic"));
        Assert.Equal(5, ProxyCapabilities.SupportedTypeList.Length);
    }

    [Fact]
    public void RemovedHttpTransportLinks_AreSkippedWithWarning()
    {
        // The bundled engine removed HTTP/H2 transport (migrated to XHTTP):
        // a vmess link with net=h2 is skipped with a dedicated warning while a
        // supported link in the same input still imports.
        var ssUserInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:fixture-pass"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var vmessPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"add\":\"h2.example.com\",\"port\":\"443\",\"id\":\"" + Uuid + "\",\"aid\":\"0\",\"net\":\"h2\"}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var result = NodeLinkParser.ParseDetailed(
            $"ss://{ssUserInfo}@ss.example.com:8388#ss\nvmess://{vmessPayload}");

        var node = Assert.Single(result.Nodes);
        Assert.Equal("ss", node.Type);
        Assert.Contains(result.Warnings, w =>
            w.Code == "Import.UnsupportedTransport" && w.Message.Contains("XHTTP"));
    }

    [Fact]
    public void HttpUpgradeLinks_AreImported()
    {
        // httpupgrade is accepted by the bundled engine; a vless link carrying
        // type=httpupgrade must import with host/path preserved.
        var vlessQuery = "uuid=" + Uuid + "&type=httpupgrade&host=cdn.example.com&path=%2Fupgrade&security=tls&sni=cdn.example.com";
        var result = NodeLinkParser.ParseDetailed($"vless://{Uuid}@up.example.com:443?{vlessQuery}#Up");

        var node = Assert.Single(result.Nodes);
        Assert.Equal("vless", node.Type);
        Assert.Equal("httpupgrade", node.ExtraParams!["network"]!.GetValue<string>());
        Assert.Equal("cdn.example.com", node.ExtraParams["host"]!.GetValue<string>());
        Assert.Equal("/upgrade", node.ExtraParams["path"]!.GetValue<string>());
        Assert.Empty(result.Warnings);
    }
}
