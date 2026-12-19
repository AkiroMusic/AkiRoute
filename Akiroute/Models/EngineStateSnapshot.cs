namespace Akiroute.Services;

/// <summary>
/// Immutable engine lifecycle snapshot. Every commit increments
/// <see cref="Revision"/>; consumers use it to discard stale notifications.
/// <see cref="Generation"/> identifies the process ownership epoch — a new
/// value is assigned whenever a process is registered.
/// </summary>
public sealed record EngineStateSnapshot(
    long Generation,
    long Revision,
    XrayServiceState State,
    bool HasOwnedProcess,
    bool IsRunning,
    int LocalPort,
    int ExitCode,
    string? Error);
