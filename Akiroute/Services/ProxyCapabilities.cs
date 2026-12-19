namespace Akiroute.Services;

/// <summary>
/// Single source of truth for the outbound protocols the bundled engine can
/// actually run. Import, editor choices, validation and docs derive from here;
/// adding a protocol is a deliberate change in one place.
/// </summary>
public static class ProxyCapabilities
{
    /// <summary>Ordered protocols supported by the bundled Xray 26.x engine.</summary>
    public static readonly string[] SupportedTypeList =
    {
        "vless", "vmess", "ss", "trojan", "hysteria2",
    };

    /// <summary>Set view of <see cref="SupportedTypeList"/> for O(1) checks.</summary>
    public static readonly IReadOnlySet<string> SupportedTypes =
        new HashSet<string>(SupportedTypeList, StringComparer.Ordinal);

    /// <summary>
    /// Transports the bundled Xray 26.x engine still accepts. HTTP/H2 was
    /// removed from the engine (migrated to XHTTP) and must be rejected at the
    /// import/edit boundary instead of generating a config the engine refuses.
    /// </summary>
    public static readonly string[] SupportedTransportList =
    {
        "tcp", "ws", "grpc", "httpupgrade",
    };

    /// <summary>Transports the engine removed; imports must reject them.</summary>
    public static readonly IReadOnlySet<string> RemovedTransports =
        new HashSet<string>(["h2", "http"], StringComparer.Ordinal);

    public static bool IsSupported(string? type) => type is not null && SupportedTypes.Contains(type);

    /// <summary>True when <paramref name="network"/> is a transport the engine no longer ships.</summary>
    public static bool IsRemovedTransport(string? network) =>
        network is not null && RemovedTransports.Contains(network);
}
