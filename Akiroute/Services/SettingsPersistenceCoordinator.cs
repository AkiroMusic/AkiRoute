using Akiroute.Helpers;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Serializes settings persistence for autosave/export/restore. Each save
/// captures a deep snapshot at call time and writes it under the queue lock;
/// saves requested while a restore holds the queue are discarded rather than
/// writing stale state over the restored document.
///
/// Capture boundary (F01): every snapshot — and therefore every JSON
/// serialization of the LIVE settings — runs on the injected
/// <see cref="IStateDispatcher"/> (the UI thread in production), the same
/// thread every <c>Settings.Nodes</c>/<c>ProcessRules</c> mutation is marshaled
/// to. Callers that serialize settings must never do so on their own thread;
/// they take a deep copy via <see cref="CaptureSnapshot"/> and serialize the
/// copy instead.
/// </summary>
public sealed class SettingsPersistenceCoordinator : IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _captureGate = new();
    private readonly Func<AppSettings> _snapshotProvider;
    private readonly string _configPath;
    private readonly Action<Exception>? _onError;
    private readonly IStateDispatcher? _stateDispatcher;
    private long _sequence;
    private long _written;
    private long _pausedAtSequence;
    private volatile bool _paused;
    private bool _disposed;

    public SettingsPersistenceCoordinator(
        string configPath,
        Func<AppSettings> snapshotProvider,
        Action<Exception>? onError = null,
        IStateDispatcher? stateDispatcher = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(configPath);
        _configPath = configPath;
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _onError = onError;
        _stateDispatcher = stateDispatcher;
    }

    /// <summary>Captures and writes a snapshot synchronously.</summary>
    public void SaveNow()
    {
        var (snapshot, sequence) = Capture();
        Write(snapshot, sequence, CancellationToken.None);
    }

    /// <summary>
    /// Captures the snapshot synchronously (so later mutations cannot leak into
    /// this save), then writes on the thread pool.
    /// </summary>
    public Task SaveAsync(CancellationToken cancellationToken = default)
    {
        var (snapshot, sequence) = Capture();
        return Task.Run(() => Write(snapshot, sequence, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Returns a deep copy of the live settings taken on the capture boundary.
    /// Off-boundary callers (config backup export) serialize THIS copy, never
    /// the live instance.
    /// </summary>
    public AppSettings CaptureSnapshot() => Capture().Snapshot;

    /// <summary>Waits for queued writes to finish.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        _writeGate.Wait(cancellationToken);
        try
        {
        }
        finally
        {
            _writeGate.Release();
        }
    }, cancellationToken);

    /// <summary>
    /// Pauses autosave (holding the write queue) until the returned lease is
    /// disposed. Restore uses this window to replace the document atomically.
    /// </summary>
    public async Task<IAsyncDisposable> PauseAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_captureGate)
        {
            // Any snapshot captured before the pause belongs to the pre-restore
            // state; mark it superseded so a queued write cannot land afterwards.
            _pausedAtSequence = _sequence;
        }
        _paused = true;
        return new PauseLease(this);
    }

    private (AppSettings Snapshot, long Sequence) Capture() =>
        _stateDispatcher is null
            ? CaptureCore()
            // The state read and the sequence assignment must stay in the same
            // order: dispatching the whole capture keeps read-state order ==
            // sequence order even when captures start concurrently.
            : _stateDispatcher.InvokeAsync(CaptureCore, CancellationToken.None).GetAwaiter().GetResult();

    private (AppSettings Snapshot, long Sequence) CaptureCore()
    {
        lock (_captureGate)
        {
            // Always deep-copy here: callers hand us the live settings instance,
            // and a shared list must never be serialized while another thread mutates it.
            return (SettingsSnapshot.Capture(_snapshotProvider()), ++_sequence);
        }
    }

    private void Write(AppSettings snapshot, long sequence, CancellationToken cancellationToken)
    {
        // A restore is holding the queue: discard instead of blocking the
        // caller (autosave frequently runs on the UI thread).
        if (_paused)
        {
            return;
        }

        _writeGate.Wait(cancellationToken);
        try
        {
            if (_paused || sequence <= _written)
            {
                return;
            }

            SettingsService.Save(snapshot, _configPath);
            _written = sequence;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _onError?.Invoke(ex);
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _writeGate.Dispose();
    }

    private sealed class PauseLease : IAsyncDisposable
    {
        private readonly SettingsPersistenceCoordinator _owner;
        private int _released;

        public PauseLease(SettingsPersistenceCoordinator owner) => _owner = owner;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                lock (_owner._captureGate)
                {
                    _owner._written = Math.Max(_owner._written, _owner._pausedAtSequence);
                }
                _owner._paused = false;
                _owner._writeGate.Release();
            }
            return ValueTask.CompletedTask;
        }
    }
}
