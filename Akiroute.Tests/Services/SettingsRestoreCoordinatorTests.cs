using Akiroute.Models;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>
/// Restore transaction: invalid candidates never touch disk; a successful
/// restore persists and applies while the engine stays stopped; a failure after
/// persistence rolls back both the file and the live state.
/// </summary>
public class SettingsRestoreCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private AppSettings _live = new();

    public SettingsRestoreCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "akiroute-restore", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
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
    public async Task InvalidCandidate_FailsWithoutWriting()
    {
        SettingsService.Save(_live, _configPath);
        var before = File.ReadAllBytes(_configPath);

        var result = await NewCoordinator(stop: true).RestoreAsync(new AppSettings { Port = 65535 });

        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(_configPath));
    }

    [Fact]
    public async Task Success_PersistsAndAppliesWhileStopped()
    {
        _live.Port = 9090;
        SettingsService.Save(_live, _configPath);
        var coordinator = NewCoordinator(stop: true);

        var result = await coordinator.RestoreAsync(new AppSettings { Port = 9091 });

        Assert.True(result.Success);
        Assert.Equal(9091, _live.Port);
        Assert.Equal(9091, SettingsService.Load(_configPath).Port);
        Assert.NotNull(result.RecoveryPath);
        Assert.True(File.Exists(result.RecoveryPath));
    }

    [Fact]
    public async Task UnconfirmedStop_AbortsBeforePersisting()
    {
        _live.Port = 9090;
        SettingsService.Save(_live, _configPath);
        var before = File.ReadAllBytes(_configPath);

        var result = await NewCoordinator(stop: false).RestoreAsync(new AppSettings { Port = 9091 });

        Assert.False(result.Success);
        Assert.True(result.PreviousStateRestored);
        Assert.Equal(9090, SettingsService.Load(_configPath).Port);
        Assert.Equal(before, File.ReadAllBytes(_configPath));
    }

    [Fact]
    public async Task ApplyFailureAfterPersist_RollsBackFileAndLiveState()
    {
        _live.Port = 9090;
        SettingsService.Save(_live, _configPath);
        var applies = 0;
        var coordinator = NewCoordinator(
            stop: true,
            applyLive: candidate =>
            {
                applies++;
                if (applies == 1)
                {
                    throw new InvalidOperationException("projection failed");
                }

                _live.Port = candidate.Port;
            });

        var result = await coordinator.RestoreAsync(new AppSettings { Port = 9091 });

        Assert.False(result.Success);
        Assert.True(result.PreviousStateRestored);
        Assert.Equal(9090, _live.Port);
        Assert.Equal(9090, SettingsService.Load(_configPath).Port);
    }

    [Fact]
    public async Task RollbackFailure_BlocksAutosave()
    {
        SettingsService.Save(_live, _configPath);
        var coordinator = NewCoordinator(
            stop: true,
            applyLive: _ => throw new InvalidOperationException("always fails"));

        var result = await coordinator.RestoreAsync(new AppSettings { Port = 9091 });

        Assert.False(result.Success);
        Assert.True(result.RecoveryRequired);
        Assert.True(_live.AutoSaveBlocked);
    }

    [Fact]
    public async Task Restore_InvalidatesInFlightRefreshes()
    {
        SettingsService.Save(_live, _configPath);
        var invalidated = false;
        var drained = false;
        var coordinator = NewCoordinator(
            stop: true,
            drain: _ =>
            {
                invalidated = true;
                drained = true;
                return Task.CompletedTask;
            });

        await coordinator.RestoreAsync(new AppSettings { Port = 9091 });

        Assert.True(invalidated);
        Assert.True(drained);
    }

    private SettingsRestoreCoordinator NewCoordinator(
        bool stop,
        Action<AppSettings>? applyLive = null,
        Func<CancellationToken, Task>? drain = null)
    {
        var persistence = new SettingsPersistenceCoordinator(_configPath, () => _live);
        return new SettingsRestoreCoordinator(
            persistence,
            _configPath,
            () => _live,
            applyLive ?? (candidate => _live.Port = candidate.Port),
            () => Task.FromResult(stop),
            drain ?? (_ => Task.CompletedTask),
            () => Task.FromResult(true),
            () => { });
    }
}
