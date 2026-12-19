using Akiroute.Models;
using Akiroute.Services;
using Akiroute.ViewModels;

namespace Akiroute.Tests.ViewModels;

/// <summary>
/// ProcessListViewModel tests. The view model is constructed with the injectable
/// thread-dispatch seam (inline execution) and a monitor backed by a fake enumerator,
/// so no real processes and no WinUI runtime are ever involved.
/// </summary>
public class ProcessListViewModelTests
{
    [Fact]
    public async Task RefreshAsync_PopulatesItemsFromTheMonitor()
    {
        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", HasWindow: true),
            new ProcessMonitorService.ProcessRecord(2, "code.exe", @"C:\Program Files\Microsoft VS Code\Code.exe", HasWindow: true),
        });
        var vm = NewViewModel(service);

        await vm.RefreshAsync();

        Assert.Equal(2, vm.Items.Count);
        Assert.Contains(vm.Items, i => i.ProcessName.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(vm.Items, i => i.ProcessName.Equals("code.exe", StringComparison.OrdinalIgnoreCase));
        Assert.False(vm.IsRefreshing);
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task RefreshAsync_PreservesUserActionAcrossScans()
    {
        const string chromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        var records = new List<ProcessMonitorService.ProcessRecord>
        {
            new(1, "chrome.exe", chromePath, HasWindow: true),
            new(2, "code.exe", @"C:\Program Files\Microsoft VS Code\Code.exe", HasWindow: true),
        };
        var service = new ProcessMonitorService(() => records);
        var vm = NewViewModel(service);

        await vm.RefreshAsync();
        var chrome = vm.Items.First(i => i.Path.Equals(chromePath, StringComparison.OrdinalIgnoreCase));
        vm.SetAction(chrome, ProcessAction.Direct);

        // Act: a second scan re-emits the same processes.
        await vm.RefreshAsync();

        var refreshed = vm.Items.First(i => i.Path.Equals(chromePath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ProcessAction.Direct, refreshed.Action);
    }

    [Fact]
    public async Task RefreshAsync_EmptyResult_DrivesEmptyState()
    {
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()));

        await vm.RefreshAsync();

        Assert.Empty(vm.Items);
        Assert.True(vm.IsEmpty);
        Assert.False(vm.IsRefreshing);
    }

    [Fact]
    public void BuildProcessRules_IncludesExplicitProxyRules_DedupedSortedAndStable()
    {
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()));
        vm.Items.Add(new ProcessInfoItem { ProcessName = "chrome.exe", Action = ProcessAction.Direct });
        vm.Items.Add(new ProcessInfoItem { ProcessName = "blocked.exe", Action = ProcessAction.Block });
        vm.Items.Add(new ProcessInfoItem { ProcessName = "proxy.exe", Action = ProcessAction.Proxy });
        vm.Items.Add(new ProcessInfoItem { ProcessName = "", Action = ProcessAction.Block });
        vm.Items.Add(new ProcessInfoItem { ProcessName = "blocked.exe", Action = ProcessAction.Direct });

        var rules = vm.BuildProcessRules();

        Assert.Equal(3, rules.Count);
        Assert.Equal("blocked.exe", rules[0].ProcessName);
        Assert.Equal(ProcessAction.Direct, rules[0].Action);
        Assert.Equal("chrome.exe", rules[1].ProcessName);
        Assert.Equal(ProcessAction.Direct, rules[1].Action);
        Assert.Equal("proxy.exe", rules[2].ProcessName);
        Assert.Equal(ProcessAction.Proxy, rules[2].Action);
    }

    [Fact]
    public void SetAction_UpdatesItemPersistsRulesAndRaisesRulesChanged()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var item = new ProcessInfoItem { ProcessName = "chrome.exe" };
        vm.Items.Add(item);

        var raised = 0;
        vm.RulesChanged += (_, _) => raised++;

        vm.SetAction(item, ProcessAction.Block);

        Assert.Equal(ProcessAction.Block, item.Action);
        Assert.Equal(1, raised);

        var rule = Assert.Single(settings.ProcessRules);
        Assert.Equal("chrome.exe", rule.ProcessName);
        Assert.Equal(ProcessAction.Block, rule.Action);
    }

    [Fact]
    public void SetAction_PreservesRulesForProcessesNotCurrentlyRunning()
    {
        // A persisted rule for a process that is NOT in the current scan
        // (not running) must survive edits to OTHER processes — the rule
        // table is the source of truth, never rebuilt from the scan.
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "not-running.exe", Action = ProcessAction.Direct });
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var item = new ProcessInfoItem { ProcessName = "chrome.exe" };
        vm.Items.Add(item);

        vm.SetAction(item, ProcessAction.Block);

        Assert.Equal(2, settings.ProcessRules.Count);
        Assert.Contains(settings.ProcessRules, r => r.ProcessName == "not-running.exe" && r.Action == ProcessAction.Direct);
        Assert.Contains(settings.ProcessRules, r => r.ProcessName == "chrome.exe" && r.Action == ProcessAction.Block);
    }

    [Fact]
    public void SetAction_Proxy_PersistsExplicitProxyAndLeavesOtherRules()
    {
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "game.exe", Action = ProcessAction.Block });
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "chrome.exe", Action = ProcessAction.Direct });
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var item = new ProcessInfoItem { ProcessName = "GAME.EXE", Action = ProcessAction.Block };
        vm.Items.Add(item);

        // Explicit Proxy is a real rule: in DirectOnly/ProcessOnly it must not
        // fall through to the mode's direct catch-all.
        vm.SetAction(item, ProcessAction.Proxy);

        Assert.Equal(2, settings.ProcessRules.Count);
        Assert.Contains(settings.ProcessRules,
            r => r.ProcessName == "GAME.EXE" && r.Action == ProcessAction.Proxy);
        Assert.Contains(settings.ProcessRules,
            r => r.ProcessName == "chrome.exe" && r.Action == ProcessAction.Direct);
    }

    [Fact]
    public void ResetAction_RemovesRuleAndReturnsToProxyDefault()
    {
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "chrome.exe", Action = ProcessAction.Block });
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var item = new ProcessInfoItem { ProcessName = "chrome.exe", Action = ProcessAction.Block };
        vm.Items.Add(item);

        vm.ResetAction(item);

        Assert.Empty(settings.ProcessRules);
        Assert.Equal(ProcessAction.Proxy, item.Action);
    }

    [Fact]
    public void ApplyRulesToItems_ReprojectsCachedActionsAfterRestore()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var cached = new ProcessInfoItem { ProcessName = "chrome.exe", Action = ProcessAction.Block };
        vm.Items.Add(cached);

        // Restore replaced the rule table with Direct for this process.
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "chrome.exe", Action = ProcessAction.Direct });
        vm.ApplyRulesToItems();

        Assert.Equal(ProcessAction.Direct, cached.Action);
    }

    [Fact]
    public void ApplyRulesToItems_SyncsRowsSharingAProcessName()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var rowA = new ProcessInfoItem { ProcessName = "chrome.exe", Path = @"C:\chrome.exe", Action = ProcessAction.Proxy };
        var rowB = new ProcessInfoItem { ProcessName = "chrome.exe", Path = @"C:\chrome.exe", Action = ProcessAction.Block };
        vm.Items.Add(rowA);
        vm.Items.Add(rowB);
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "chrome.exe", Action = ProcessAction.Direct });

        vm.ApplyRulesToItems();

        Assert.Equal(ProcessAction.Direct, rowA.Action);
        Assert.Equal(ProcessAction.Direct, rowB.Action);
    }

    [Fact]
    public void SetAction_ReApply_ReplacesInsteadOfDuplicating()
    {
        var settings = new AppSettings();
        var vm = NewViewModel(NewService(Array.Empty<ProcessMonitorService.ProcessRecord>()), settings);
        var item = new ProcessInfoItem { ProcessName = "chrome.exe" };
        vm.Items.Add(item);

        vm.SetAction(item, ProcessAction.Direct);
        vm.SetAction(item, ProcessAction.Block);

        var rule = Assert.Single(settings.ProcessRules);
        Assert.Equal(ProcessAction.Block, rule.Action);
    }

    [Fact]
    public async Task RefreshAsync_PreCancelledToken_LeavesItemsUntouchedAndPropagatesCancellation()
    {
        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", HasWindow: true),
        });
        var vm = NewViewModel(service);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // ThrowsAnyAsync: a pre-cancelled Task.Run surfaces TaskCanceledException,
        // which derives from OperationCanceledException.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.RefreshAsync(cts.Token));

        Assert.Empty(vm.Items);
        Assert.True(vm.IsEmpty);
        Assert.False(vm.IsRefreshing);
    }

    [Fact]
    public async Task RefreshAsync_AppliesPersistedRulesFromSettings_ToFreshlyMaterializedItems()
    {
        // Persisted state: a Direct rule for QQ.exe saved by a previous session.
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "QQ.exe", Action = ProcessAction.Direct });

        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "QQ.exe", @"C:\Program Files\Tencent\QQ\QQ.exe", HasWindow: true),
        });
        var vm = NewViewModel(service, settings);

        // Act: first refresh materializes the item for the first time this session.
        await vm.RefreshAsync();

        // The freshly created item must inherit the persisted routing action, so
        // the UI matches reality (and the next BuildProcessRules round-trips it).
        var qq = Assert.Single(vm.Items);
        Assert.Equal(ProcessAction.Direct, qq.Action);
    }

    [Fact]
    public async Task RefreshAsync_ItemWithoutPersistedRule_StaysProxy()
    {
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "QQ.exe", Action = ProcessAction.Direct });

        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", HasWindow: true),
        });
        var vm = NewViewModel(service, settings);

        await vm.RefreshAsync();

        var chrome = Assert.Single(vm.Items);
        Assert.Equal(ProcessAction.Proxy, chrome.Action);
    }

    [Fact]
    public async Task RefreshAsync_PersistedRuleMatch_IsCaseInsensitive()
    {
        // The persisted rule uses a different casing than the live process name.
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "qq.exe", Action = ProcessAction.Direct });

        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "QQ.exe", @"C:\Program Files\Tencent\QQ\QQ.exe", HasWindow: true),
        });
        var vm = NewViewModel(service, settings);

        await vm.RefreshAsync();

        var qq = Assert.Single(vm.Items);
        Assert.Equal(ProcessAction.Direct, qq.Action);
    }

    [Fact]
    public async Task RefreshAsync_UserChoosesExplicitProxy_AndRefreshKeepsIt()
    {
        // Seed a persisted Direct rule, then simulate the user choosing explicit
        // Proxy (which is itself a real rule, not rule deletion).
        var settings = new AppSettings();
        settings.ProcessRules.Add(new ProcessRule { ProcessName = "QQ.exe", Action = ProcessAction.Direct });

        var service = NewService(new[]
        {
            new ProcessMonitorService.ProcessRecord(1, "QQ.exe", @"C:\Program Files\Tencent\QQ\QQ.exe", HasWindow: true),
        });
        var vm = NewViewModel(service, settings);

        await vm.RefreshAsync();
        var qq = Assert.Single(vm.Items);
        Assert.Equal(ProcessAction.Direct, qq.Action);

        // Explicit Proxy replaces the old rule; it does not fall back to "none".
        vm.SetAction(qq, ProcessAction.Proxy);
        var proxyRule = Assert.Single(settings.ProcessRules);
        Assert.Equal(ProcessAction.Proxy, proxyRule.Action);

        // Act: a later refresh must project the explicit Proxy rule.
        await vm.RefreshAsync();

        Assert.Equal(ProcessAction.Proxy, qq.Action);
        Assert.Equal(ProcessAction.Proxy, Assert.Single(settings.ProcessRules).Action);
    }

    private static ProcessMonitorService NewService(IEnumerable<ProcessMonitorService.ProcessRecord> records) =>
        new(() => records);

    private static ProcessListViewModel NewViewModel(ProcessMonitorService monitor, AppSettings? settings = null) =>
        new(monitor, settings ?? new AppSettings(), static action => action());
}
