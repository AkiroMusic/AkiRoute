using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Recovery-path tests: unknown formats and semantically invalid legacy data
/// must preserve the original bytes and block autosave instead of collapsing to
/// writable defaults.
/// </summary>
public class SettingsRecoveryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public SettingsRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "akiroute-recovery", Guid.NewGuid().ToString("N"));
        _configPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void UnknownEncryptedWrapper_IsPreservedAndNotWritable()
    {
        Directory.CreateDirectory(_tempDir);
        const string original = "{\"format\":\"akiroute-encrypted-v2\",\"cipher\":\"dpapi-currentuser\",\"data\":\"eA==\"}";
        File.WriteAllText(_configPath, original);

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.UnsupportedFormat, result.Status);
        Assert.False(result.CanAutoSave);
        Assert.True(File.Exists(_configPath), "the original must stay in place");
        Assert.Equal(original, File.ReadAllText(_configPath));
        Assert.NotNull(result.RecoveryPath);
        Assert.True(File.Exists(result.RecoveryPath));
        Assert.Equal(original, File.ReadAllText(result.RecoveryPath!));
    }

    [Fact]
    public void LegacyPort65535_IsReadOnlyAndOriginalPreserved()
    {
        Directory.CreateDirectory(_tempDir);
        const string original = "{\"port\":65535}";
        File.WriteAllText(_configPath, original);

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.ValidationFailed, result.Status);
        Assert.False(result.CanAutoSave);
        Assert.Equal(65535, result.Settings.Port);
        Assert.Equal(original, File.ReadAllText(_configPath));
    }

    [Fact]
    public void DuplicateNodeIds_AreRejectedWithoutDroppingData()
    {
        Directory.CreateDirectory(_tempDir);
        const string original = "{\"nodes\":[" +
            "{\"id\":\"dup\",\"type\":\"ss\",\"address\":\"a.example.com\",\"port\":8388}," +
            "{\"id\":\"dup\",\"type\":\"ss\",\"address\":\"b.example.com\",\"port\":8388}]}";
        File.WriteAllText(_configPath, original);

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.ValidationFailed, result.Status);
        Assert.False(result.CanAutoSave);
        Assert.Equal(2, result.Settings.Nodes.Count);
    }

    [Fact]
    public void UnreadableSettings_BlocksAutoSave()
    {
        Directory.CreateDirectory(_configPath);

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.Unreadable, result.Status);
        Assert.False(result.CanAutoSave);
    }

    [Fact]
    public void CorruptFile_IsPreservedAndAutosaveAllowed()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_configPath, "definitely-not-json");

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.Corrupt, result.Status);
        Assert.True(result.CanAutoSave);
        Assert.Single(Directory.GetFiles(_tempDir, "settings.json.corrupt-*"));
        Assert.False(File.Exists(_configPath));
    }

    [Fact]
    public void ValidLegacyPlaintext_LoadsWritable()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_configPath, "{\"port\":9090}");

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.True(result.CanAutoSave);
        Assert.Equal(9090, result.Settings.Port);
    }

    [Fact]
    public void EncryptedV1RoundTrip_LoadsWritable()
    {
        Directory.CreateDirectory(_tempDir);
        SettingsService.Save(new AppSettings { Port = 9090 }, _configPath);

        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.True(result.CanAutoSave);
        Assert.Equal(9090, result.Settings.Port);
    }

    [Fact]
    public void MissingFile_IsWritableDefaults()
    {
        var result = SettingsService.LoadWithStatus(_configPath);

        Assert.Equal(SettingsLoadStatus.Missing, result.Status);
        Assert.True(result.CanAutoSave);
        Assert.Equal(3333, result.Settings.Port);
    }

    [Fact]
    public void InvalidBackup_IsRejected()
    {
        Directory.CreateDirectory(_tempDir);
        const string invalid = "{\"port\":65535,\"nodes\":[{\"id\":\"a\",\"type\":\"tuic\",\"address\":\"x\",\"port\":1}]}";
        File.WriteAllText(_configPath, invalid);

        var imported = ConfigBackupService.ImportFromFile(_configPath);

        Assert.Null(imported);
    }
}
