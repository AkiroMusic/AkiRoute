using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Deterministic lifecycle tests for process ownership and ordered state
/// publication. A controllable fake process stands in for xray so exit timing —
/// before readiness, during readiness, after a newer generation started — is
/// exercised with barriers instead of sleeps.
/// </summary>
public class XrayLifecycleTests : IDisposable
{
    private const string Uuid = "b831381d-6324-4d53-ad4f-8cda48b30811";

    private readonly string _tempDir;
    private string _configPath = string.Empty;
    private readonly List<XrayService> _services = new();

    public XrayLifecycleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "akiroute-lifecycle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }
        _services.Clear();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task UnconfirmedStop_BlocksStartAndPreservesConfig()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        using var started = service;
        Assert.True(await StartAsync(service));
        factory.Created[0].KillHonored = false;
        factory.Created[0].WaitHonored = false;

        var stopped = await service.StopAsync();

        Assert.False(stopped);
        var snapshot = service.State;
        Assert.Equal(XrayServiceState.StopUnconfirmed, snapshot.State);
        Assert.True(snapshot.HasOwnedProcess);
        Assert.False(snapshot.IsRunning);
        Assert.True(File.Exists(_configPath), "unconfirmed stop must keep the credential-bearing config");

        var restarted = await StartAsync(service);

        Assert.False(restarted);
        Assert.Single(factory.Created);
        Assert.True(File.Exists(_configPath));
    }

    [Fact]
    public async Task StartCommit_ExitBeforePublish_DoesNotPublishStaleRunning()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        var states = Subscribe(service);
        service.ReadinessProbeForTests = (_, _) =>
        {
            factory.Created[0].Exit(2);
            return Task.FromResult(true);
        };

        var started = await StartAsync(service);

        Assert.False(started);
        Assert.DoesNotContain(XrayServiceState.Running, states);
        Assert.NotEqual(XrayServiceState.Running, service.State.State);
        Assert.False(service.IsRunning);
    }

    [Fact]
    public async Task OldExitAfterNewGeneration_DoesNotChangeSnapshotOrPublishFailure()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        var states = Subscribe(service);
        Assert.True(await StartAsync(service));
        var first = factory.Created[0];
        first.SuppressExitEvent = true;
        Assert.True(await service.StopAsync());

        Assert.True(await StartAsync(service));
        var afterRestartRevision = service.State.Revision;
        states.Clear();

        first.RaiseExitedLate();

        Assert.Equal(XrayServiceState.Running, service.State.State);
        Assert.True(service.State.Revision >= afterRestartRevision);
        Assert.Equal(2, service.State.Generation);
        Assert.Empty(states);
        Assert.Null(service.LastCrashSummary);
    }

    [Fact]
    public async Task OldOutput_DoesNotEnterNewCrashTail()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        Assert.True(await StartAsync(service));
        var first = factory.Created[0];
        first.SuppressExitEvent = true;
        Assert.True(await service.StopAsync());
        Assert.True(await StartAsync(service));

        first.Emit("old-generation-line");

        Assert.DoesNotContain("old-generation-line", service.RecentLogs);
    }

    [Fact]
    public async Task ImmediateExitBeforeReadiness_FailsWithoutRunning()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        var states = Subscribe(service);
        service.ReadinessProbeForTests = (_, _) =>
        {
            factory.Created[0].Exit(3);
            return Task.FromResult(false);
        };

        var started = await StartAsync(service);

        Assert.False(started);
        Assert.DoesNotContain(XrayServiceState.Running, states);
        Assert.Equal(XrayServiceState.Failed, service.State.State);
        Assert.False(File.Exists(_configPath), "confirmed start failure must drop the credential config");
    }

    [Fact]
    public async Task RepeatedStop_IsIdempotent()
    {
        var factory = new FakeProcessFactory();
        using var service = NewService(factory);
        Assert.True(await StartAsync(service));

        Assert.True(await service.StopAsync());
        Assert.True(await service.StopAsync());

        Assert.Equal(XrayServiceState.Stopped, service.State.State);
        Assert.False(service.State.HasOwnedProcess);
    }

    private XrayService NewService(FakeProcessFactory factory)
    {
        var exe = Path.Combine(_tempDir, "xray.exe");
        File.WriteAllText(exe, "placeholder");
        _configPath = NewConfigPath();
        var service = new XrayService(exe, _configPath, factory);
        // The fake engine never binds a socket; readiness is controlled per test.
        service.ReadinessProbeForTests = static (_, _) => Task.FromResult(true);
        _services.Add(service);
        return service;
    }

    private string NewConfigPath() => Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".json");

    private static Task<bool> StartAsync(XrayService service)
    {
        var port = PortFinder.FindFreePort(42000, 28);
        Assert.NotEqual(0, port);
        return service.StartAsync(VlessNode(), Array.Empty<ProcessRule>(), ProxyMode.Global, port);
    }

    private static ConcurrentQueue<XrayServiceState> Subscribe(XrayService service)
    {
        var states = new ConcurrentQueue<XrayServiceState>();
        service.StateChanged += (_, state) => states.Enqueue(state);
        return states;
    }

    private static ProxyNode VlessNode() => new()
    {
        Type = "vless",
        Address = "127.0.0.1",
        Port = 1,
        ExtraParams = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["uuid"] = JsonValue.Create(Uuid)!,
            ["encryption"] = JsonValue.Create("none")!,
        },
    };

    private sealed class FakeProcessFactory : IEngineProcessFactory
    {
        public List<FakeEngineProcess> Created { get; } = new();

        public IEngineProcess Create()
        {
            var process = new FakeEngineProcess();
            Created.Add(process);
            return process;
        }
    }

    private sealed class FakeEngineProcess : IEngineProcess
    {
        private readonly object _gate = new();
        private readonly ManualResetEventSlim _exitedSignal = new(false);
        private bool _exited;
        private bool _exitRaised;

        public event EventHandler? Exited;
        public event EventHandler<string>? OutputLine;

        public bool KillHonored { get; set; } = true;
        public bool WaitHonored { get; set; } = true;
        public bool SuppressExitEvent { get; set; }

        public bool HasExited
        {
            get
            {
                lock (_gate)
                {
                    return _exited;
                }
            }
        }

        public int Id => 4242;
        public int ExitCode { get; private set; }

        public bool Start(ProcessStartInfo startInfo) => true;
        public void BeginOutputRead()
        {
        }

        public void WaitForOutputDrain(int milliseconds)
        {
        }

        public void KillTree()
        {
            if (KillHonored)
            {
                Exit(1);
            }
        }

        public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!WaitHonored)
            {
                return Task.FromResult(false);
            }
            return Task.Run(() => _exitedSignal.Wait(timeout, cancellationToken), CancellationToken.None);
        }

        public void Exit(int code)
        {
            lock (_gate)
            {
                if (_exited)
                {
                    return;
                }
                _exited = true;
                ExitCode = code;
            }
            _exitedSignal.Set();
            if (!SuppressExitEvent)
            {
                RaiseExitedLate();
            }
        }

        public void RaiseExitedLate()
        {
            lock (_gate)
            {
                if (_exitRaised || !_exited)
                {
                    return;
                }
                _exitRaised = true;
            }
            Exited?.Invoke(this, EventArgs.Empty);
        }

        public void Emit(string line) => OutputLine?.Invoke(this, line);

        public void Dispose()
        {
        }
    }
}
