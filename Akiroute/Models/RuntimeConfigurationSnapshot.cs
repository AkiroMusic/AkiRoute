using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Immutable configuration the user wants (desired) or the engine is running
/// (active). Revisions let the UI show "pending changes" deterministically.
/// </summary>
public sealed record RuntimeConfigurationSnapshot(
    long Revision,
    string SelectedNodeId,
    ProxyNode? Node,
    IReadOnlyList<ProcessRule> Rules,
    ProxyMode Mode,
    int PreferredPort);

/// <summary>Outcome of applying a desired runtime configuration.</summary>
public sealed record ApplyConfigurationResult(
    bool Success,
    long DesiredRevision,
    long? ActiveRevision,
    bool PreviousConnectionRestored,
    string? Error);
