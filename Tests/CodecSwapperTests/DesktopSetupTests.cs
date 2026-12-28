using CodecSwapper;
using SteamFrame.Core;

namespace CodecSwapperTests;

public sealed class DesktopSetupTests
{
    private static readonly BitratePatchStatus Stock = new("driver.dll", "backup", BitratePatchState.Original,
        BitrateBackupState.Missing, "stock", null, false, "stock");

    [Fact]
    public void New_users_can_install_the_encoder_driver_without_a_bitrate_override()
    {
        var choices = DriverActions.For(SteamVrDriverState.NotInstalled, true, Stock, false, false, false);
        Assert.Equal(new DriverActions(true, false, true, true, false, true), choices);
        var unknown = Stock with { State = BitratePatchState.Unsupported };
        Assert.Equal(new DriverActions(true, false, false, false, false, true),
            DriverActions.For(SteamVrDriverState.NotInstalled, true, unknown, false, false, false));
        Assert.False(DriverActions.For(SteamVrDriverState.NotInstalled, false, null, false, false, false).Install);
    }

    [Fact]
    public void Upgrades_and_restore_require_the_correct_backup()
    {
        var patched = Stock with { State = BitratePatchState.Patched, InstalledCapMbps = 500,
            BackupState = BitrateBackupState.VerifiedOriginal };
        DriverActions Choices(BitratePatchStatus status) =>
            DriverActions.For(SteamVrDriverState.Outdated, true, status, false, false, false);
        Assert.Equal(new DriverActions(true, true, false, true, true, true), Choices(patched));
        Assert.False(Choices(patched with { InstalledCapMbps = 1000 }).Apply1000);
        foreach (var state in new[] { BitrateBackupState.Missing, BitrateBackupState.Mismatch })
        {
            var blocked = Choices(patched with { BackupState = state });
            Assert.False(blocked.Restore);
            Assert.False(blocked.Apply1000);
        }
        Assert.False(Choices(Stock with { BackupState = BitrateBackupState.Mismatch }).Apply500);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void Startup_stream_recovery_and_busy_states_block_changes(bool running, bool session, bool busy, bool detected)
    {
        foreach (var patch in new[] { Stock, Stock with { State = BitratePatchState.Patched,
            BackupState = BitrateBackupState.VerifiedOriginal, InstalledCapMbps = 500 } })
        {
            var choices = DriverActions.For(SteamVrDriverState.Outdated, true,
                patch with { VrServerRunning = detected }, running, session, busy);
            Assert.Equal(new DriverActions(false, false, false, false, false, false), choices);
        }
    }
}
