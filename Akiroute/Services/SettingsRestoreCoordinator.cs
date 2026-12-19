using System.Security.Cryptography;
using Akiroute.Helpers;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>Outcome of a config restore transaction.</summary>
public sealed record RestoreResult(
    bool Success,
    bool PreviousStateRestored,
    bool RecoveryRequired,
    string? RecoveryPath,
    string? Error);

/// <summary>
/// Transactional settings restore: validate → pause autosave → drain in-flight
/// work → confirm engine stop → verified recovery copy → persist candidate →
/// apply live state/projections. A failure after persistence rolls back both
/// the live snapshot and the original file; if that rollback also fails the
/// session enters an explicit read-only recovery state.
/// </summary>
public sealed class SettingsRestoreCoordinator
{
    private readonly SettingsPersistenceCoordinator _persistence;
    private readonly string _configPath;
    private readonly Func<AppSettings> _liveSettings;
    private readonly Action<AppSettings> _applyLive;
    private readonly Func<Task<bool>> _stopEngine;
    private readonly Func<CancellationToken, Task> _drainInFlight;
    private readonly Func<Task<bool>> _reconnectPrevious;
    private readonly Action _reproject;
    private readonly Action<Action> _runOnUiThread;

    public SettingsRestoreCoordinator(
        SettingsPersistenceCoordinator persistence,
        string configPath,
        Func<AppSettings> liveSettings,
        Action<AppSettings> applyLive,
        Func<Task<bool>> stopEngine,
        Func<CancellationToken, Task> drainInFlight,
        Func<Task<bool>> reconnectPrevious,
        Action reproject,
        Action<Action>? runOnUiThread = null)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _configPath = configPath;
        _liveSettings = liveSettings;
        _applyLive = applyLive;
        _stopEngine = stopEngine;
        _drainInFlight = drainInFlight;
        _reconnectPrevious = reconnectPrevious;
        _reproject = reproject;
        _runOnUiThread = runOnUiThread ?? (action => action());
    }

    public async Task<RestoreResult> RestoreAsync(AppSettings candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var validation = SettingsValidator.ValidateAndNormalize(candidate);
        if (!validation.IsValid)
        {
            return new RestoreResult(false, false, false, null,
                string.Join("; ", validation.Errors.Select(e => e.Message)));
        }

        // Deep copy on the persistence capture boundary (F01): the live state
        // must never be serialized on an arbitrary thread while a subscription
        // commit may be mutating it.
        var previous = _persistence.CaptureSnapshot();

        await using var lease = await _persistence.PauseAsync(cancellationToken);

        // Inside the transaction window: autosave is now paused, so the on-disk
        // document can no longer change under us and the recovery copy matches
        // exactly the file state this restore is about to replace (F18).
        var recoveryPath = TryCreateRecoveryCopy();

        await _drainInFlight(cancellationToken);

        if (!await _stopEngine())
        {
            return new RestoreResult(false, true, false, recoveryPath,
                "The engine did not confirm its stop; restore aborted.");
        }

        try
        {
            SettingsService.Save(validation.Normalized, _configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _reconnectPrevious();
            return new RestoreResult(false, true, false, recoveryPath, ex.Message);
        }

        try
        {
            _runOnUiThread(() =>
            {
                _applyLive(validation.Normalized);
                _reproject();
            });
            return new RestoreResult(true, false, false, recoveryPath, null);
        }
        catch (Exception applyEx)
        {
            try
            {
                _runOnUiThread(() =>
                {
                    _applyLive(previous);
                    _reproject();
                });
                SettingsService.Save(previous, _configPath);
            }
            catch (Exception rollbackEx)
            {
                // Both artifacts stay on disk; the session must stay read-only.
                _liveSettings().AutoSaveBlocked = true;
                return new RestoreResult(false, false, true, recoveryPath,
                    $"{applyEx.Message}; rollback failed: {rollbackEx.Message}");
            }

            await _reconnectPrevious();
            return new RestoreResult(false, true, false, recoveryPath, applyEx.Message);
        }
    }

    /// <summary>Copies the current config aside and verifies the copy before proceeding.</summary>
    private string? TryCreateRecoveryCopy()
    {
        try
        {
            if (!File.Exists(_configPath))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(_configPath);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var path = $"{_configPath}.recovery-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            File.WriteAllBytes(path, bytes);
            var copyHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            if (!string.Equals(hash, copyHash, StringComparison.Ordinal))
            {
                AppLogger.Warn("[Restore] Recovery copy hash mismatch; aborting recovery copy.");
                return null;
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn($"[Restore] Could not create a recovery copy: {ex.Message}");
            return null;
        }
    }
}
