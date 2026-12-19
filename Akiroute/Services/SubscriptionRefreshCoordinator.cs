namespace Akiroute.Services;

/// <summary>Outcome of one refresh attempt.</summary>
public enum SubscriptionRefreshStatus
{
    Applied,
    Unchanged,
    Cancelled,
    Stale,
    Invalid,
    Failed,
}

/// <summary>A feed mutation prepared by the coordinator's apply callback.</summary>
public sealed record SubscriptionApplyOutcome(int Added, int Removed, int Renamed, string Summary, bool HasNodes = true, bool Stale = false);

/// <summary>Result of a coordinated refresh; stale/cancelled results mutate nothing.</summary>
public sealed record SubscriptionRefreshResult(
    SubscriptionRefreshStatus Status,
    int Added,
    int Removed,
    int Renamed,
    long Generation,
    string? Error,
    string Summary);

/// <summary>
/// Serializes refresh commits per feed and invalidates in-flight work when a
/// feed is removed or the whole state is restored. Generation checks happen
/// AFTER the fetch (and before parsing/applying), so a slow response can never
/// resurrect a removed feed.
/// </summary>
public sealed class SubscriptionRefreshCoordinator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);
    private readonly List<Task> _inFlight = new();
    private long _epoch;

    /// <summary>Bumped on full-state restore; older refreshes become stale.</summary>
    public long Epoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    /// <summary>Invalidates any in-flight refresh for one feed.</summary>
    public void Invalidate(string subscriptionId)
    {
        if (string.IsNullOrEmpty(subscriptionId))
        {
            return;
        }

        lock (_gate)
        {
            _generations[subscriptionId] = NextGenerationLocked(subscriptionId);
        }
    }

    /// <summary>Invalidates every feed's in-flight refresh (restore boundary).</summary>
    public void InvalidateAll()
    {
        lock (_gate)
        {
            _epoch++;
            foreach (var id in _generations.Keys.ToList())
            {
                _generations[id] = NextGenerationLocked(id);
            }
        }
    }

    public async Task<SubscriptionRefreshResult> RefreshAsync(
        string subscriptionId,
        Func<CancellationToken, Task<string>> fetch,
        Func<string, Func<bool>, Task<SubscriptionApplyOutcome>> apply,
        CancellationToken cancellationToken)
    {
        long generation;
        long epoch;
        lock (_gate)
        {
            generation = NextGenerationLocked(subscriptionId);
            epoch = _epoch;
        }

        try
        {
            var content = await fetch(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Fast path: reject before parsing when already superseded.
            if (!IsCurrent(subscriptionId, generation, epoch))
            {
                return new SubscriptionRefreshResult(
                    SubscriptionRefreshStatus.Stale, 0, 0, 0, generation, null, string.Empty);
            }

            // The apply callback re-checks this guard under the SAME lock that
            // mutates nodes, closing the check-to-commit window. The callback
            // may marshal the commit onto the UI thread (state boundary), so it
            // completes asynchronously.
            var outcome = await apply(content, () => IsCurrent(subscriptionId, generation, epoch)).ConfigureAwait(false);
            if (outcome.Stale)
            {
                return new SubscriptionRefreshResult(
                    SubscriptionRefreshStatus.Stale, 0, 0, 0, generation, null, string.Empty);
            }

            return new SubscriptionRefreshResult(
                outcome.HasNodes
                    ? (outcome.Added + outcome.Removed + outcome.Renamed > 0
                        ? SubscriptionRefreshStatus.Applied
                        : SubscriptionRefreshStatus.Unchanged)
                    : SubscriptionRefreshStatus.Invalid,
                outcome.Added,
                outcome.Removed,
                outcome.Renamed,
                generation,
                null,
                outcome.Summary);
        }
        catch (OperationCanceledException)
        {
            return new SubscriptionRefreshResult(
                SubscriptionRefreshStatus.Cancelled, 0, 0, 0, generation, null, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException)
        {
            return new SubscriptionRefreshResult(
                SubscriptionRefreshStatus.Failed, 0, 0, 0, generation, ex.Message, string.Empty);
        }
    }

    private bool IsCurrent(string subscriptionId, long generation, long epoch)
    {
        lock (_gate)
        {
            return epoch == _epoch
                   && _generations.TryGetValue(subscriptionId, out var current)
                   && current == generation;
        }
    }

    /// <summary>Waits for every in-flight refresh to finish or the token to cancel.</summary>
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_gate)
        {
            pending = _inFlight.ToArray();
        }

        if (pending.Length == 0)
        {
            return;
        }

        var all = Task.WhenAll(pending);
        var finished = await Task.WhenAny(all, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)).ConfigureAwait(false);
        if (finished != all)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Tracks a refresh task so <see cref="DrainAsync"/> can await it.</summary>
    public void Track(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_gate)
        {
            _inFlight.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    _inFlight.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private long NextGenerationLocked(string id)
    {
        var next = _generations.TryGetValue(id, out var current) ? current + 1 : 1;
        _generations[id] = next;
        return next;
    }
}
