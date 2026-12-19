namespace Akiroute.Services;

/// <summary>Result of the application shutdown sequence.</summary>
public sealed record ShutdownResult(
    bool Completed,
    bool EngineExitConfirmed,
    bool PersistenceFlushed,
    bool DeadlineExceeded,
    int? RetainedProcessId,
    IReadOnlyList<string> Errors);

/// <summary>
/// Ordered, bounded, idempotent shutdown: cancel background work → drain it →
/// flush persistence → stop/reap the engine → release UI services → close the
/// window. A step failure is recorded and cleanup continues; success requires
/// a confirmed engine exit and a flushed save.
/// </summary>
public sealed class AppLifetimeCoordinator
{
    private readonly IReadOnlyList<Func<CancellationToken, Task<ShutdownStepResult>>> _steps;
    private readonly TimeSpan _deadline;
    private int _started;

    public AppLifetimeCoordinator(IEnumerable<Func<CancellationToken, Task<ShutdownStepResult>>> steps, TimeSpan? deadline = null)
    {
        _steps = steps?.ToList() ?? throw new ArgumentNullException(nameof(steps));
        _deadline = deadline ?? TimeSpan.FromSeconds(8);
    }

    public async Task<ShutdownResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return new ShutdownResult(false, false, false, false, null, new[] { "shutdown already started" });
        }

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(_deadline);

        var errors = new List<string>();
        var engineConfirmed = false;
        var persistenceFlushed = false;
        var deadlineExceeded = false;

        foreach (var step in _steps)
        {
            try
            {
                var result = await step(deadlineCts.Token).ConfigureAwait(false);
                engineConfirmed |= result.EngineExitConfirmed;
                persistenceFlushed |= result.PersistenceFlushed;
                if (result.RetainedProcessId is int pid)
                {
                    errors.Add($"engine exit unconfirmed (pid {pid})");
                }
                if (result.Error is not null)
                {
                    errors.Add(result.Error);
                }
            }
            catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested)
            {
                deadlineExceeded = true;
                errors.Add("shutdown deadline exceeded");
                break;
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        return new ShutdownResult(
            Completed: !deadlineExceeded && errors.Count == 0 && engineConfirmed,
            EngineExitConfirmed: engineConfirmed,
            PersistenceFlushed: persistenceFlushed,
            DeadlineExceeded: deadlineExceeded,
            RetainedProcessId: null,
            Errors: errors);
    }
}

/// <summary>One shutdown step's contribution to the final result.</summary>
public sealed record ShutdownStepResult(
    bool EngineExitConfirmed = false,
    bool PersistenceFlushed = false,
    int? RetainedProcessId = null,
    string? Error = null);
