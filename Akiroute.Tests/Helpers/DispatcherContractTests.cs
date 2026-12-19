using Akiroute.Helpers;

namespace Akiroute.Tests.Helpers;

/// <summary>
/// Dispatcher contract: a rejected enqueue must never run UI work inline on the
/// calling (worker) thread; the operation is cancelled instead.
/// </summary>
public class DispatcherContractTests
{
    [Fact]
    public async Task InlineDispatcher_RunsAction()
    {
        var dispatcher = new InlineStateDispatcher();
        var result = await dispatcher.InvokeAsync(() => 42, CancellationToken.None);
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RejectedEnqueue_DoesNotRunAction()
    {
        var ran = false;
        var dispatcher = new UiStateDispatcher(_ =>
        {
            ran = false;
            return false;
        }, () => false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => dispatcher.InvokeAsync(() => ran = true, CancellationToken.None));
        Assert.False(ran);
    }

    [Fact]
    public void CancelledToken_NeverRunsAction()
    {
        var dispatcher = new InlineStateDispatcher();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            dispatcher.InvokeAsync(() => 1, cts.Token).GetAwaiter().GetResult());
    }
}
