using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>Outcome of a settings load, including whether writing is safe.</summary>
public enum SettingsLoadStatus
{
    Loaded,
    Missing,
    ValidationFailed,
    Unreadable,
    Corrupt,
    UnsupportedFormat,
    DecryptFailed,
}

/// <summary>Structured diagnostic for a settings validation problem.</summary>
public sealed record SettingsValidationIssue(string Code, string Path, string Message);

/// <summary>Result of validating a candidate settings document.</summary>
public sealed record SettingsValidationResult(
    AppSettings Normalized,
    IReadOnlyList<SettingsValidationIssue> Warnings,
    IReadOnlyList<SettingsValidationIssue> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// A settings load result. <see cref="CanAutoSave"/> is false whenever the
/// original bytes could not be read, parsed or preserved — autosave must then be
/// blocked so an unknown/corrupt file is never silently overwritten.
/// </summary>
public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    bool CanAutoSave,
    string? RecoveryPath,
    string? Error);
