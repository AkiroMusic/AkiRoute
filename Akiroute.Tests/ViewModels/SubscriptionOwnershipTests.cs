using Akiroute.Helpers;
using Akiroute.Models;
using Akiroute.Services;
using Akiroute.ViewModels;

namespace Akiroute.Tests.ViewModels;

/// <summary>
/// Source-scoped subscription ownership through the view model: identical
/// configurations in different feeds stay independently owned, duplicate fresh
/// entries collapse, and removing a feed detaches its nodes instead of
/// deleting them.
/// </summary>
public class SubscriptionOwnershipTests
{
    private const string S1 = "ss://YWVzLTI1Ni1nY206dGVzdHBhc3MxMjM=@one.example.com:8388#One";
    private const string S2 = "ss://YWVzLTI1Ni1nY206dGVzdHBhc3MxMjM=@two.example.com:8388#Two";

    [Fact]
    public async Task SameConfigurationInTwoFeeds_StaysIndependentlyOwned()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        var body = S1;

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(body);
        await vm.ImportSubscriptionAsync("https://a.example.com/sub");
        await vm.ImportSubscriptionAsync("https://b.example.com/sub");

        Assert.Equal(2, settings.Subscriptions.Count);
        Assert.Equal(2, settings.Nodes.Count);
        Assert.Single(settings.Nodes, n => n.SourceSubscriptionId == settings.Subscriptions[0].Id);
        Assert.Single(settings.Nodes, n => n.SourceSubscriptionId == settings.Subscriptions[1].Id);
    }

    [Fact]
    public async Task UpdatingOneFeed_DoesNotRemoveAnotherFeedsCopy()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://a.example.com/sub");
        await vm.ImportSubscriptionAsync("https://b.example.com/sub");
        var feedA = settings.Subscriptions[0];
        var feedB = settings.Subscriptions[1];

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S2);
        await vm.UpdateSubscriptionAsync(feedA);

        Assert.Equal(2, settings.Nodes.Count);
        Assert.Contains(settings.Nodes, n => n.SourceSubscriptionId == feedB.Id && n.Address == "one.example.com");
        Assert.Contains(settings.Nodes, n => n.SourceSubscriptionId == feedA.Id && n.Address == "two.example.com");
    }

    [Fact]
    public async Task Refresh_DuplicateNewNodes_AreAddedOnce()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        var feed = Assert.Single(settings.Subscriptions);

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult($"{S2}\n{S2}");
        await vm.UpdateSubscriptionAsync(feed);

        Assert.Single(settings.Nodes); // S1 removed, ONE S2 added (duplicate collapsed)
        Assert.Equal("two.example.com", settings.Nodes[0].Address);
    }

    [Fact]
    public async Task ReimportSameUrl_ReplacesStaleNodes()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult($"{S1}\n{S2}");
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        Assert.Equal(2, settings.Nodes.Count);

        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");

        Assert.Single(settings.Subscriptions);
        var node = Assert.Single(settings.Nodes);
        Assert.Equal("one.example.com", node.Address);
    }

    [Fact]
    public async Task RemoveFeed_DetachesNodesToManual()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        var feed = Assert.Single(settings.Subscriptions);

        vm.DetachSubscription(feed.Id);

        var node = Assert.Single(settings.Nodes);
        Assert.Null(node.SourceSubscriptionId);
    }

    [Fact]
    public async Task UrlPathCasing_CreatesDistinctEntries()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);

        await vm.ImportSubscriptionAsync("https://feed.example.com/TokenA");
        await vm.ImportSubscriptionAsync("https://feed.example.com/tokena");

        Assert.Equal(2, settings.Subscriptions.Count);
    }

    [Fact]
    public async Task RestoreDuringImportFetch_DoesNotCommit()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SubscriptionFetchOverrideForTests = (_, _) => gate.Task;

        var import = vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        vm.InvalidateAllSubscriptionUpdates();
        gate.SetResult(S1);
        await import;

        Assert.Empty(settings.Subscriptions);
        Assert.Empty(settings.Nodes);
    }

    [Fact]
    public async Task RemoveDuringFetch_DoesNotResurrectFeedNodes()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        var feed = Assert.Single(settings.Subscriptions);

        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SubscriptionFetchOverrideForTests = (_, _) => gate.Task;
        var update = vm.UpdateSubscriptionAsync(feed);

        // The user removes the feed while the response is still in flight.
        vm.DetachSubscription(feed.Id);
        settings.Subscriptions.Remove(feed);

        gate.SetResult(S2);
        await update;

        var node = Assert.Single(settings.Nodes);
        Assert.Equal("one.example.com", node.Address);
        Assert.Null(node.SourceSubscriptionId);
    }

    [Fact]
    public async Task RestoreWindowLateFetch_DoesNotCommit()
    {
        // Regression for F08: a fetch that STARTS during the restore window
        // holds a brand-new generation, so the epoch/generation guard passes —
        // the commit must instead be rejected because the feed's entry is no
        // longer part of the live (restored) subscription set.
        var settings = new AppSettings();
        var vm = NewViewModel(settings);
        vm.SubscriptionFetchOverrideForTests = (_, _) => Task.FromResult(S1);
        await vm.ImportSubscriptionAsync("https://feed.example.com/sub");
        var feed = Assert.Single(settings.Subscriptions);
        var seedNode = Assert.Single(settings.Nodes);

        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SubscriptionFetchOverrideForTests = (_, _) => gate.Task;
        var update = vm.UpdateSubscriptionAsync(feed);

        // The restore transaction replaces the live document: the entry the
        // fetch was started for is gone (mirrors AppSettings.CopyFrom refill).
        settings.Subscriptions.Clear();

        gate.SetResult(S1);
        var result = await update;

        Assert.Equal(Loc.Get("Info.SubUpdateDiscarded"), result);
        // The late fetch committed NOTHING: the seed node keeps its identity
        // (no replacement, no addition), and the subscription set stays empty.
        Assert.Same(seedNode, Assert.Single(settings.Nodes));
        Assert.Empty(settings.Subscriptions);
    }

    private static NodeListViewModel NewViewModel(AppSettings settings)
    {
        var ping = new PingService(new StubTester());
        return new NodeListViewModel(settings, ping, static action => action());
    }

    private sealed class StubTester : IProxyTester
    {
        public Task<long?> MeasureAsync(ProxyNode node, CancellationToken cancellationToken) =>
            Task.FromResult<long?>(42);
    }
}
