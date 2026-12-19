using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Akiroute.Helpers;
using Akiroute.Models;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Akiroute.Tests")]

namespace Akiroute.Services;

/// <summary>Lifecycle state of the xray subprocess.</summary>
public enum XrayServiceState
{
    /// <summary>The xray process is not running.</summary>
    Stopped,

    /// <summary>A start was requested and the process is being launched.</summary>
    Starting,

    /// <summary>The xray process is running and the local inbound is listening.</summary>
    Running,

    /// <summary>The last start attempt failed or the process crashed.</summary>
    Failed,

    /// <summary>
    /// A stop/failed start could not confirm the engine exit. The process
    /// handle and credential-bearing config are still owned by this service and
    /// no new start is allowed until the exit is confirmed.
    /// </summary>
    StopUnconfirmed,
}

/// <summary>
/// Manages the xray-core subprocess lifecycle: launching, stdout/stderr log
/// capture, crash detection, and local inbound port resolution. Pure .NET by
/// design — no WinUI or DispatcherQueue — so it can be consumed from the x64
/// test host; view models subscribe to <see cref="LogReceived"/> /
/// <see cref="StateChanged"/> / <see cref="SnapshotChanged"/> and marshal to
/// the UI thread themselves.
/// </summary>
public sealed class XrayService : IDisposable
{
    /// <summary>Maximum number of recent log lines kept for the crash tail ring.</summary>
    // Internal (not private) so the test assembly can size its assertions
    // against the real capacity via InternalsVisibleTo instead of hardcoding.
    internal const int LogRingCapacity = 500;

    /// <summary>Maximum lines included in a crash summary.</summary>
    private const int CrashSummaryLines = 20;

    /// <summary>Maximum characters included in a crash summary.</summary>
    private const int CrashSummaryChars = 4000;

    private const int ReadinessTimeoutMs = 3000;
    private const int ReadinessPollMs = 300;
    private const int ProbeConnectTimeoutMs = 200;

    /// <summary>Serializes start/stop so concurrent lifecycle calls never race.</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    /// <summary>Guards the mutable state: ring buffer, process reference, snapshot.</summary>
    private readonly object _gate = new();

    /// <summary>Serializes snapshot publication so notifications follow revision order.</summary>
    private readonly object _notifyGate = new();

    private readonly Queue<string> _recentLogs = new(LogRingCapacity);
    private readonly IEngineProcessFactory _processFactory;

    private readonly string _xrayExePath;
    private readonly string _configTempPath;
    private readonly string _rulesDir;

    private IEngineProcess? _process;
    private long _generation;
    private long _revision;
    private long _lastNotifiedRevision;
    private EngineStateSnapshot _snapshot = new(0, 0, XrayServiceState.Stopped, false, false, 0, 0, null);
    private bool _stopping;
    private bool _disposed;

    /// <summary>Raised for every stdout/stderr line emitted by the xray process.</summary>
    public event EventHandler<string>? LogReceived;

    /// <summary>Raised whenever the service transitions between lifecycle states.</summary>
    public event EventHandler<XrayServiceState>? StateChanged;

    /// <summary>Raised with the committed snapshot, in revision order.</summary>
    public event EventHandler<EngineStateSnapshot>? SnapshotChanged;

    /// <summary>PID of the process this service still owns, or null.</summary>
    public int? OwnedProcessId
    {
        get
        {
            lock (_gate)
            {
                return _process is null ? null : GetIdSafely(_process);
            }
        }
    }

    /// <summary>Latest committed lifecycle snapshot.</summary>
    public EngineStateSnapshot State
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>True while the engine is healthy and considered running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>The loopback port the SOCKS inbound is bound to (0 before a successful start).</summary>
    public int LocalPort { get; private set; }

    /// <summary>The last <see cref="LogRingCapacity"/> log lines, in arrival order.</summary>
    public IReadOnlyList<string> RecentLogs => SnapshotLogs();

    /// <summary>Exit code of the last xray process that ran (0 when none has exited).</summary>
    public int ExitCode { get; private set; }

    /// <summary>
    /// Tail excerpt (or a failure reason) set when the process crashes or a
    /// start attempt fails; consumed by the UI crash dialog.
    /// </summary>
    public string? LastCrashSummary { get; private set; }

