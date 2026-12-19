using System.Collections.ObjectModel;
using Akiroute.Helpers;
using Akiroute.Models;
using Akiroute.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Akiroute.ViewModels;

/// <summary>
/// View model for the per-process routing panel (plan §4.2): consumes the
/// <see cref="ProcessMonitorService"/> to populate the bound process list, owns the
/// user's per-process routing action, and produces the <see cref="ProcessRule"/> list
/// handed to <see cref="XrayConfigBuilder"/> when the proxy starts.
///
/// Threading model: <see cref="Items"/> is mutated only on the UI thread — refreshes
/// marshal through the injected <c>runOnUiThread</c> seam (defaulting to
/// <see cref="DispatcherHelper.RunOnUiThread"/>) — while <see cref="BuildProcessRules"/>
/// may run from any thread and snapshots the collection under a lock.
/// </summary>
public partial class ProcessListViewModel : ObservableObject
{
    private readonly ProcessMonitorService _monitor;
    private readonly Action<Action> _runOnUiThread;

    /// <summary>Serializes access to <see cref="Items"/> between the UI-thread
    /// refresh path and background <see cref="BuildProcessRules"/> callers.</summary>
    private readonly object _itemsGate = new();

    private bool _isRefreshing;
    private bool _isEmpty = true;

    /// <summary>
    /// Bound by the ListView; repopulated in place on each refresh so the selected
    /// item and scroll position survive rescanning.
    /// </summary>
    public ObservableCollection<ProcessInfoItem> Items { get; } = new();

    /// <summary>True while a refresh enumeration is in flight (drives a ProgressRing).</summary>
    public bool IsRefreshing
    {
        get => _isRefreshing;
        set => SetProperty(ref _isRefreshing, value);
    }

    /// <summary>True when no processes are listed (drives the empty-state hint).</summary>
    public bool IsEmpty
    {
        get => _isEmpty;
        set => SetProperty(ref _isEmpty, value);
    }

    /// <summary>The shared settings singleton; <see cref="SetAction"/> persists rules into it.</summary>
    public AppSettings Settings { get; }

    /// <summary>
    /// Raised after a routing action changes and <see cref="AppSettings.ProcessRules"/>
    /// has been updated. The View/App layer hooks this to trigger a settings save.
    /// </summary>
    public event EventHandler? RulesChanged;

    /// <summary>
    /// Creates the view model using the real UI dispatcher as the thread marshaler.
    /// </summary>
    /// <param name="monitor">The process monitor backing the list.</param>
    /// <param name="settings">The application settings singleton.</param>
    public ProcessListViewModel(ProcessMonitorService monitor, AppSettings settings)
        : this(monitor, settings, DispatcherHelper.RunOnUiThread)
    {
    }

    /// <summary>
    /// Creates the view model with an explicit thread marshaler. Test seam: unit
    /// tests pass an inline action because the plain test host has no dispatcher.
    /// </summary>
    /// <param name="monitor">The process monitor backing the list.</param>
    /// <param name="settings">The application settings singleton.</param>
    /// <param name="runOnUiThread">Executes an action on the UI thread.</param>
    public ProcessListViewModel(ProcessMonitorService monitor, AppSettings settings, Action<Action> runOnUiThread)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _runOnUiThread = runOnUiThread ?? throw new ArgumentNullException(nameof(runOnUiThread));

