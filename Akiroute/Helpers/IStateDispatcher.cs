using Microsoft.UI.Dispatching;

namespace Akiroute.Helpers;

/// <summary>
/// Executes application-state mutations on the UI thread. Production rejects
/// work once the dispatcher is shutting down instead of touching bound state
/// from a worker thread; only the explicit test adapter runs inline.
/// </summary>
public interface IStateDispatcher
{
    Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken);
}

/// <summary>Production dispatcher over the WinUI <see cref="DispatcherQueue"/>.</summary>
internal sealed class UiStateDispatcher : IStateDispatcher
{
    private readonly DispatcherQueue? _queue;
    private readonly Func<Action, bool>? _tryEnqueue;
    private readonly Func<bool>? _hasThreadAccess;

    public UiStateDispatcher(DispatcherQueue queue)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    }

    /// <summary>Delegate-based seam for testing rejection without a WinUI runtime.</summary>
    internal UiStateDispatcher(Func<Action, bool> tryEnqueue, Func<bool> hasThreadAccess)
    {
        _tryEnqueue = tryEnqueue ?? throw new ArgumentNullException(nameof(tryEnqueue));
        _hasThreadAccess = hasThreadAccess ?? throw new ArgumentNullException(nameof(hasThreadAccess));
    }

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var hasThreadAccess = _hasThreadAccess?.Invoke() ?? _queue!.HasThreadAccess;
        if (hasThreadAccess)
        {
            return Task.FromResult(action());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueued = _tryEnqueue is not null
            ? _tryEnqueue(() =>
            {
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            })
            : _queue!.TryEnqueue(() =>
            {
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        if (!enqueued)
        {
            // The queue is shutting down. Never run UI work inline on a worker
            // thread: dropping the operation is safer than cross-thread mutation.
            tcs.TrySetCanceled(cancellationToken);
        }

        return tcs.Task;
    }
}

/// <summary>Test adapter that runs actions inline (no WinUI runtime required).</summary>
internal sealed class InlineStateDispatcher : IStateDispatcher
{
    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            return Task.FromResult(action());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }
}
