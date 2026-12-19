using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Akiroute.Helpers;
using Akiroute.Models;
using Akiroute.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Akiroute.ViewModels;

/// <summary>
/// View model for the node-list panel (plan §4.1): exposes the filtered node
/// collection, live search filtering, latency pinging via <see cref="PingService"/>,
/// node selection persisted to <see cref="AppSettings.SelectedNodeId"/>, and link /
/// subscription imports backed by <see cref="NodeLinkParser"/> and
/// <see cref="ClashConfigParser"/>.
///
/// Threading model: <see cref="Nodes"/> is mutated only on the UI thread — every
/// mutation is marshaled through the injected <c>runOnUiThread</c> seam (defaulting
/// to <see cref="DispatcherHelper.RunOnUiThread"/>) — while the private node
/// repository is guarded by a lock so background operations (ping completions) can
/// read it safely.
///
/// State boundary (F01): the model commit of every subscription apply
/// (<c>Settings.Nodes</c>/<c>Settings.Subscriptions</c> mutation) runs on the
/// injected <see cref="IStateDispatcher"/> — the UI thread in production, the
/// same thread <see cref="Services.SettingsPersistenceCoordinator"/> captures
/// snapshots on — so a save can never serialize a list mid-mutation. With a null
/// dispatcher (test host) the commit runs inline on the calling thread.
/// </summary>
public partial class NodeListViewModel : ObservableObject
{
    private readonly PingService _ping;
    private readonly Action<Action> _runOnUiThread;
    private readonly IStateDispatcher? _uiState;

    /// <summary>
    /// Bounded subscription client (manual redirects, no https downgrade,
    /// streamed 8 MiB cap, 15 s timeout). Shared instance as a test seam
    /// alternative; production code never requests a feed without these limits.
    /// </summary>
    private static readonly HttpSubscriptionClient SubscriptionClient = new();

    /// <summary>
    /// Test seam: when non-null, subscription fetches use this delegate instead of
    /// the bounded <see cref="HttpSubscriptionClient"/>. Set to <c>null</c> in test teardown.
    /// </summary>
    internal Func<Uri, CancellationToken, Task<string>>? SubscriptionFetchOverrideForTests { get; set; }

    /// <summary>Serializes access to <see cref="_allNodes"/>.</summary>
    private readonly object _nodesGate = new();

    private readonly SubscriptionRefreshCoordinator _refreshCoordinator = new();

    /// <summary>Complete, unfiltered node repository; <see cref="Nodes"/> is a projection of this.</summary>
    private readonly List<ProxyNode> _allNodes = new();

    private ProxyNode? _selectedNode;
    private string? _searchText;
    private bool _isPinging;
    private DateTimeOffset? _lastAutoPingAt;
    private string? _importError;

    /// <summary>Bound by the node ListView; refreshed by <see cref="ApplyFilter"/>.</summary>
    public ObservableCollection<ProxyNode> Nodes { get; } = new();

    /// <summary>The shared settings singleton; <see cref="SelectNode"/> persists the choice into it.</summary>
    public AppSettings Settings { get; }

    /// <summary>The node currently selected in the list; also persisted via <see cref="AppSettings.SelectedNodeId"/>.</summary>
    public ProxyNode? SelectedNode
    {
        get => _selectedNode;
        set => SetProperty(ref _selectedNode, value);
    }

