using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace Akiroute.Helpers;

/// <summary>
/// DispatcherQueue bridge: marshals background-thread work onto the UI thread.
/// All services that mutate bound UI state MUST go through <see cref="RunOnUiThread"/>.
/// </summary>
public static class DispatcherHelper
{
    private static DispatcherQueue? _queue;

    /// <summary>Thread-safe single reference to the app's UI dispatcher queue.</summary>
    public static DispatcherQueue? Queue => _queue;

    /// <summary>
    /// Binds the app's main DispatcherQueue. Call once from App/Window construction.
    /// </summary>
    public static void Initialize(DispatcherQueue queue) => _queue = queue;

    /// <summary>
    /// Executes <paramref name="action"/> on the UI thread.
    /// If no queue is bound (e.g. unit-test host) or the current thread already owns
    /// the queue, the action runs inline — services stay callable without a UI.
    /// </summary>
    public static void RunOnUiThread(Action action)
    {
        if (!TryRunOnUiThread(action))
        {
            // The queue is shutting down. Never execute UI work inline on a
            // worker thread — dropping the update is safer than cross-thread
            // mutation of bound XAML state.
            AppLogger.Warn("[DispatcherHelper] TryEnqueue failed (queue shutting down); UI update dropped.");
        }
    }

    /// <summary>
    /// Attempts to run <paramref name="action"/> on the UI thread. Returns false
    /// when the dispatcher is shutting down; the action is then not executed.
    /// </summary>
    public static bool TryRunOnUiThread(Action action)
    {
        var queue = _queue;
        if (queue is null || queue.HasThreadAccess)
        {
            action();
            return true;
        }

        return queue.TryEnqueue(() => action());
    }
}
