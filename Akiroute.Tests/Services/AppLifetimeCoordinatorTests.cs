using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Shutdown ordering and bounded behavior: steps run in order, a failure is
/// reported but cleanup continues, and a hung step trips the deadline instead
/// of blocking exit forever.
/// </summary>
public class AppLifetimeCoordinatorTests
{
    [Fact]
    public async Task Steps_RunInOrder_AndComplete()
    {
        var order = new List<string>();
        var coordinator = new AppLifetimeCoordinator(new Func<CancellationToken, Task<ShutdownStepResult>>[]
        {
            _ => { order.Add("timers"); return Task.FromResult(new ShutdownStepResult()); },
            _ => { order.Add("drain"); return Task.FromResult(new ShutdownStepResult()); },
            _ => { order.Add("flush"); return Task.FromResult(new ShutdownStepResult(PersistenceFlushed: true)); },
            _ => { order.Add("engine"); return Task.FromResult(new ShutdownStepResult(EngineExitConfirmed: true)); },
        });

        var result = await coordinator.ShutdownAsync();

        Assert.True(result.Completed);
        Assert.True(result.EngineExitConfirmed);
        Assert.True(result.PersistenceFlushed);
        Assert.Equal(new[] { "timers", "drain", "flush", "engine" }, order);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task StepFailure_IsRecorded_AndCleanupContinues()
    {
        var closed = false;
        var coordinator = new AppLifetimeCoordinator(new Func<CancellationToken, Task<ShutdownStepResult>>[]
        {
            _ => throw new InvalidOperationException("tray failed"),
            _ => { closed = true; return Task.FromResult(new ShutdownStepResult(EngineExitConfirmed: true, PersistenceFlushed: true)); },
        });

        var result = await coordinator.ShutdownAsync();

        Assert.False(result.Completed);
        Assert.True(closed);
        Assert.Contains(result.Errors, e => e.Contains("tray failed"));
    }

    [Fact]
    public async Task HungStep_TripsDeadline_AndStops()
    {
        var later = false;
        var coordinator = new AppLifetimeCoordinator(
            new Func<CancellationToken, Task<ShutdownStepResult>>[]
            {
                async ct =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new ShutdownStepResult();
                },
                _ => { later = true; return Task.FromResult(new ShutdownStepResult()); },
            },
            TimeSpan.FromMilliseconds(100));

        var result = await coordinator.ShutdownAsync();

        Assert.False(result.Completed);
        Assert.True(result.DeadlineExceeded);
        Assert.False(later);
    }

    [Fact]
    public async Task UnconfirmedEngine_IsNotSuccess()
    {
        var coordinator = new AppLifetimeCoordinator(new Func<CancellationToken, Task<ShutdownStepResult>>[]
        {
            _ => Task.FromResult(new ShutdownStepResult(RetainedProcessId: 1234, Error: "unconfirmed")),
            _ => Task.FromResult(new ShutdownStepResult(PersistenceFlushed: true)),
        });

        var result = await coordinator.ShutdownAsync();

        Assert.False(result.Completed);
        Assert.Contains(result.Errors, e => e.Contains("1234"));
    }

    [Fact]
    public async Task RepeatedShutdown_IsIdempotent()
    {
        var coordinator = new AppLifetimeCoordinator(Array.Empty<Func<CancellationToken, Task<ShutdownStepResult>>>());
        await coordinator.ShutdownAsync();

        var second = await coordinator.ShutdownAsync();

        Assert.False(second.Completed);
        Assert.Contains(second.Errors, e => e.Contains("already started"));
    }
}