    /// <summary>Live search filter applied to <see cref="Nodes"/>; null or blank shows every node.</summary>
    public string? SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _runOnUiThread(ApplyFilter);
            }
        }
    }

    /// <summary>True while a latency ping sweep is in flight (drives a ProgressRing).</summary>
    public bool IsPinging
    {
        get => _isPinging;
        set => SetProperty(ref _isPinging, value);
    }

    /// <summary>Human-readable failure text from the last import attempt; null when the last import succeeded.</summary>
    public string? ImportError
    {
        get => _importError;
        set => SetProperty(ref _importError, value);
    }

    /// <summary>
    /// Raised after any node-list mutation that should be persisted — import
    /// (link / subscription / Clash) AND deletion. The App layer hooks this to
    /// persist <see cref="AppSettings.Nodes"/>.
    /// </summary>
    public event EventHandler? NodesImported;

    /// <summary>Raised when realized node cards must re-render (ping/rename/selection/restore).</summary>
    public event EventHandler? PresentationChanged;

    /// <summary>
    /// Creates the view model using the real UI dispatcher as the thread marshaler.
    /// </summary>
    /// <param name="settings">The application settings singleton.</param>
    /// <param name="ping">The latency probe service.</param>
    public NodeListViewModel(AppSettings settings, PingService ping)
        : this(settings, ping, DispatcherHelper.RunOnUiThread)
    {
    }

    /// <summary>
    /// Creates the view model with an explicit thread marshaler. Test seam: unit
    /// tests pass an inline action because the plain test host has no dispatcher.
    /// </summary>
    /// <param name="settings">The application settings singleton.</param>
    /// <param name="ping">The latency probe service.</param>
    /// <param name="runOnUiThread">Executes an action on the UI thread.</param>
    /// <param name="uiState">
    /// Marshals the settings-model commit onto the state (UI) thread; null runs
    /// the commit inline on the calling thread (test host without a dispatcher).
    /// Production binds the SAME dispatcher the persistence coordinator captures
    /// snapshots on (F01 shared boundary).
    /// </param>
    public NodeListViewModel(
        AppSettings settings,
        PingService ping,
        Action<Action> runOnUiThread,
        IStateDispatcher? uiState = null)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ping = ping ?? throw new ArgumentNullException(nameof(ping));
        _runOnUiThread = runOnUiThread ?? throw new ArgumentNullException(nameof(runOnUiThread));
        _uiState = uiState;

        // Seed the repository from the persisted node list and restore the selection.
        lock (_nodesGate)
        {
            foreach (var node in settings.Nodes)
            {
                if (node is not null)
                {
                    _allNodes.Add(node);
                }
            }
        }

        foreach (var node in _allNodes)
        {
            Nodes.Add(node);
            if (node.Id == settings.SelectedNodeId)
            {
                node.IsSelected = true;
                SelectedNode = node;
            }
        }
    }

    /// <summary>
    /// Adds a single node to the repository and refreshes the filtered projection.
    /// No import event is raised; use the import commands when the node arrives
    /// through the paste/URL flows that should trigger a settings save.
    /// </summary>
    /// <param name="node">The node to add.</param>
    public void AddNode(ProxyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        lock (_nodesGate)
        {
            _allNodes.Add(node);
            Settings.Nodes.Add(node);
        }

        _runOnUiThread(ApplyFilter);
    }

    /// <summary>
    /// Removes a node from the repository and persists the change. If the removed
    /// node was the active selection, the selection moves to the next available node
    /// (or clears when the list is empty). Uses reference equality to locate the
    /// exact instance.
    /// </summary>
    /// <param name="node">The node to remove.</param>
    [RelayCommand]
    private void DeleteNode(ProxyNode node)
    {
        if (node is null)
        {
            return;
        }

        lock (_nodesGate)
        {
            // Capture the position BEFORE removal so the selection can fall to
            // the adjacent (same-index) node afterwards.
            var removedIndex = _allNodes.IndexOf(node);
            var removed = removedIndex >= 0 && _allNodes.Remove(node);
            if (!removed)
            {
                return;
            }

            Settings.Nodes.Remove(node);

            // Update selection if the deleted node was selected: prefer the
            // adjacent (same-index) node so focus "stays in place" instead of
            // jumping to the top of the list.
            if (ReferenceEquals(SelectedNode, node))
            {
                ProxyNode? next = null;
                if (_allNodes.Count > 0)
                {
                    var idx = Math.Clamp(removedIndex, 0, _allNodes.Count - 1);
                    next = _allNodes[idx];
                }

                foreach (var candidate in _allNodes)
                {
                    candidate.IsSelected = false;
                }

                if (next is not null)
                {
                    next.IsSelected = true;
                }

                SelectedNode = next;
                Settings.SelectedNodeId = next?.Id ?? "";
            }
        }

        _runOnUiThread(() =>
        {
            ApplyFilter();
            NodesImported?.Invoke(this, EventArgs.Empty);
            PresentationChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    /// Re-seeds the repository from <see cref="Settings.Nodes"/> (used by the
    /// config-restore flow, which refills the shared settings in place). Clears
    /// the existing repository and filtered projection, then re-applies the
    /// persisted selection when its node still exists.
    /// </summary>
    public void ReloadFromSettings()
    {
        lock (_nodesGate)
        {
            _allNodes.Clear();
            foreach (var node in Settings.Nodes)
            {
                if (node is not null)
                {
                    _allNodes.Add(node);
                }
            }
        }

        _runOnUiThread(() =>
        {
            var restoredId = Settings.SelectedNodeId;
            ProxyNode? selected = null;
            lock (_nodesGate)
            {
                foreach (var node in _allNodes)
                {
                    node.IsSelected = node.Id == restoredId;
                    if (node.IsSelected && selected is null)
                    {
                        selected = node;
                    }
                }
            }

            SelectedNode = selected;
            ApplyFilter();
        });
    }

    /// <summary>
    /// Pings every known node concurrently through the injected
    /// <see cref="PingService"/> and writes each measured latency back onto the
    /// node. Never throws: the service swallows cancellation and probe failures.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pending ping sweep.</param>
    [RelayCommand]
    public async Task PingAllAsync(CancellationToken cancellationToken = default)
    {
        IsPinging = true;
        try
        {
            ProxyNode[] snapshot;
            lock (_nodesGate)
            {
                snapshot = _allNodes.ToArray();
            }

            await _ping.PingAllAsync(snapshot, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            IsPinging = false;
            NotifyPresentationChanged();
        }
    }

    /// <summary>
    /// Marks <paramref name="node"/> as the active selection, clears any prior
    /// selection, and persists the choice to <see cref="AppSettings.SelectedNodeId"/>.
    /// Operates on the full repository so a node hidden by the search filter can
    /// still be selected. The persistence EVENT is raised immediately so the
    /// selection survives a crash (window-close saves alone would lose it).
    /// </summary>
    /// <param name="node">The node to select, or null to clear the selection.</param>
    [RelayCommand]
    public void SelectNode(ProxyNode? node)
    {
        _runOnUiThread(() =>
        {
            bool changed;
            lock (_nodesGate)
            {
                changed = !ReferenceEquals(SelectedNode, node);
                foreach (var candidate in _allNodes)
                {
                    candidate.IsSelected = ReferenceEquals(candidate, node);
                }

                SelectedNode = node;
                Settings.SelectedNodeId = node?.Id ?? "";
            }

            // The import event doubles as the "node state changed — persist"
            // signal; raised only on an actual change.
            if (changed)
            {
                NodesImported?.Invoke(this, EventArgs.Empty);
                PresentationChanged?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    /// <summary>
    /// Imports nodes from pasted text — either link tokens (parsed via
    /// <see cref="NodeLinkParser"/>) or a Clash YAML document (parsed via
    /// <see cref="ClashConfigParser"/> as a fallback). New nodes are appended
    /// (deduped by full configuration fingerprint — the same endpoint with
    /// different credentials coexists) and <see cref="NodesImported"/> is raised when
    /// at least one node was added.
    /// </summary>
    /// <param name="text">Raw link text or Clash YAML to import.</param>
    /// <returns>A human-readable import summary, or null when nothing was added.</returns>
    [RelayCommand]
    public Task<string?> ImportAsync(string? text)
    {
        return Task.FromResult(ImportCore(text));
    }

    /// <summary>
    /// Fetches a subscription URL and imports its nodes. The fetch is tracked by
    /// the refresh coordinator (so a restore can invalidate it), and a URL
    /// already known to the app is applied through the replacement path instead
    /// of being appended again.
    /// </summary>
    /// <param name="url">The subscription feed URL.</param>
    /// <param name="cancellationToken">Cancels the in-flight fetch.</param>
    [RelayCommand]
    public async Task ImportSubscriptionAsync(string? url, CancellationToken cancellationToken = default)
    {
        ImportError = null;

        if (!SubscriptionIdentity.TryGetKey(url, out var key))
        {
            ImportError = Loc.Get("Error.SubUrlInvalid");
            return;
        }

        var uri = new Uri(url!.Trim());
        var importKey = "import:" + key;
        var refresh = _refreshCoordinator.RefreshAsync(
            importKey,
            ct => SubscriptionFetchOverrideForTests is not null
                ? SubscriptionFetchOverrideForTests(uri, ct)
                : SubscriptionClient.FetchAsync(uri, ct),
            (content, guard) => ApplyImportAsync(url!.Trim(), uri, key, content, guard),
            cancellationToken);
        _refreshCoordinator.Track(refresh);

        var result = await refresh.ConfigureAwait(false);
        if (result.Status == SubscriptionRefreshStatus.Failed)
        {
            ImportError = string.Format(Loc.Get("Error.SubFetchFailed"), result.Error);
        }
        else if (result.Status is SubscriptionRefreshStatus.Stale or SubscriptionRefreshStatus.Cancelled)
        {
            ImportError = Loc.Get("Info.SubUpdateDiscarded");
        }
        else if (result.Status == SubscriptionRefreshStatus.Invalid)
        {
            ImportError = Loc.Get("Error.SubNoNodesParsed");
        }
    }

    /// <summary>
    /// Applies an import response: resolves/creates the feed entry and either
    /// replaces an existing feed or adds the new feed's deduplicated nodes. The
    /// guard is re-checked under the node lock immediately before mutation, and
    /// the model commit itself runs on the state thread (F01 boundary).
    /// </summary>
    private async Task<SubscriptionApplyOutcome> ApplyImportAsync(
        string url, Uri uri, string key, string content, Func<bool> guard)
    {
        var parsed = NodeLinkParser.ParseDetailed(content);
        var imported = parsed.Nodes;
        if (imported.Count == 0)
        {
            imported.AddRange(ClashConfigParser.Parse(content));
        }

        if (imported.Count == 0)
        {
            return new SubscriptionApplyOutcome(0, 0, 0, Loc.Get("Error.SubNoNodesParsed"), HasNodes: false);
        }

        var existing = await OnStateThread(() =>
        {
            lock (_nodesGate)
            {
                return FindSubscriptionByKey(key);
            }
        }).ConfigureAwait(false);

        if (existing is not null)
        {
            return await ApplyFeedParsedAsync(existing, imported, parsed.Warnings.Count, guard).ConfigureAwait(false);
        }

        var commit = await OnStateThread(() => CommitNewFeed(url, uri, key, imported, guard)).ConfigureAwait(false);
        if (commit.Stale)
        {
            return new SubscriptionApplyOutcome(0, 0, 0, string.Empty, Stale: true);
        }

        if (commit.ReplacedExisting)
        {
            // A concurrent import created the same feed between the pre-check
            // and the commit; route through the replacement path so the outcome
            // and event flow stay identical to a plain re-import.
            return await ApplyFeedParsedAsync(
                commit.Existing!, imported, parsed.Warnings.Count, guard).ConfigureAwait(false);
        }

        var insecure = CountInsecureNodes(imported);
        if (insecure > 0)
        {
            ImportError = string.Format(Loc.Get("Error.InsecureNotSupported"), insecure);
        }

        // Mirrors AddImported's unconditional raise for subscription imports:
        // the entry's LastUpdated must be persisted even without new nodes.
        _runOnUiThread(() =>
        {
            ApplyFilter();
            NodesImported?.Invoke(this, EventArgs.Empty);
            PresentationChanged?.Invoke(this, EventArgs.Empty);
        });

        if (parsed.Warnings.Count > 0 && ImportError is null)
        {
            ImportError = string.Format(Loc.Get("Error.ImportWarnings"), parsed.Warnings.Count);
        }

        return new SubscriptionApplyOutcome(
            commit.Added, 0, 0, string.Format(Loc.Get("Info.ImportedNodes"), commit.Added));
    }

    /// <summary>Finds the subscription entry whose URL identity matches <paramref name="key"/>; call under <see cref="_nodesGate"/>.</summary>
    private SubscriptionEntry? FindSubscriptionByKey(string key) =>
        Settings.Subscriptions.Find(
            s => s is not null
                 && SubscriptionIdentity.TryGetKey(s.Url, out var existingKey)
                 && string.Equals(existingKey, key, StringComparison.Ordinal));

    /// <summary>
    /// Re-fetches the subscription feed for <paramref name="entry"/> and applies
    /// the fresh parse through the source-scoped replacement path.
    /// </summary>
    /// <param name="entry">The subscription to update.</param>
    /// <param name="cancellationToken">Cancels the in-flight fetch.</param>
    /// <returns>
    /// Human-readable summary on success or a failure description. On failure
    /// the node list and <see cref="SubscriptionEntry.LastUpdated"/> are left
    /// untouched.
    /// </returns>
    public async Task<string> UpdateSubscriptionAsync(SubscriptionEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry is null || !SubscriptionIdentity.IsValid(entry.Url))
        {
            AppLogger.Warn("subscription update failed — invalid url");
            return Loc.Get("Error.SubUrlInvalid");
        }

        var uri = new Uri(entry.Url!.Trim());
        var refresh = _refreshCoordinator.RefreshAsync(
            entry.Id,
            ct => SubscriptionFetchOverrideForTests is not null
                ? SubscriptionFetchOverrideForTests(uri, ct)
                : SubscriptionClient.FetchAsync(uri, ct),
            (content, guard) => ApplyFeedAsync(entry, content, guard),
            cancellationToken);
        _refreshCoordinator.Track(refresh);

        var result = await refresh.ConfigureAwait(false);
        if (result.Status == SubscriptionRefreshStatus.Failed)
        {
            AppLogger.Warn($"subscription update failed url={RedactUrlForLog(entry.Url)} error={ScrubUrlsInText(result.Error)}");
            return string.Format(Loc.Get("Error.SubFetchFailed"), result.Error);
        }

        if (result.Status is SubscriptionRefreshStatus.Stale or SubscriptionRefreshStatus.Cancelled)
        {
            AppLogger.Info($"subscription update discarded ({result.Status}) url={RedactUrlForLog(entry.Url)}");
            return Loc.Get("Info.SubUpdateDiscarded");
        }

        return result.Summary;
    }

    /// <summary>Invalidates every in-flight refresh; used by the restore transaction.</summary>
    public void InvalidateAllSubscriptionUpdates() => _refreshCoordinator.InvalidateAll();

    /// <summary>Waits for in-flight refreshes to finish (restore boundary).</summary>
    public Task DrainSubscriptionUpdatesAsync(CancellationToken cancellationToken) =>
        _refreshCoordinator.DrainAsync(cancellationToken);

    /// <summary>
    /// Parses a feed body and applies it under source-scoped identity. The guard
    /// is evaluated inside the node lock immediately before any mutation, so an
    /// invalidation that races the check cannot resurrect a removed feed.
    /// </summary>
    private async Task<SubscriptionApplyOutcome> ApplyFeedAsync(SubscriptionEntry entry, string content, Func<bool> guard)
    {
        var parsed = NodeLinkParser.ParseDetailed(content);
        var fresh = parsed.Nodes;
        if (fresh.Count == 0)
        {
            fresh.AddRange(ClashConfigParser.Parse(content));
        }

        if (fresh.Count == 0)
        {
            AppLogger.Warn($"subscription update parsed 0 nodes url={RedactUrlForLog(entry.Url)}");
            return new SubscriptionApplyOutcome(0, 0, 0, Loc.Get("Error.SubNoNodesParsedShort"), HasNodes: false);
        }

        return await ApplyFeedParsedAsync(entry, fresh, parsed.Warnings.Count, guard).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies an already-parsed feed under source-scoped identity: nodes owned
    /// by this feed are matched by configuration fingerprint (the same config
    /// keeps its id), stale owned nodes are removed, and additions come from a
    /// deduplicated fresh map. Nodes owned by other sources are never touched.
    /// The model commit is dispatched onto the state thread (F01 boundary).
    /// </summary>
    private async Task<SubscriptionApplyOutcome> ApplyFeedParsedAsync(
        SubscriptionEntry entry,
        List<ProxyNode> fresh,
        int warningCount,
        Func<bool> guard)
    {
        var commit = await OnStateThread(() => CommitFeed(entry, fresh, guard)).ConfigureAwait(false);
        if (commit.Stale)
        {
            return new SubscriptionApplyOutcome(0, 0, 0, string.Empty, Stale: true);
        }

        int added = commit.Added;
        int removed = commit.Removed;
        int renamed = commit.Renamed;
        bool selectionLost = commit.SelectionLost;

        _runOnUiThread(() =>
        {
            // Renames also need a filter refresh: a node renamed into or out of
            // the current search results must appear/disappear immediately.
            if (added + removed > 0 || renamed > 0)
            {
                ApplyFilter();

                if (selectionLost)
                {
                    SelectedNode = null;
                    Settings.SelectedNodeId = "";
                }
            }

            NodesImported?.Invoke(this, EventArgs.Empty);
            PresentationChanged?.Invoke(this, EventArgs.Empty);
        });

        var insecure = CountInsecureNodes(fresh);
        if (insecure > 0)
        {
            ImportError = string.Format(Loc.Get("Error.InsecureNotSupported"), insecure);
        }
        else if (selectionLost)
        {
            ImportError = Loc.Get("Info.SelectionCleared");
        }
        else if (warningCount > 0 && added > 0)
        {
            ImportError = string.Format(Loc.Get("Error.ImportWarnings"), warningCount);
        }

        AppLogger.Info($"subscription updated url={RedactUrlForLog(entry.Url)} added={added} removed={removed}");
        return new SubscriptionApplyOutcome(
            added, removed, renamed, string.Format(Loc.Get("Info.SubUpdated"), added, removed));
    }

    /// <summary>Outcome of one feed commit executed on the state thread.</summary>
    private sealed record FeedCommitResult(
        int Added,
        int Removed,
        int Renamed,
        bool SelectionLost,
        bool Stale = false,
        bool ReplacedExisting = false,
        SubscriptionEntry? Existing = null);

    /// <summary>
    /// Runs <paramref name="func"/> on the state (UI) thread — the shared
    /// settings-mutation boundary. Null dispatcher (test host) runs inline.
    /// </summary>
    private Task<T> OnStateThread<T>(Func<T> func) =>
        _uiState?.InvokeAsync(func, CancellationToken.None) ?? Task.FromResult(func());

    /// <summary>
    /// Commits a fresh feed body under source-scoped identity. Runs on the state
    /// thread under <see cref="_nodesGate"/>: checks the generation guard, then
    /// the restore-window guard (F08) — the entry must still exist in the live
    /// subscription set — and otherwise replaces the feed's owned nodes.
    /// </summary>
    private FeedCommitResult CommitFeed(SubscriptionEntry entry, List<ProxyNode> fresh, Func<bool> guard)
    {
        lock (_nodesGate)
        {
            if (!guard())
            {
                return new FeedCommitResult(0, 0, 0, false, Stale: true);
            }

            // Restore-window guard (F08): a fetch that started during a restore
            // transaction holds a brand-new generation, so the generation check
            // above passes even though the restore replaced the document.
            // Committing would resurrect pre-restore nodes, so the entry must
            // still exist — matched by id AND URL identity — for the commit to
            // apply. Zero mutation otherwise.
            var liveEntry = FindLiveSubscription(entry);
            if (liveEntry is null)
            {
                return new FeedCommitResult(0, 0, 0, false, Stale: true);
            }

            var entryId = liveEntry.Id;

            var freshByFingerprint = new Dictionary<string, ProxyNode>(StringComparer.Ordinal);
            foreach (var node in fresh)
            {
                node.SourceSubscriptionId = entryId;
                freshByFingerprint[NodeIdentity.ConfigurationFingerprint(node)] = node;
            }

            var toRemove = new List<ProxyNode>();
            var nameUpdates = new List<(ProxyNode Node, string Name)>();
            foreach (var owned in _allNodes)
            {
                if (!string.Equals(owned.SourceSubscriptionId, entryId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (freshByFingerprint.TryGetValue(NodeIdentity.ConfigurationFingerprint(owned), out var freshMatch))
                {
                    if (!string.Equals(owned.Name, freshMatch.Name, StringComparison.Ordinal))
                    {
                        nameUpdates.Add((owned, freshMatch.Name ?? string.Empty));
                    }
                }
                else
                {
                    toRemove.Add(owned);
                }
            }

            var existingKeys = new HashSet<string>(
                _allNodes.Select(n => NodeIdentity.ScopedKey(n.SourceSubscriptionId, n)),
                StringComparer.Ordinal);
            var toAdd = freshByFingerprint
                .Where(pair => !existingKeys.Contains(NodeIdentity.ScopedKey(entryId, pair.Value)))
                .Select(pair => pair.Value)
                .ToList();

            var selectionLost = toRemove.Any(n => ReferenceEquals(SelectedNode, n));

            var removed = 0;
            foreach (var node in toRemove)
            {
                if (_allNodes.Remove(node))
                {
                    Settings.Nodes.Remove(node);
                    removed++;
                }
            }

            var added = 0;
            foreach (var node in toAdd)
            {
                _allNodes.Add(node);
                Settings.Nodes.Add(node);
                added++;
            }

            var renamed = nameUpdates.Count;
            foreach (var (owned, name) in nameUpdates)
            {
                owned.Name = name;
            }

            liveEntry.LastUpdated = DateTimeOffset.Now;

            return new FeedCommitResult(added, removed, renamed, selectionLost);
        }
    }

    /// <summary>
    /// Creates a brand-new feed entry and adds its deduplicated nodes. Runs on
    /// the state thread under <see cref="_nodesGate"/>; re-checks the generation
    /// guard and re-resolves the feed by URL so a concurrent same-URL import
    /// routes through the replacement path instead of duplicating the entry.
    /// </summary>
    private FeedCommitResult CommitNewFeed(string url, Uri uri, string key, List<ProxyNode> imported, Func<bool> guard)
    {
        lock (_nodesGate)
        {
            if (!guard())
            {
                return new FeedCommitResult(0, 0, 0, false, Stale: true);
            }

            var existing = FindSubscriptionByKey(key);
            if (existing is not null)
            {
                return new FeedCommitResult(0, 0, 0, false, ReplacedExisting: true, Existing: existing);
            }

            var entry = new SubscriptionEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = uri.Host,
                Url = url,
            };
            Settings.Subscriptions.Add(entry);
            entry.LastUpdated = DateTimeOffset.Now;

            foreach (var node in imported)
            {
                node.SourceSubscriptionId = entry.Id;
            }

            var added = AddImportedCore(imported);
            return new FeedCommitResult(added, 0, 0, false);
        }
    }

    /// <summary>
    /// Restore-window guard lookup (F08): the feed's entry must still be part of
    /// the live subscription set, matched by id AND canonical URL identity. A
    /// restored document that removed the feed — or reused the id for a
    /// different URL — yields null and the commit must not apply.
    /// </summary>
    private SubscriptionEntry? FindLiveSubscription(SubscriptionEntry entry)
    {
        if (!SubscriptionIdentity.TryGetKey(entry.Url, out var entryKey))
        {
            return null;
        }

        foreach (var candidate in Settings.Subscriptions)
        {
            if (candidate is not null
                && string.Equals(candidate.Id, entry.Id, StringComparison.Ordinal)
                && SubscriptionIdentity.TryGetKey(candidate.Url, out var candidateKey)
                && string.Equals(candidateKey, entryKey, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether an automatic update should run based on the current
    /// time, the last successful update, and the effective interval.
    /// </summary>
    /// <param name="now">Current timestamp (injected for determinism).</param>
    /// <param name="lastUpdated">Time of the last successful update; null = never.</param>
    /// <param name="effectiveIntervalMinutes">
    /// Minutes between updates; ≤ 0 means auto-update is disabled.
    /// </param>
    /// <returns><c>true</c> when an update is due.</returns>
    internal static bool ShouldRunUpdate(DateTimeOffset now, DateTimeOffset? lastUpdated, int effectiveIntervalMinutes)
    {
        if (effectiveIntervalMinutes <= 0)
        {
            return false;
        }

        return lastUpdated is null || (now - lastUpdated.Value).TotalMinutes >= effectiveIntervalMinutes;
    }

    /// <summary>
    /// Returns the effective auto-update interval for a subscription: the
    /// per-subscription value when positive, otherwise the global setting.
    /// </summary>
    /// <param name="entry">The subscription entry to query.</param>
    /// <returns>Minutes between updates; ≤ 0 means disabled.</returns>
    public int GetEffectiveIntervalMinutes(SubscriptionEntry entry) =>
        entry.AutoUpdateMinutes > 0 ? entry.AutoUpdateMinutes : Settings.SubscriptionAutoUpdateMinutes;

    /// <summary>
    /// Determines whether an automatic ping should run based on the current
    /// time, the last successful ping, and the effective interval.
    /// </summary>
    /// <param name="now">Current timestamp (injected for determinism).</param>
    /// <param name="lastPingAt">Time of the last successful ping; null = never.</param>
    /// <param name="intervalMinutes">
    /// Minutes between pings; ≤ 0 means auto-ping is disabled.
    /// </param>
    /// <returns><c>true</c> when a ping is due.</returns>
    internal static bool ShouldRunPing(DateTimeOffset now, DateTimeOffset? lastPingAt, int intervalMinutes)
    {
        if (intervalMinutes <= 0)
        {
            return false;
        }

        return lastPingAt is null || (now - lastPingAt.Value).TotalMinutes >= intervalMinutes;
    }

    /// <summary>
    /// Triggers a ping sweep when the auto-ping interval has elapsed since the
    /// last run. The decision is purely time-based (no logging — badges are the
    /// feedback surface).
    /// </summary>
    /// <param name="now">Current timestamp (injected for determinism).</param>
    public async Task RunAutoPingIfDueAsync(DateTimeOffset now)
    {
        var interval = Settings.AutoPingMinutes;
        if (!ShouldRunPing(now, _lastAutoPingAt, interval) || IsPinging)
        {
            return;
        }

        _lastAutoPingAt = now;
        await PingAllAsync().ConfigureAwait(true);
    }

    /// <summary>Parses pasted text into nodes; returns null when nothing was added.</summary>
    private string? ImportCore(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parsed = NodeLinkParser.ParseDetailed(text);
        var imported = parsed.Nodes;
        if (imported.Count == 0)
        {
            imported.AddRange(ClashConfigParser.Parse(text));
        }

        var summary = AddImported(imported);
        if (parsed.Warnings.Count > 0 && ImportError is null)
        {
            ImportError = string.Format(Loc.Get("Error.ImportWarnings"), parsed.Warnings.Count);
        }

        return summary;
    }

    /// <summary>
    /// Appends the not-yet-known nodes from <paramref name="imported"/> to the
    /// repository, refreshes the filtered projection, and raises
    /// <see cref="NodesImported"/> when anything was actually added — or always,
    /// when <paramref name="raiseWhenUnchanged"/> is set (used by subscription
    /// imports, whose <see cref="SubscriptionEntry.LastUpdated"/> must be
    /// persisted even when the feed brought no new nodes).
    /// </summary>
    private string? AddImported(IEnumerable<ProxyNode> imported, bool raiseWhenUnchanged = false)
    {
        var nodes = imported as IList<ProxyNode> ?? imported.ToList();
        var added = AddImportedCore(nodes);

        var insecure = CountInsecureNodes(nodes);
        if (insecure > 0)
        {
            // The bundled engine removed certificate-skip support entirely;
            // such nodes import fine but will likely fail to connect. Surface
            // it through the existing import-error channel instead of failing
            // the import.
            ImportError = string.Format(Loc.Get("Error.InsecureNotSupported"), insecure);
        }

        if (added > 0 || raiseWhenUnchanged)
        {
            _runOnUiThread(() =>
            {
                ApplyFilter();
                NodesImported?.Invoke(this, EventArgs.Empty);
                PresentationChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        if (added == 0)
        {
            return null;
        }

        return string.Format(Loc.Get("Info.ImportedNodes"), added);
    }

    /// <summary>
    /// Mutation core of <see cref="AddImported"/>: appends the not-yet-known
    /// nodes (source-scoped dedupe) under <see cref="_nodesGate"/> and returns
    /// the added count — no events, so the state-thread commit can call it.
    /// </summary>
    private int AddImportedCore(IList<ProxyNode> nodes)
    {
        var added = 0;
        lock (_nodesGate)
        {
            // Dedupe is SOURCE-SCOPED: identity is (subscription id or manual,
            // configuration fingerprint). Nodes from different sources never
            // consume each other's ownership, and manual nodes coexist with a
            // feed's identical configuration.
            var known = new HashSet<string>(
                _allNodes.Select(static node => NodeIdentity.ScopedKey(node.SourceSubscriptionId, node)),
                StringComparer.Ordinal);

            foreach (var node in nodes)
            {
                if (node is null || !known.Add(NodeIdentity.ScopedKey(node.SourceSubscriptionId, node)))
                {
                    continue;
                }

                _allNodes.Add(node);
                Settings.Nodes.Add(node);
                added++;
            }
        }

        return added;
    }

    /// <summary>
    /// Rebuilds <see cref="Nodes"/> to match the search-filtered repository.
    /// The diff runs in place (remove / move / insert) so search keystrokes
    /// preserve scroll position and ListView virtualization.
    /// </summary>
    private void ApplyFilter()
    {
        lock (_nodesGate)
        {
            var query = SearchText?.Trim();
            var target = string.IsNullOrEmpty(query)
                ? _allNodes
                : _allNodes.Where(node => Matches(node, query)).ToList();

            // Remove visible items the filter no longer wants (back to front).
            for (var i = Nodes.Count - 1; i >= 0; i--)
            {
                if (!target.Contains(Nodes[i]))
                {
                    Nodes.RemoveAt(i);
                }
            }

            // Bring the survivors into the target order and insert the missing ones.
            var position = 0;
            foreach (var node in target)
            {
                if (position < Nodes.Count && ReferenceEquals(Nodes[position], node))
                {
                    position++;
                    continue;
                }

                var existing = -1;
                for (var i = position; i < Nodes.Count; i++)
                {
                    if (ReferenceEquals(Nodes[i], node))
                    {
                        existing = i;
                        break;
                    }
                }

                if (existing >= position)
                {
                    Nodes.Move(existing, position);
                }
                else
                {
                    Nodes.Insert(position, node);
                }

                position++;
            }
        }
    }

    /// <summary>True when a node's name or address contains the query (case-insensitive).</summary>
    private static bool Matches(ProxyNode node, string query) =>
        (node.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (node.Address?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Stops a removed subscription's ownership: its nodes become manual nodes
    /// instead of disappearing, and duplicates within the manual pool are
    /// collapsed by configuration fingerprint (first occurrence wins).
    /// </summary>
    public void DetachSubscription(string entryId)
    {
        if (string.IsNullOrEmpty(entryId))
        {
            return;
        }

        var changed = false;
        lock (_nodesGate)
        {
            // Same lock order as the apply guard: invalidation and detachment
            // are atomic with respect to a refresh commit.
            _refreshCoordinator.Invalidate(entryId);

            var manualKeys = new HashSet<string>(
                _allNodes.Where(n => n.SourceSubscriptionId is null)
                    .Select(n => NodeIdentity.ConfigurationFingerprint(n)),
                StringComparer.Ordinal);

            var duplicates = new List<ProxyNode>();
            foreach (var node in _allNodes.Where(n => string.Equals(n.SourceSubscriptionId, entryId, StringComparison.Ordinal)))
            {
                node.SourceSubscriptionId = null;
                changed = true;
                if (!manualKeys.Add(NodeIdentity.ConfigurationFingerprint(node)))
                {
                    duplicates.Add(node);
                }
            }

            foreach (var duplicate in duplicates)
            {
                _allNodes.Remove(duplicate);
                Settings.Nodes.Remove(duplicate);
            }
        }

        if (!changed)
        {
            return;
        }

        _runOnUiThread(() =>
        {
            ApplyFilter();
            NodesImported?.Invoke(this, EventArgs.Empty);
            PresentationChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Notifies the UI that non-observable node fields changed (edit/ping).</summary>
    public void NotifyPresentationChanged() =>
        _runOnUiThread(() => PresentationChanged?.Invoke(this, EventArgs.Empty));

    /// <summary>True when an ExtraParams entry carries a truthy insecure flag.</summary>
    private static bool IsTruthyParam(ProxyNode node, string key)
    {
        if (node.ExtraParams?.TryGetValue(key, out var value) != true || value is null)
        {
            return false;
        }
        return value is System.Text.Json.Nodes.JsonValue jsonValue
            && (jsonValue.TryGetValue<bool>(out var flag) && flag
                || jsonValue.TryGetValue<string>(out var text) && text is "1" or "true");
    }

    /// <summary>Count of imported nodes requesting skipped certificate verification.</summary>
    private static int CountInsecureNodes(IEnumerable<ProxyNode> nodes) =>
        nodes.Count(n => IsTruthyParam(n, "allowInsecure") || IsTruthyParam(n, "insecure"));

    /// <summary>
    /// Replaces every http(s) URL inside a free-form diagnostic text with its
    /// redacted form, so exception messages cannot leak tokens that
    /// <see cref="RedactUrlForLog"/> already stripped elsewhere.
    /// </summary>
    internal static string ScrubUrlsInText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        return System.Text.RegularExpressions.Regex.Replace(
            text,
            "https?://[^\\s\"']+",
            match => RedactUrlForLog(match.Value),
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Renders a subscription URL for logs: scheme, host, and port are kept
    /// for diagnostics. The path segment is dropped entirely — some providers
    /// put the access token in the path (e.g. /sub/&lt;token&gt;) — as are
    /// query values and the fragment; query keys survive.
    /// </summary>
    internal static string RedactUrlForLog(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "[no-url]";
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "[unparsed-url]";
        }

        var builder = new System.Text.StringBuilder();
        builder.Append(uri.Scheme).Append("://").Append(uri.Host);
        if (!uri.IsDefaultPort)
        {
            builder.Append(':').Append(uri.Port);
        }
        // The path is NOT appended: providers hide subscription tokens in
        // path segments (e.g. /sub/<token>).

        if (uri.Query.Length > 1)
        {
            builder.Append('?');
            var first = true;
            foreach (var pair in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var key = equals >= 0 ? pair[..equals] : pair;
                if (!first)
                {
                    builder.Append('&');
                }
                builder.Append(key).Append("=…");
                first = false;
            }
        }

        return builder.ToString();
    }
}