    /// <summary>
    /// Test seam: replaces the TCP readiness probe with a controllable result.
    /// Production never sets this.
    /// </summary>
    internal Func<int, CancellationToken, Task<bool>>? ReadinessProbeForTests { get; set; }

    /// <summary>
    /// Creates a new xray process manager using the production process adapter.
    /// </summary>
    /// <param name="xrayExePath">Path to xray.exe; defaults to <see cref="AppPaths.XrayExe"/>.</param>
    /// <param name="configTempPath">Path to write the per-start config file; defaults to <see cref="AppPaths.XrayConfigTemp"/>.</param>
    public XrayService(string? xrayExePath = null, string? configTempPath = null)
        : this(xrayExePath, configTempPath, new SystemEngineProcessFactory())
    {
    }

    /// <summary>Creates the service with an injectable process factory (test seam).</summary>
    internal XrayService(string? xrayExePath, string? configTempPath, IEngineProcessFactory processFactory)
    {
        _xrayExePath = xrayExePath ?? AppPaths.XrayExe;
        _configTempPath = configTempPath ?? AppPaths.XrayConfigTemp;
        _rulesDir = AppPaths.RulesDir;
        _processFactory = processFactory ?? throw new ArgumentNullException(nameof(processFactory));
    }

    /// <summary>
    /// Kills any orphaned xray process whose <c>MainModule.FileName</c> matches
    /// <paramref name="enginePath"/>. Called on startup to clean up crashes
    /// that left the engine running from a previous session. Only processes in
    /// the CURRENT session are touched — another user's same-path engine is
    /// never terminated.
    /// </summary>
    public static void KillOrphanedEngine(string enginePath)
    {
        var currentSession = Process.GetCurrentProcess().SessionId;
        foreach (var proc in Process.GetProcessesByName("xray"))
        {
            try
            {
                if (proc.SessionId != currentSession)
                {
                    continue;
                }

                var mainModule = proc.MainModule;
                if (mainModule is not null
                    && string.Equals(mainModule.FileName, enginePath, StringComparison.OrdinalIgnoreCase))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                    AppLogger.Info($"killed orphaned engine pid={proc.Id}, path matched");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The process exited or its module info is inaccessible mid-check; safe to ignore.
                Debug.WriteLine($"[XrayService] Orphan cleanup: could not inspect/kill process {proc.Id}: {ex.Message}");
                AppLogger.Warn($"[XrayService] Orphan cleanup: could not inspect/kill process {proc.Id}: {ex.Message}");
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    /// <summary>
    /// Deletes the leftover generated config (if any) at startup. The config
    /// carries node credentials, so a copy abandoned by a crash must not sit
    /// in the shared temp directory indefinitely.
    /// </summary>
    public static void CleanupOrphanedTempConfig()
    {
        try
        {
            // Both the config itself and its staging file carry credentials.
            foreach (var leftover in new[] { AppPaths.XrayConfigTemp, AppPaths.XrayConfigTemp + ".tmp" })
            {
                if (File.Exists(leftover))
                {
                    File.Delete(leftover);
                    AppLogger.Info("deleted orphaned xray temp config from a previous session");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn($"[XrayService] Could not delete orphaned temp config: {ex.Message}");
        }
    }

    /// <summary>
    /// Rotates the xray access/error logs when they exceed
    /// <paramref name="maxBytes"/> (single ".old" generation, same policy as
    /// <see cref="AppLogger"/>). The engine appends without bound, so without
    /// this the access log — which is also the activity sample source — grows
    /// forever. Never throws.
    /// </summary>
    public static void RotateEngineLogs(long maxBytes = 2 * 1024 * 1024)
    {
        Rotate(Path.Combine(AppPaths.LogsDir, "akiroute-xray-access.log"), maxBytes);
        Rotate(Path.Combine(AppPaths.LogsDir, "akiroute-xray-error.log"), maxBytes);

        static void Rotate(string path, long maxBytes)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length <= maxBytes)
                {
                    return;
                }

                var old = path + ".old";
                if (File.Exists(old))
                {
                    File.Delete(old);
                }

                File.Move(path, old);
                AppLogger.Info($"[XrayService] Rotated engine log {path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Warn($"[XrayService] Engine log rotation failed for {path}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Best-effort removal of this service's generated config file. Called
    /// whenever the engine is stopped or disposed so node credentials do not
    /// linger in the temp directory while the proxy is not running.
    /// </summary>
    private void DeleteConfigTemp()
    {
        try
        {
            if (File.Exists(_configTempPath))
            {
                File.Delete(_configTempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[XrayService] Could not delete temp config {_configTempPath}: {ex.Message}");
            AppLogger.Warn($"[XrayService] Could not delete temp config {_configTempPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts the xray subprocess for the given node: resolves a free local port,
    /// builds and atomically writes the config, launches the process, and probes
    /// until the SOCKS inbound listens (bounded by a hard 3s timeout and the
    /// cancellation token). Returns false when already running or when a
    /// previously owned process's exit is still unconfirmed.
    /// </summary>
    /// <returns>True when the process is running and the inbound is reachable.</returns>
    public async Task<bool> StartAsync(
        ProxyNode node,
        IReadOnlyList<ProcessRule> processRules,
        ProxyMode mode,
        int preferredPort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(processRules);

        try
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            return await StartCoreAsync(node, processRules, mode, preferredPort, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Stops the xray subprocess if one is running. Kills the process tree and
    /// waits for it to actually exit (bounded by a second-chance kill), then
    /// transitions to <see cref="XrayServiceState.Stopped"/> — or
    /// <see cref="XrayServiceState.StopUnconfirmed"/> when the exit could not be
    /// confirmed. A no-op (returns true) when nothing is running.
    /// </summary>
    /// <returns>True when no engine is running afterwards; false when the
    /// engine's exit could not be confirmed.</returns>
    public async Task<bool> StopAsync(CancellationToken cancellationToken = default)
    {
        // Acquire with CancellationToken.None so a pre-cancelled token cannot
        // prevent a running process from being killed and disposed.
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>Kills a running process and releases its resources.</summary>
    public void Dispose()
    {
        _lifecycleLock.Wait();
        try
        {
            IEngineProcess? process;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _stopping = true;
                process = _process;
            }

            if (process is not null)
            {
                TryKill(process);
                var exited = process.HasExited
                             || process.WaitForExitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).GetAwaiter().GetResult();
                exited = exited || process.HasExited;

                if (exited)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_process, process))
                        {
                            _process = null;
                        }
                    }
                    process.Dispose();
                    DeleteConfigTemp();
                }
                else
                {
                    // Exit unconfirmed: keep the handle AND the credential-bearing
                    // config — deleting either would strand a possibly live engine.
                    AppLogger.Error($"[XrayService] Dispose: engine exit unconfirmed after kill (pid={GetIdSafely(process)}); handle and temp config kept");
                }
            }
            else
            {
                // Remove the credential-bearing config even when no process ran —
                // it may have been left behind by a failed start.
                DeleteConfigTemp();
            }

            lock (_gate)
            {
                IsRunning = false;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Appends a line to the recent-log ring buffer and raises
    /// <see cref="LogReceived"/>. Internal so tests can drive the buffer directly
    /// without spawning a process; the buffer itself stays out of the public API.
    /// </summary>
    internal void AppendLogLine(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        lock (_gate)
        {
            _recentLogs.Enqueue(line);
            while (_recentLogs.Count > LogRingCapacity)
            {
                _recentLogs.Dequeue();
            }
        }

        LogReceived?.Invoke(this, line);
    }

    private async Task<bool> StartCoreAsync(
        ProxyNode node,
        IReadOnlyList<ProcessRule> processRules,
        ProxyMode mode,
        int preferredPort,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            // An owned process — healthy or with an unconfirmed exit — blocks
            // every new start. Writing a new config or overwriting _process
            // would strand that engine.
            if (_disposed || _process is not null || IsRunning)
            {
                return false;
            }
        }

        AppPaths.EnsureDirectories();
        // The engine appends to its logs forever — trim oversized files before
        // this run appends more (also keeps the activity sample source sane).
        RotateEngineLogs();

        var localPort = PortFinder.FindFreePortPair(preferredPort, 28);
        if (localPort == 0)
        {
            FailStart("No free port pair", 0);
            return false;
        }

        JsonObject config;
        try
        {
            config = XrayConfigBuilder.Build(node, processRules, localPort, mode);
        }
        catch (Exception ex) when (ex is ArgumentException)
        {
            FailStart($"Config build failed: {ex.Message}", 0);
            return false;
        }

        try
        {
            WriteConfigAtomically(config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            FailStart($"Failed to write config: {ex.Message}", 0);
            return false;
        }

        if (!File.Exists(_xrayExePath))
        {
            FailStart("xray.exe not found", 0);
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _xrayExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_xrayExePath) ?? string.Empty,
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("-config");
        startInfo.ArgumentList.Add(_configTempPath);
        startInfo.Environment["XRAY_LOCATION_ASSET"] = _rulesDir;

        var process = _processFactory.Create();
        long generation;
        EngineStateSnapshot starting;
        lock (_gate)
        {
            generation = ++_generation;
            _process = process;
            _stopping = false;
            // Crash summaries must reflect THIS run only.
            _recentLogs.Clear();
            LocalPort = 0;
            starting = CommitLocked(XrayServiceState.Starting, null, 0);
        }
        // Subscribe with the captured generation: output and exit events from an
        // older process can never mutate a newer run's state or logs.
        process.Exited += (_, _) => OnProcessExited(process, generation);
        process.OutputLine += (_, line) => OnProcessOutput(generation, line);
        Publish(starting);

        try
        {
            if (!process.Start(startInfo))
            {
                AbandonFailedProcess(process, generation, "Failed to start xray process", 0);
                return false;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            AbandonFailedProcess(process, generation, $"Failed to start xray process: {ex.Message}", 0);
            return false;
        }

        process.BeginOutputRead();

        var ready = ReadinessProbeForTests is not null
            ? await ReadinessProbeForTests(localPort, cancellationToken).ConfigureAwait(false)
            : await ProbeReadinessAsync(process, localPort, cancellationToken).ConfigureAwait(false);

        if (ready && process.HasExited)
        {
            ready = false;
        }

        if (!ready)
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            if (cancelled)
            {
                lock (_gate)
                {
                    _stopping = true;
                }
            }

            // Bounded waits: an unkillable engine must not hang StartAsync.
            var confirmed = process.HasExited;
            if (!confirmed)
            {
                TryKill(process);
                confirmed = await process.WaitForExitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                if (!confirmed && !process.HasExited)
                {
                    TryKill(process);
                    confirmed = await process.WaitForExitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
                    confirmed = confirmed || process.HasExited;
                }
            }

            if (confirmed)
            {
                EngineStateSnapshot? committed = null;
                lock (_gate)
                {
                    if (ReferenceEquals(_process, process) && generation == _generation)
                    {
                        _process = null;
                        LocalPort = 0;
                        var summary = cancelled
                            ? null
                            : _snapshot.Error ?? "xray did not become ready within the timeout";
                        committed = CommitLocked(
                            cancelled ? XrayServiceState.Stopped : XrayServiceState.Failed,
                            summary,
                            _snapshot.ExitCode);
                    }
                }

                if (committed is not null)
                {
                    process.Dispose();
                    DeleteConfigTemp();
                    Publish(committed);
                }

                return false;
            }

            EngineStateSnapshot? unconfirmed = null;
            lock (_gate)
            {
                if (ReferenceEquals(_process, process) && generation == _generation)
                {
                    LocalPort = 0;
                    unconfirmed = CommitLocked(
                        XrayServiceState.StopUnconfirmed,
                        "xray did not exit after a failed start",
                        _snapshot.ExitCode);
                }
            }

            if (unconfirmed is not null)
            {
                Publish(unconfirmed);
                AppLogger.Warn($"[XrayService] Failed-start cleanup unconfirmed; engine kept for retry (pid={GetIdSafely(process)})");
            }

            return false;
        }

        // Final commit under the gate: only THIS run's process — still owned and
        // alive at commit time — may publish Running. Otherwise the process
        // exited right after readiness, and OnProcessExited owns the outcome.
        EngineStateSnapshot? running = null;
        lock (_gate)
        {
            if (ReferenceEquals(_process, process) && generation == _generation && !process.HasExited)
            {
                LocalPort = localPort;
                running = CommitLocked(XrayServiceState.Running, null, 0);
            }
        }

        if (running is null)
        {
            return false;
        }

        Publish(running);
        return true;
    }

    private async Task<bool> StopCoreAsync()
    {
        IEngineProcess? process = null;
        long generation = 0;
        EngineStateSnapshot? idleCommit = null;

        lock (_gate)
        {
            if (_process is null)
            {
                if (_snapshot.State != XrayServiceState.Stopped)
                {
                    LocalPort = 0;
                    idleCommit = CommitLocked(XrayServiceState.Stopped, null, _snapshot.ExitCode);
                }
            }
            else
            {
                _stopping = true;
                process = _process;
                generation = _generation;
            }
        }

        if (process is null)
        {
            if (idleCommit is not null)
            {
                Publish(idleCommit);
            }
            return true;
        }

        TryKill(process);

        var exited = await process.WaitForExitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        if (!exited && !process.HasExited)
        {
            TryKill(process);
            exited = await process.WaitForExitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
        }
        exited = exited || process.HasExited;

        if (exited)
        {
            EngineStateSnapshot? completed = null;
            lock (_gate)
            {
                if (ReferenceEquals(_process, process) && generation == _generation)
                {
                    _process = null;
                    LocalPort = 0;
                    completed = CommitLocked(XrayServiceState.Stopped, null, _snapshot.ExitCode);
                }
            }

            if (completed is not null)
            {
                process.Dispose();
                DeleteConfigTemp();
                Publish(completed);
                return true;
            }

            // The exit handler already cleaned this generation up.
            var owned = State.HasOwnedProcess;
            return !owned;
        }

        EngineStateSnapshot? retained = null;
        lock (_gate)
        {
            if (ReferenceEquals(_process, process) && generation == _generation)
            {
                LocalPort = 0;
                retained = CommitLocked(
                    XrayServiceState.StopUnconfirmed,
                    "xray did not exit after a stop request",
                    _snapshot.ExitCode);
            }
        }

        if (retained is not null)
        {
            Publish(retained);
            AppLogger.Warn($"[XrayService] Stop unconfirmed; engine kept for retry (pid={GetIdSafely(process)})");
            return false;
        }

        return !State.HasOwnedProcess;
    }

    /// <summary>Best-effort PID read for diagnostics; -1 when unavailable.</summary>
    private static int GetIdSafely(IEngineProcess process)
    {
        try
        {
            return process.Id;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Polls the process for up to <see cref="ReadinessTimeoutMs"/>: the probe
    /// succeeds as soon as a TCP connect to the SOCKS inbound succeeds, and fails
    /// immediately when the process exits.
    /// </summary>
    private async Task<bool> ProbeReadinessAsync(IEngineProcess process, int localPort, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(ReadinessTimeoutMs);

        while (!process.HasExited)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (await CanConnectAsync(localPort, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            try
            {
                await Task.Delay(ReadinessPollMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Attempts a bounded loopback TCP connect to the SOCKS inbound port.</summary>
    private static async Task<bool> CanConnectAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeConnectTimeoutMs);
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private void OnProcessOutput(long generation, string line)
    {
        lock (_gate)
        {
            // Output from an older generation must not pollute the new crash tail.
            if (generation != _generation)
            {
                return;
            }
        }

        AppendLogLine(line);
    }

    /// <summary>Handles process exit: extracts the exit code and, unless the stop
    /// was user-requested, records the bounded crash tail as the summary.</summary>
    private void OnProcessExited(IEngineProcess process, long generation)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process) || generation != _generation)
            {
                // An older process exited after a newer one was started; ignore it.
                return;
            }
        }

        // Drain the async output readers so the crash tail is complete.
        process.WaitForOutputDrain(150);

        var exitCode = ReadExitCode(process);
        EngineStateSnapshot? committed;
        string? summary;
        bool wasStopping;
        lock (_gate)
        {
            // Re-check identity AFTER the wait: a newer run may have started.
            if (!ReferenceEquals(_process, process) || generation != _generation)
            {
                return;
            }

            wasStopping = _stopping;
            _process = null;
            LocalPort = 0;
            summary = wasStopping ? null : BuildCrashSummary(exitCode);
            committed = CommitLocked(
                wasStopping ? XrayServiceState.Stopped : XrayServiceState.Failed,
                summary,
                exitCode);
        }

        process.Dispose();
        DeleteConfigTemp();
        Publish(committed);

        if (!wasStopping)
        {
            AppLogger.Error($"xray crashed (code {exitCode}): {summary}");
        }
    }

    private string BuildCrashSummary(int exitCode)
    {
        var lines = SnapshotLogs();
        var start = Math.Max(0, lines.Length - CrashSummaryLines);
        var text = string.Join(Environment.NewLine, lines.Skip(start));
        if (text.Length > CrashSummaryChars)
        {
            text = text[^CrashSummaryChars..];
        }

        return string.IsNullOrWhiteSpace(text)
            ? $"xray exited unexpectedly (code {exitCode})"
            : text;
    }

    private static int ReadExitCode(IEngineProcess process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Atomically writes the built config to <see cref="_configTempPath"/>: the
    /// JSON goes to "&lt;path&gt;.tmp" first, then is moved over the target. The
    /// parent directory is intentionally not created — a missing directory is a
    /// real failure surfaced to the caller (and a deterministic test seam).
    /// </summary>
    private void WriteConfigAtomically(JsonObject config)
    {
        var fullPath = Path.GetFullPath(_configTempPath);
        if (Path.GetDirectoryName(fullPath) is null)
        {
            throw new ArgumentException($"Config path has no directory: {_configTempPath}", nameof(_configTempPath));
        }

        var tmpPath = fullPath + ".tmp";
        // ToJsonString() writes the DOM directly — reflection-free and AOT-safe.
        var json = config.ToJsonString();

        try
        {
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, fullPath, overwrite: true);
        }
        finally
        {
            // A failed write or move must not leave the credential-bearing
            // staging file in the temp directory.
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                AppLogger.Warn($"[XrayService] Could not remove config staging file: {cleanupEx.Message}");
            }
        }
    }

    /// <summary>Kills the process tree, tolerating an already-exited process.</summary>
    private static void TryKill(IEngineProcess process) => process.KillTree();

    /// <summary>Commits a snapshot; the caller must hold <see cref="_gate"/>.</summary>
    private EngineStateSnapshot CommitLocked(XrayServiceState state, string? error, int exitCode)
    {
        _snapshot = new EngineStateSnapshot(
            _generation,
            ++_revision,
            state,
            _process is not null,
            state == XrayServiceState.Running,
            LocalPort,
            exitCode,
            error);

        IsRunning = _snapshot.IsRunning;
        ExitCode = exitCode;
        LastCrashSummary = error;
        return _snapshot;
    }

    /// <summary>
    /// Publishes a committed snapshot outside <see cref="_gate"/>. Revision order
    /// is enforced: a late publisher whose snapshot is older than the last
    /// delivered one is dropped, so consumers never see Running after Failed.
    /// </summary>
    private void Publish(EngineStateSnapshot snapshot)
    {
        lock (_notifyGate)
        {
            if (snapshot.Revision <= _lastNotifiedRevision)
            {
                return;
            }

            _lastNotifiedRevision = snapshot.Revision;
            StateChanged?.Invoke(this, snapshot.State);
            SnapshotChanged?.Invoke(this, snapshot);
        }
    }

    /// <summary>Reports an early start failure and releases the credential config.</summary>
    private void FailStart(string summary, int exitCode)
    {
        EngineStateSnapshot committed;
        lock (_gate)
        {
            LocalPort = 0;
            committed = CommitLocked(XrayServiceState.Failed, summary, exitCode);
        }

        DeleteConfigTemp();
        Publish(committed);
    }

    /// <summary>Reaps a process that never started (Start returned false/threw).</summary>
    private void AbandonFailedProcess(IEngineProcess process, long generation, string summary, int exitCode)
    {
        EngineStateSnapshot? committed = null;
        lock (_gate)
        {
            if (ReferenceEquals(_process, process) && generation == _generation)
            {
                _process = null;
                LocalPort = 0;
                committed = CommitLocked(XrayServiceState.Failed, summary, exitCode);
            }
        }

        process.Dispose();
        if (committed is not null)
        {
            DeleteConfigTemp();
            Publish(committed);
        }
    }

    private string[] SnapshotLogs()
    {
        lock (_gate)
        {
            return _recentLogs.ToArray();
        }
    }
}