        // The list starts empty; the partial property cannot carry an initializer.
        IsEmpty = true;
    }

    /// <summary>
    /// Enumerates the current processes off the UI thread and repopulates
    /// <see cref="Items"/>. Previously seen processes keep their cached
    /// <see cref="ProcessInfoItem"/> (the monitor preserves <see cref="ProcessAction"/>
    /// across scans), so the user's routing choices survive refreshes.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pending refresh. A cancelled
    /// refresh leaves <see cref="Items"/> untouched and propagates
    /// <see cref="OperationCanceledException"/>.</param>
    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        IsRefreshing = true;
        try
        {
            // Enumerate off the UI thread; the monitor's cache is concurrent-safe.
            var snapshot = await Task.Run(() => _monitor.GetCurrentProcesses(), cancellationToken).ConfigureAwait(true);

            // A token cancelled while the scan ran propagates here, before any
            // marshaling, so the UI-thread callback never throws.
            cancellationToken.ThrowIfCancellationRequested();

            // Extract icons (cached per path) before the items reach the list.
            // Requires the WinUI runtime; in its absence extraction fails to
            // null and the list simply shows no icons.
            await _monitor.EnsureIconsAsync(snapshot).ConfigureAwait(true);

            // Marshal back to the UI thread before touching the bound collection.
            _runOnUiThread(() =>
            {
                // Inherit any persisted routing rules so freshly materialized
                // items (first scan of a session) reflect saved choices instead of
                // defaulting to Proxy. Idempotent: in-session changes via SetAction
                // stay in sync with Settings.ProcessRules, so re-applying is a no-op.
                ApplyPersistedRules(snapshot);

                lock (_itemsGate)
                {
                    Items.Clear();
                    foreach (var item in snapshot)
                    {
                        Items.Add(item);
                    }

                    IsEmpty = Items.Count == 0;
                }
            });
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    /// <summary>
    /// Applies an EXPLICIT routing action (Proxy/Direct/Block) for one process
    /// and raises <see cref="RulesChanged"/>. All three actions are persisted:
    /// Proxy is a real rule, not "no rule" — otherwise an explicit proxy choice
    /// would silently fall back to the mode's direct catch-all in
    /// DirectOnly/ProcessOnly. Use <see cref="ResetAction"/> to return a process
    /// to mode inheritance.
    /// </summary>
    /// <param name="item">The process item being re-routed — a live <see cref="Items"/>
    /// entry, as passed back by the per-item toggle.</param>
    /// <param name="action">The explicit routing action to apply.</param>
    public void SetAction(ProcessInfoItem item, ProcessAction action)
    {
        ArgumentNullException.ThrowIfNull(item);

        var processName = item.ProcessName?.Trim();
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        var existing = FindRule(processName);
        if (item.Action == action && existing?.Action == action)
        {
            return;
        }

        item.Action = action;
        RemoveRules(processName);
        Settings.ProcessRules.Add(new ProcessRule { ProcessName = processName, Action = action });
        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Returns a process to mode inheritance by removing its explicit rule.
    /// </summary>
    public void ResetAction(ProcessInfoItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var processName = item.ProcessName?.Trim();
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        item.Action = ProcessAction.Proxy;
        RemoveRules(processName);
        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    private ProcessRule? FindRule(string processName)
    {
        foreach (var rule in Settings.ProcessRules)
        {
            if (string.Equals(rule.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
            {
                return rule;
            }
        }

        return null;
    }

    private void RemoveRules(string processName)
    {
        // Remove every existing rule for this process name (last-write-wins,
        // case-insensitive).
        for (var i = Settings.ProcessRules.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Settings.ProcessRules[i].ProcessName, processName, StringComparison.OrdinalIgnoreCase))
            {
                Settings.ProcessRules.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Projects the authoritative rule table onto every materialized item —
    /// including cached items whose action may be stale after a restore. Rows
    /// sharing a process name (different executable paths) stay consistent.
    /// </summary>
    private void ApplyPersistedRules(IEnumerable<ProcessInfoItem> snapshot)
    {
        var byName = new Dictionary<string, ProcessAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Settings.ProcessRules)
        {
            if (!string.IsNullOrWhiteSpace(rule.ProcessName))
            {
                byName[rule.ProcessName.Trim()] = rule.Action;
            }
        }

        foreach (var item in snapshot)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ProcessName))
            {
                continue;
            }

            item.Action = byName.TryGetValue(item.ProcessName.Trim(), out var action)
                ? action
                : ProcessAction.Proxy;
        }
    }

    /// <summary>Re-applies the persisted rules to the current items (restore hook).</summary>
    public void ApplyRulesToItems()
    {
        lock (_itemsGate)
        {
            ApplyPersistedRules(Items);
        }
    }

    /// <summary>
    /// Builds the <see cref="ProcessRule"/> list consumed by
    /// <see cref="XrayConfigBuilder.Build"/>. Every explicit action — including
    /// Proxy — produces a rule; blank process names are skipped, duplicates are
    /// deduped keeping the last, and the result is sorted by process name so the
    /// generated xray config is stable across refreshes. Safe to call from any thread.
    /// </summary>
    public IReadOnlyList<ProcessRule> BuildProcessRules()
    {
        ProcessInfoItem[] items;
        lock (_itemsGate)
        {
            items = Items.ToArray();
        }

        var byName = new Dictionary<string, ProcessRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ProcessName))
            {
                continue;
            }

            byName[item.ProcessName] = new ProcessRule { ProcessName = item.ProcessName, Action = item.Action };
        }

        var rules = byName.Values.ToList();
        rules.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.ProcessName, b.ProcessName));
        return rules;
    }
}
