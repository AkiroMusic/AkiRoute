using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Akiroute.Helpers;
using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>
/// Loads and saves the application settings file.
/// Design note: the parameterless <see cref="Load()"/> / <see cref="Save(AppSettings)"/>
/// overloads are the production entry points and always target
/// <see cref="AppPaths.ConfigFile"/>; the path-based overloads are the test seam
/// (and serve future alternate configs) so unit tests can point at temp files.
/// </summary>
public static class SettingsService
{
    private static readonly object SaveLock = new();

    /// <summary>Loads settings from the default config file; never throws.</summary>
    /// <returns>The persisted settings, or fresh defaults when the file is missing, corrupt or unsupported.</returns>
    public static AppSettings Load() => Load(AppPaths.ConfigFile);

    /// <summary>
    /// Loads settings from <paramref name="configFilePath"/>; never throws.
    /// A missing file returns defaults. A corrupt, empty, or whitespace-only
    /// file is renamed to "&lt;name&gt;.corrupt-&lt;yyyyMMddHHmmss&gt;" before
    /// defaults are returned.
    ///
    /// Reads both the current DPAPI-encrypted wrapper format and the legacy
    /// plain JSON format (older builds). A file encrypted for a DIFFERENT
    /// Windows user/machine cannot be decrypted — it is treated exactly like a
    /// corrupt file: renamed and defaults returned, so the app always starts.
    /// </summary>
    public static AppSettings Load(string configFilePath) => LoadWithStatus(configFilePath).Settings;

