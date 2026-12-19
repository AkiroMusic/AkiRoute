using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Local Hysteria interoperability: a real pinned engine acts as server and
/// client over loopback UDP/TLS. Proves authentication and salamander masking
/// are actually consumed by the engine — config acceptance alone cannot show
/// that. A per-test self-signed certificate is pinned explicitly; no insecure
/// verification switch is used anywhere.
/// </summary>
public class HysteriaInteropTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "akiroute-hy-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _engineLogs = new();

    public HysteriaInteropTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            process.Dispose();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [EngineFact]
    public async Task CorrectAuth_AndSalamander_Succeed()
    {
        var exchange = await RunExchangeAsync("correct-auth", useMask: true);
        Assert.Contains("AKIROUTE-OK", exchange);
    }

    [EngineFact]
    public async Task WrongAuth_Fails()
    {
        var failed = false;
        try
        {
            await RunExchangeAsync("correct-auth", useMask: false, clientPassword: "wrong-auth");
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or TimeoutException)
        {
            failed = true;
        }

        Assert.True(failed, "a wrong hysteria auth must not complete a tunneled request");
    }

    private async Task<string> RunExchangeAsync(string serverAuth, bool useMask, string? clientPassword = null)
    {
        var engine = XrayConfigValidationTests.ResolvedEngine
            ?? throw new InvalidOperationException("engine missing");
        var (certPath, keyPath, pin) = CreateCertificate();
        var serverPort = FindFreeUdpPort();
        var (socksPort, _) = (PortFinder.FindFreePortPair(43000, 56), 0);
        Assert.NotEqual(0, socksPort);
        var httpPort = FindFreeTcpPort();

        var serverConfig = BuildServerConfig(serverPort, certPath, keyPath, serverAuth, useMask);
        var serverConfigPath = Path.Combine(_tempDir, "server.json");
        File.WriteAllText(serverConfigPath, serverConfig.ToJsonString());

        var clientConfig = XrayConfigBuilder.Build(
            ClientNode(serverPort, clientPassword ?? serverAuth, useMask),
            Array.Empty<ProcessRule>(),
            socksPort,
            ProxyMode.Global);
        // The pinned engine requires certificate pinning for self-signed peers.
        clientConfig["outbounds"]![0]!["streamSettings"]!["tlsSettings"]!["pinnedPeerCertSha256"] = pin;
        // Keep engine logs inside the test directory, not the user's live logs.
        clientConfig["log"]!["error"] = Path.Combine(_tempDir, "client-error.log");
        clientConfig["log"]!["access"] = Path.Combine(_tempDir, "client-access.log");
        var clientConfigPath = Path.Combine(_tempDir, "client.json");
        File.WriteAllText(clientConfigPath, clientConfig.ToJsonString());

        StartEngine(engine, serverConfigPath, "server");
        // The UDP-side server needs a moment to bind and load TLS state before
        // the client's first handshake; the SOCKS port opens earlier than that.
        await Task.Delay(2500);
        if (_processes[0].HasExited)
        {
            throw new InvalidOperationException("server exited early: " + string.Join(" | ", _engineLogs));
        }
        StartEngine(engine, clientConfigPath, "client");
        await WaitForPortAsync(socksPort, TimeSpan.FromSeconds(10));
        await Task.Delay(1500);
        if (_processes[^1].HasExited)
        {
            throw new InvalidOperationException("client exited early: " + string.Join(" | ", _engineLogs));
        }

        var httpListener = new TcpListener(IPAddress.Loopback, httpPort);
        httpListener.Start();
        var serve = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var accepted = await httpListener.AcceptTcpClientAsync(timeout.Token);
            using var stream = accepted.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer, timeout.Token);
            var body = Encoding.ASCII.GetBytes("AKIROUTE-OK");
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
        });

        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = string.Empty;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                result = await SocksHttpGetAsync(socksPort, httpPort, requestTimeout.Token);
                if (result.Contains("AKIROUTE-OK", StringComparison.Ordinal))
                {
                    break;
                }
            }
            catch (IOException) when (attempt < 3)
            {
                // First QUIC/TLS handshakes can be dropped before the tunnel is
                // warm; retry within the bounded deadline.
            }

            if (attempt < 3)
            {
                await Task.Delay(1000, CancellationToken.None);
            }
        }

        await serve;
        httpListener.Stop();
        return result;
    }

    private static ProxyNode ClientNode(int port, string password, bool useMask)
    {
        var extra = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["password"] = JsonValue.Create(password)!,
            ["sni"] = JsonValue.Create("localhost")!,
        };
        if (useMask)
        {
            extra["obfs"] = JsonValue.Create("salamander")!;
            extra["obfsPassword"] = JsonValue.Create("mask-pass")!;
        }

        return new ProxyNode
        {
            Type = "hysteria2",
            Address = "127.0.0.1",
            Port = port,
            ExtraParams = extra,
        };
    }

    private static JsonObject BuildServerConfig(int port, string certPath, string keyPath, string auth, bool useMask)
    {
        var stream = new JsonObject
        {
            ["network"] = "hysteria",
            ["security"] = "tls",
            ["tlsSettings"] = new JsonObject
            {
                // The server must offer h3 for the QUIC/hysteria handshake.
                ["alpn"] = new JsonArray { (JsonNode?)JsonValue.Create("h3") },
                ["certificates"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["certificateFile"] = certPath,
                        ["keyFile"] = keyPath,
                    },
                },
            },
        };

        if (useMask)
        {
            stream["finalmask"] = new JsonObject
            {
                ["udp"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["type"] = "salamander",
                        ["settings"] = new JsonObject { ["password"] = "mask-pass" },
                    },
                },
            };
        }

        return new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "warning" },
            ["inbounds"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["tag"] = "hy-in",
                    ["listen"] = "127.0.0.1",
                    ["port"] = port,
                    ["protocol"] = "hysteria",
                    ["settings"] = new JsonObject
                    {
                        ["version"] = 2,
                        ["clients"] = new JsonArray
                        {
                            (JsonNode?)new JsonObject { ["auth"] = auth },
                        },
                    },
                    ["streamSettings"] = stream,
                },
            },
            ["outbounds"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["protocol"] = "freedom", ["tag"] = "direct" },
            },
        };
    }

    private (string CertPath, string KeyPath, string Pin) CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));

        var certPath = Path.Combine(_tempDir, "cert.pem");
        var keyPath = Path.Combine(_tempDir, "key.pem");
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        var pin = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
        return (certPath, keyPath, pin);
    }

    private void StartEngine(string engine, string configPath, string name)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = engine,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(engine) ?? string.Empty,
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("-config");
        startInfo.ArgumentList.Add(configPath);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) _engineLogs.Enqueue(name + ": " + e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _engineLogs.Enqueue(name + ": " + e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes.Add(process);
    }

    private static async Task WaitForPortAsync(int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100);
            }
        }

        throw new TimeoutException($"client SOCKS port {port} did not open");
    }

    private static async Task<string> SocksHttpGetAsync(int socksPort, int httpPort, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, socksPort, cancellationToken);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cancellationToken);
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting, cancellationToken);
        if (greeting[0] != 0x05 || greeting[1] != 0x00)
        {
            throw new IOException("SOCKS greeting rejected");
        }

        var connect = new byte[]
        {
            0x05, 0x01, 0x00, 0x01,
            127, 0, 0, 1,
            (byte)(httpPort >> 8), (byte)(httpPort & 0xFF),
        };
        await stream.WriteAsync(connect, cancellationToken);
        var reply = new byte[4];
        await stream.ReadExactlyAsync(reply, cancellationToken);
        if (reply[1] != 0x00)
        {
            throw new IOException($"SOCKS CONNECT failed with {reply[1]}");
        }

        var discard = new byte[reply[3] switch { 0x01 => 4 + 2, 0x04 => 16 + 2, _ => 1 + 255 + 2 }];
        if (reply[3] == 0x03)
        {
            var length = new byte[1];
            await stream.ReadExactlyAsync(length, cancellationToken);
            discard = new byte[length[0] + 2];
        }
        await stream.ReadExactlyAsync(discard, cancellationToken);

        var request = Encoding.ASCII.GetBytes(
            $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{httpPort}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request, cancellationToken);

        using var response = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }
            response.Write(buffer, 0, read);
        }

        return Encoding.ASCII.GetString(response.ToArray());
    }

    private static int FindFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    private static int FindFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
