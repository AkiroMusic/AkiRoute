using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Generation gating: a fetch that completes after invalidation, a newer
/// refresh, cancellation, or restore must never commit its result.
/// </summary>
public class SubscriptionConcurrencyTests
{
    [Fact]
    public async Task InvalidateDuringFetch_SkipsApply()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;

        var refresh = coordinator.RefreshAsync(
            "feed-1",
            _ => gate.Task,
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(1, 0, 0, "ok"); },
            CancellationToken.None);

        coordinator.Invalidate("feed-1");
        gate.SetResult("body");
        var result = await refresh;

        Assert.Equal(SubscriptionRefreshStatus.Stale, result.Status);
        Assert.Equal(0, applied);
        Assert.Equal(0, result.Added);
    }

    [Fact]
    public async Task TwoRefreshes_LatestGenerationWins()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var slowGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;

        var slow = coordinator.RefreshAsync(
            "feed-1",
            _ => slowGate.Task,
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(1, 0, 0, "slow"); },
            CancellationToken.None);

        var fast = await coordinator.RefreshAsync(
            "feed-1",
            _ => Task.FromResult("fast-body"),
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(2, 0, 0, "fast"); },
            CancellationToken.None);

        slowGate.SetResult("slow-body");
        var stale = await slow;

        Assert.Equal(SubscriptionRefreshStatus.Applied, fast.Status);
        Assert.Equal(2, fast.Added);
        Assert.Equal(SubscriptionRefreshStatus.Stale, stale.Status);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task CancellationBeforeCommit_DoesNotApply()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        using var cts = new CancellationTokenSource();

        var refresh = coordinator.RefreshAsync(
            "feed-1",
            _ => gate.Task,
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(1, 0, 0, "ok"); },
            cts.Token);

        cts.Cancel();
        gate.SetCanceled();
        var result = await refresh;

        Assert.Equal(SubscriptionRefreshStatus.Cancelled, result.Status);
        Assert.Equal(0, applied);
    }

    [Fact]
    public async Task InvalidateAll_MakesInFlightStale()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;

        var refresh = coordinator.RefreshAsync(
            "feed-1",
            _ => gate.Task,
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(1, 0, 0, "ok"); },
            CancellationToken.None);

        coordinator.InvalidateAll();
        gate.SetResult("body");

        Assert.Equal(SubscriptionRefreshStatus.Stale, (await refresh).Status);
        Assert.Equal(0, applied);
    }

    [Fact]
    public async Task Guard_DetectsInvalidationDuringApply()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var sawStale = false;
        var result = await coordinator.RefreshAsync(
            "feed-1",
            _ => Task.FromResult("body"),
            async (_, guard) =>
            {
                coordinator.Invalidate("feed-1");
                sawStale = !guard();
                return new SubscriptionApplyOutcome(1, 0, 0, "ok", Stale: sawStale);
            },
            CancellationToken.None);

        Assert.True(sawStale);
        Assert.Equal(SubscriptionRefreshStatus.Stale, result.Status);
    }

    [Fact]
    public async Task FailedFetch_DoesNotApply()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var applied = 0;

        var result = await coordinator.RefreshAsync(
            "feed-1",
            _ => throw new HttpRequestException("boom"),
            async (_, _) => { applied++; return new SubscriptionApplyOutcome(1, 0, 0, "ok"); },
            CancellationToken.None);

        Assert.Equal(SubscriptionRefreshStatus.Failed, result.Status);
        Assert.Equal(0, applied);
    }

    [Fact]
    public async Task DrainAsync_WaitsForTrackedRefresh()
    {
        var coordinator = new SubscriptionRefreshCoordinator();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = coordinator.RefreshAsync(
            "feed-1",
            _ => gate.Task,
            (_, _) => Task.FromResult(new SubscriptionApplyOutcome(0, 0, 0, "ok")),
            CancellationToken.None);
        coordinator.Track(refresh);

        var drain = coordinator.DrainAsync(CancellationToken.None);
        Assert.False(drain.IsCompleted);

        gate.SetResult("body");
        await refresh;
        await drain;
    }
}