    /// <summary>
    /// Loads settings with a status that tells the caller whether autosave is
    /// safe. Unknown wrappers and semantic validation failures leave the original
    /// bytes untouched and set <see cref="SettingsLoadResult.CanAutoSave"/> to
    /// false, so an unsupported document is never silently overwritten.
    /// </summary>
    public static SettingsLoadResult LoadWithStatus(string configFilePath)
    {
        string json;
        try
        {
            json = File.ReadAllText(configFilePath);
        }
        catch (FileNotFoundException)
        {
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, true, null, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing, true, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SettingsService] Cannot read {configFilePath}: {ex.Message}");
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Unreadable, false, null, ex.Message);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            Debug.WriteLine($"[SettingsService] Settings file is empty, backing up: {configFilePath}");
            var preserved = RenameCorruptFile(configFilePath);
            return new SettingsLoadResult(
                new AppSettings(), SettingsLoadStatus.Corrupt, preserved is not null, preserved, "empty settings file");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"[SettingsService] Corrupt settings JSON in {configFilePath}: {ex.Message}");
            var preserved = RenameCorruptFile(configFilePath);
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Corrupt, preserved is not null, preserved, ex.Message);
        }

        if (root is JsonObject wrapper)
        {
            var format = ReadString(wrapper["format"]);
            if (format == SettingsEncryption.FormatMarker)
            {
                try
                {
                    json = SettingsEncryption.DecryptPayloadToJson(json);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SettingsService] Cannot decrypt {configFilePath}: {ex.Message}");
                    AppLogger.Warn(
                        $"[SettingsService] Settings file is encrypted for a different Windows user/machine or is damaged; " +
                        $"renamed and defaults returned: {configFilePath}");
                    var preserved = RenameCorruptFile(configFilePath);
                    return new SettingsLoadResult(
                        new AppSettings(), SettingsLoadStatus.DecryptFailed, preserved is not null, preserved, ex.Message);
                }
            }
            else if (format is not null || wrapper.ContainsKey("data") || wrapper.ContainsKey("cipher"))
            {
                // A wrapper-shaped document from a future/foreign format: keep the
                // original bytes and block autosave instead of treating it as
                // empty writable settings.
                var preserved = PreserveUnsupported(configFilePath);
                AppLogger.Warn(
                    $"[SettingsService] Unsupported settings format '{format ?? "?"}'; original preserved: {preserved ?? configFilePath}");
                return new SettingsLoadResult(
                    new AppSettings(),
                    SettingsLoadStatus.UnsupportedFormat,
                    false,
                    preserved,
                    $"Unsupported settings format '{format ?? "?"}'.");
            }
        }

        AppSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings) ?? new AppSettings();
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"[SettingsService] Corrupt settings JSON in {configFilePath}: {ex.Message}");
            var preserved = RenameCorruptFile(configFilePath);
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Corrupt, preserved is not null, preserved, ex.Message);
        }

        var validation = SettingsValidator.ValidateAndNormalize(settings);
        foreach (var warning in validation.Warnings)
        {
            AppLogger.Warn($"[SettingsService] {warning.Code} ({warning.Path}): {warning.Message}");
        }

        if (!validation.IsValid)
        {
            // Read-only recovery: the original file stays byte-identical and
            // autosave is blocked until the user explicitly applies a fix.
            var preserved = PreserveUnsupported(configFilePath, "validation");
            var error = string.Join("; ", validation.Errors.Select(e => e.Message));
            AppLogger.Warn($"[SettingsService] Settings validation failed; original kept at {preserved ?? configFilePath}: {error}");
            return new SettingsLoadResult(settings, SettingsLoadStatus.ValidationFailed, false, preserved, error);
        }

        return new SettingsLoadResult(settings, SettingsLoadStatus.Loaded, true, null, null);
    }

    /// <summary>Saves settings to the default config file (atomic, thread-safe, DPAPI-encrypted).</summary>
    public static void Save(AppSettings settings)
    {
        AppPaths.EnsureDirectories();
        Save(settings, AppPaths.ConfigFile);
    }

    /// <summary>Saves settings to the given path with the default at-rest encryption.</summary>
    public static void Save(AppSettings settings, string configFilePath)
        => Save(settings, configFilePath, encrypt: true);

    /// <summary>
    /// Atomically saves <paramref name="settings"/> to <paramref name="configFilePath"/>:
    /// the JSON is DPAPI-encrypted by default (CurrentUser scope — see
    /// <see cref="SettingsEncryption"/>; <paramref name="encrypt"/> = false
    /// writes plaintext, used by the backup EXPORT flow so backups stay
    /// portable), written to "&lt;path&gt;.tmp" first, then moved over the
    /// target. If the target is locked the move is retried once after 50 ms; a
    /// second failure is rethrown, never swallowed (the leftover ".tmp" is
    /// cleaned up best-effort). Writes are serialized by a static lock.
    /// </summary>
    public static void Save(AppSettings settings, string configFilePath, bool encrypt)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrEmpty(configFilePath);

        var fullPath = Path.GetFullPath(configFilePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"Config file path has no directory: {configFilePath}", nameof(configFilePath));
        Directory.CreateDirectory(directory);

        var tmpPath = fullPath + ".tmp";
        var json = JsonSerializer.Serialize(settings, AppJsonSerializerContext.Default.AppSettings);
        // Encrypt at the persistence boundary so credentials never touch disk
        // in plaintext (legacy plaintext files migrate on their next save).
        var payload = encrypt ? SettingsEncryption.EncryptToPayload(json) : json;

        lock (SaveLock)
        {
            try
            {
                File.WriteAllText(tmpPath, payload);
                File.Move(tmpPath, fullPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Target may be transiently locked; retry once, then surface the failure.
                Thread.Sleep(50);
                try
                {
                    File.Move(tmpPath, fullPath, overwrite: true);
                }
                catch (Exception retryEx) when (retryEx is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[SettingsService] Save failed, target locked: {fullPath}: {retryEx.Message}");
                    TryDeleteStaging(tmpPath);
                    throw;
                }
            }
            finally
            {
                // A write failure before the move must not leave credentials in staging.
                TryDeleteStaging(tmpPath);
            }
        }
    }

    private static void TryDeleteStaging(string tmpPath)
    {
        try
        {
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SettingsService] Could not remove temp file {tmpPath}: {cleanupEx.Message}");
        }
    }

    private static string? ReadString(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }
        try
        {
            return node.GetValue<string>();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Renames a corrupt settings file to "&lt;name&gt;.corrupt-&lt;timestamp&gt;"
    /// so the original is never silently destroyed. Returns the backup path, or
    /// null when the rename failed (autosave must then stay blocked).
    /// </summary>
    private static string? RenameCorruptFile(string configFilePath)
    {
        var backupPath = $"{configFilePath}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
        try
        {
            File.Move(configFilePath, backupPath);
            AppLogger.Warn($"[SettingsService] Renamed corrupt file to: {backupPath}");
            return backupPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SettingsService] Cannot back up corrupt settings file {configFilePath}: {ex.Message}");
            AppLogger.Warn($"[SettingsService] Cannot back up corrupt settings file {configFilePath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Copies an unsupported document aside while leaving the original untouched.</summary>
    private static string? PreserveUnsupported(string configFilePath, string reason = "unsupported")
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var backupPath = $"{configFilePath}.{reason}-{stamp}-{Guid.NewGuid():N}";
        try
        {
            File.Copy(configFilePath, backupPath, overwrite: false);
            return backupPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn($"[SettingsService] Could not preserve unsupported settings file {configFilePath}: {ex.Message}");
            return null;
        }
    }
}
