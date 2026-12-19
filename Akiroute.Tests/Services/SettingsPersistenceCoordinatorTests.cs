using System.Collections.Concurrent;
using Akiroute.Helpers;
using Akiroute.Models;
using Akiroute.Services;
using Akiroute.ViewModels;

namespace Akiroute.Tests.Services;

/// <summary>
/// Persistence-queue behavior: saves capture a deep snapshot at call time,
/// serialize writes, and stay silent while a restore holds the queue.
/// </summary>
public class SettingsPersistenceCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public SettingsPersistenceCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "akiroute-persist", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_CapturesSnapshotBeforeMutation()
    {
        var settings = new AppSettings { Port = 9090 };
        settings.Nodes.Add(Node("one"));
        var captureCount = -1;
        using var coordinator = new SettingsPersistenceCoordinator(
            _configPath,
            () => { captureCount = settings.Nodes.Count; return settings; });

        // Call captures synchronously; the added node must not leak into this save.
        var save = coordinator.SaveAsync();
        settings.Nodes.Add(Node("two"));
        await save;
        Assert.Equal(1, captureCount);

        var loaded = SettingsService.Load(_configPath);
        Assert.Single(loaded.Nodes);
        Assert.Equal("one", loaded.Nodes[0].Name);
    }

    [Fact]
    public void SaveNow_WritesCurrentSnapshot()
    {
        var settings = new AppSettings { Port = 9091 };
        using var coordinator = new SettingsPersistenceCoordinator(_configPath, () => settings);

        coordinator.SaveNow();

        Assert.Equal(9091, SettingsService.Load(_configPath).Port);
    }

    [Fact]
    public async Task PauseAsync_BlocksAutosaveUntilReleased()
    {
        var settings = new AppSettings { Port = 9092 };
        using var coordinator = new SettingsPersistenceCoordinator(_configPath, () => settings);

        var lease = await coordinator.PauseAsync();
        coordinator.SaveNow();
        Assert.False(File.Exists(_configPath));

        await lease.DisposeAsync();
        coordinator.SaveNow();
        Assert.True(File.Exists(_configPath));
    }

    [Fact]
    public void Capture_IsDeepCopy()
    {
        var settings = new AppSettings { Port = 9093 };
        settings.Nodes.Add(Node("original"));

        var captured = SettingsSnapshot.Capture(settings);
        settings.Nodes.Add(Node("extra"));

        Assert.Single(captured.Nodes);
        Assert.Equal("original", captured.Nodes[0].Name);
    }

    /// <summary>
    /// Regression for the F01 snapshot race (real production types): one flow
    /// mutates <c>Settings.Nodes</c> through the view model's real feed-commit
    /// path while another thread loops <see cref="SettingsPersistenceCoordinator.SaveNow"/>.
    /// Both serialize on the SAME state thread (the injected dispatcher), so no
    /// exception may escape the save loop and every written document must parse.
    /// The mutator runs SEQUENTIAL updates with alternating disjoint bodies so
    /// every commit actually churns a wide node list — the shape that reproduced
    /// the arbitration crash.
    /// </summary>
    [Fact]
    public async Task SnapshotSave_ConcurrentNodeMutation_DoesNotThrowOrTear()
    {
        var configPath = Path.Combine(_tempDir, "race-settings.json");
        using var pump = new StateThreadPump();
        var dispatcher = pump.Dispatcher;

        var settings = new AppSettings();
        using var coordinator = new SettingsPersistenceCoordinator(
            configPath,
            () => settings,
            onError: null,
            stateDispatcher: dispatcher);

        var ping = new PingService(new StubTester());
        var vm = new NodeListViewModel(settings, ping, static action => action(), dispatcher);

        // Seed one feed with a WIDE body: a wide list lengthens the JSON
        // snapshot window, matching the crash shape.
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(BigFeed("seed", 60));
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        var feed = Assert.Single(settings.Subscriptions);

        var flip = 0;
        vm.SubscriptionFetchOverrideForTests = (_, _) =>
        {
            var index = Interlocked.Increment(ref flip);
            return Task.FromResult(BigFeed(index % 2 == 0 ? "even" : "odd", 60));
        };

        var saveErrors = new List<Exception>();
        var saver = Task.Run(() =>
        {
            try
            {
                // The save loop mirrors the arbitration repro: capture + write
                // + reload while the commit path mutates the live lists.
                for (var i = 0; i < 300; i++)
                {
                    coordinator.SaveNow();
                    var loaded = SettingsService.Load(configPath);
                    Assert.NotNull(loaded.Nodes);
                }
            }
            catch (Exception ex)
            {
                lock (saveErrors)
                {
                    saveErrors.Add(ex);
                }
            }
        });

        // Sequential updates: every fetch holds a fresh generation, so every
        // commit applies and churns ~60 owned nodes per round.
        var mutator = Task.Run(async () =>
        {
            for (var i = 0; i < 60; i++)
            {
                await vm.UpdateSubscriptionAsync(feed).ConfigureAwait(false);
            }
        });

        await mutator;
        await saver;
        Assert.Empty(saveErrors);

        // Final deterministic save: the persisted document matches the live state.
        coordinator.SaveNow();
        var final = SettingsService.Load(configPath);
        Assert.Equal(settings.Nodes.Count, final.Nodes.Count);
        Assert.Equal(settings.Subscriptions.Count, final.Subscriptions.Count);
    }

    /// <summary>A wide ss-link body used to lengthen the snapshot window.</summary>
    private static string BigFeed(string hostPrefix, int count)
    {
        var userInfo = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("aes-256-gcm:race-pass"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append($"ss://{userInfo}@{hostPrefix}{i}.example.com:8388#N{i}\n");
        }

        return builder.ToString();
    }

    private static ProxyNode Node(string name) => new()
    {
        Name = name,
        Type = "ss",
        Address = "203.0.113.10",
        Port = 8388,
    };

    /// <summary>
    /// Deterministic F01 boundary check: with a dispatcher bound, the snapshot
    /// capture (the JSON serialization of the live settings) must run ON the
    /// state thread — the same thread every <c>Settings.Nodes</c> commit is
    /// marshaled to.
    /// </summary>
    [Fact]
    public void Capture_RunsOnStateThread()
    {
        using var pump = new StateThreadPump();
        Thread? captureThread = null;
        var settings = new AppSettings();
        using var coordinator = new SettingsPersistenceCoordinator(
            _configPath,
            () => { captureThread = Thread.CurrentThread; return settings; },
            stateDispatcher: pump.Dispatcher);

        coordinator.SaveNow();

        Assert.Same(pump.Thread, captureThread);
    }

    /// <summary>
    /// Minimal stand-in for the WinUI DispatcherQueue: a dedicated worker thread
    /// draining an action queue, with has-thread-access semantics matching the
    /// production <see cref="UiStateDispatcher"/>.
    /// </summary>
    private sealed class StateThreadPump : IDisposable
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly ManualResetEventSlim _stopped = new(false);
        private readonly Thread _thread;

        /// <summary>Dispatcher bound to this pump's worker thread.</summary>
        public UiStateDispatcher Dispatcher { get; }

        /// <summary>The pump's worker thread — the simulated state thread.</summary>
        public Thread Thread => _thread;

        public StateThreadPump()
        {
            // The lambda reads _thread lazily (at invocation), so initializing
            // the dispatcher before the thread field is safe.
            Dispatcher = new UiStateDispatcher(
                action =>
                {
                    _queue.Enqueue(action);
                    return true;
                },
                () => Thread.CurrentThread == _thread);

            _thread = new Thread(PumpLoop)
            {
                IsBackground = true,
                Name = "akiroute-test-state-thread",
            };
            _thread.Start();
        }

        private void PumpLoop()
        {
            while (!_stopped.IsSet)
            {
                while (_queue.TryDequeue(out var action))
                {
                    action();
                }

                Thread.Sleep(1);
            }

            // Drain whatever remains so a queued capture never hangs a waiter.
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }

        public void Dispose()
        {
            _stopped.Set();
            _thread.Join(TimeSpan.FromSeconds(5));
            _stopped.Dispose();
        }
    }

    private sealed class StubTester : IProxyTester
    {
        public Task<long?> MeasureAsync(ProxyNode node, CancellationToken cancellationToken) =>
            Task.FromResult<long?>(42);
    }
}
