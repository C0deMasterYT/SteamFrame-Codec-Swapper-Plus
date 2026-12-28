using SteamFrame.Core;

namespace CodecSwapper;

public sealed partial class TrayApp
{
    private readonly SteamLinkRestore _undo;
    private string _exitStatus = "Restoring Steam Link…";
    private bool _sliderChanged;
    private Task _startupTask = Task.CompletedTask;

    private static bool SteamVrInUse() => RuntimeProcessState.IsRunning("vrserver") ||
        RuntimeProcessState.IsRunning("vrmonitor") || RuntimeProcessState.IsRunning("vrcompositor") ||
        RuntimeProcessState.IsRunning("vrstartup");

    private static void RequireStopped()
    {
        if (SteamVrInUse()) throw new InvalidOperationException("SteamVR started again. Close it and retry.");
    }

    private bool SliderBackupPresent()
    {
        var folder = Path.GetDirectoryName(_paths.Defaults)!;
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "settingsschema.vrsettings.codecswapper-*.bak").Any();
    }

    private async Task<bool> NeedsStoppedRuntimeAsync()
    {
        if (_controller.HostSettingsPending() || _undo.Pending || _driver.NeedsExitCleanup || _sliderChanged ||
            File.Exists(StreamWidth.RestorePath) || _av1Trial.ReadStatus().Live ||
            (await _codec.ReadStatusAsync()).Live) return true;
        if ((await _patch.InspectAsync()).IsPatched) return true;
        if (!SliderBackupPresent()) return false;
        try { return (await ReadSliderStatusAsync()).Restore; }
        catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }

    // Do not terminate SteamVR or a game to free the DLL. The dialog pumps the UI
    // while the user exits SteamVR normally. Two stopped samples avoid shutdown races.
    private bool WaitForSteamVr()
    {
        if (!SteamVrInUse()) return true;
        using var wait = new Form
        {
            Text = "Waiting for SteamVR", ClientSize = new Size(490, 156),
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi
        };
        var cancel = new Button { Text = "Keep Codec Swapper open", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(10) };
        buttons.Controls.Add(cancel);
        wait.Controls.Add(new Label
        {
            Dock = DockStyle.Fill, Padding = new Padding(14),
            Text = "Exit SteamVR when you finish playing. Codec Swapper will restore Steam Link and close automatically once SteamVR releases its files. Keep the Frame connected during cleanup."
        });
        wait.Controls.Add(buttons);
        wait.CancelButton = cancel;
        using var timer = new System.Windows.Forms.Timer { Interval = 650 };
        int stopped = 0;
        timer.Tick += (_, _) =>
        {
            stopped = SteamVrInUse() ? 0 : stopped + 1;
            if (stopped >= 2) wait.DialogResult = DialogResult.OK;
        };
        timer.Start();
        return wait.ShowDialog(_profileWindow) == DialogResult.OK;
    }

    private async Task CloseCodecSessionsAsync()
    {
        _exitStatus = "Restoring the Frame and closing codec sessions…";
        var av1 = _av1Trial.ReadStatus();
        if (av1.Live)
        {
            RequireStopped();
            await EndAv1TrialAsync();
            av1 = _av1Trial.ReadStatus();
        }
        if (av1.Live || av1.Stale || av1.Orphaned) throw new InvalidOperationException(av1.Message);
        var status = await _codec.ReadStatusAsync();
        if (status.Live)
        {
            RequireStopped();
            var closed = await _codec.CloseAsync();
            if (closed.State != "closed" || closed.LastResult?.Ok != true) throw new InvalidOperationException(closed.Message);
        }
        else if (!status.CanStart && status.State != "closed") throw new InvalidOperationException(status.Message);
        else if (_controller.Current.IsArmed || _preferences.KeepH264 || _controller.HostSettingsPending())
        {
            if (_controller.HostSettingsPending()) RequireStopped();
            await DisarmAsync();
        }
        if (_preferences.KeepH264)
        {
            _preferences.KeepH264 = false;
            await _preferences.SaveAsync(AppData.SettingsPath);
        }
        if (_controller.HostSettingsPending(strict: true)) throw new IOException("The H.264 supervisor still has pending settings.");
    }

    private async Task RestoreDriverPatchAsync()
    {
        var patch = await _patch.InspectAsync();
        if (patch.State == BitratePatchState.Original) return;
        if (!patch.IsPatched)
        {
            var folder = Path.GetDirectoryName(patch.FilePath)!;
            if (_driverLimit is 500 or 1000 || File.Exists(patch.ReceiptPath) ||
                (Directory.Exists(folder) && Directory.EnumerateFiles(folder, Path.GetFileName(patch.FilePath) + ".steam-frame-bitrate-*.bak.patch.json").Any()))
                throw new IOException("Steam Link driver verification failed. " + patch.Message);
            return; // No evidence that this copy belongs to Codec Swapper.
        }
        RequireStopped();
        if (!patch.CanRestore || string.IsNullOrEmpty(patch.BackupSha256))
            throw new IOException("No verified original driver is available. " + patch.Message);
        var restored = await _patch.RestoreAsync();
        if (restored.State != BitratePatchState.Original || restored.Sha256 != patch.BackupSha256)
            throw new IOException("Restored driver does not match its verified backup.");
        _driverLimit = restored.InstalledCapMbps;
    }

    private async Task RestoreSliderAsync()
    {
        if (!_sliderChanged && !SliderBackupPresent()) return;
        var slider = await ReadSliderStatusAsync();
        if (slider.Install) { _sliderChanged = false; return; } // already stock
        if (!slider.Restore) throw new IOException(slider.Message);
        RequireStopped();
        await RunLinkSliderAsync(true, cleanup: true);
        if (!(await ReadSliderStatusAsync()).Install) throw new IOException("Slider restoration could not be verified.");
        _sliderChanged = false;
    }

    private async Task<List<string>> RestoreOnExitAsync()
    {
        var errors = new List<string>();
        async Task Attempt(string label, Func<Task> work)
        {
            _exitStatus = "Restoring " + label + "…";
            try { await work(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                errors.Add(label + " — " + e.Message);
                TrayLog("Exit recovery: " + errors[^1]);
            }
        }

        await Attempt("codec sessions", CloseCodecSessionsAsync);
        // A supervisor owns the settings file until its rollback is confirmed.
        // Independent Windows file restores can still run if the headset went offline.
        if (errors.Count == 0)
            await Attempt("Steam Link preferences", () => Task.Run(() => _undo.Restore(SteamVrInUse, StreamWidth.RestorePath)));
        await Attempt("Steam Link slider", RestoreSliderAsync);
        await Attempt("Steam Link driver", RestoreDriverPatchAsync);
        await Attempt("Codec Swapper driver", () => Task.Run(() =>
        {
            if (!_driver.NeedsExitCleanup) return;
            RequireStopped();
            _driver.UnregisterForExit();
        }));
        await Attempt("HEVC options", () =>
        {
            if (File.Exists(AppData.HevcOptionsPath)) File.Delete(AppData.HevcOptionsPath);
            return Task.CompletedTask;
        });
        return errors;
    }

    private async Task ExitAsync(bool handoff = false)
    {
        if (_exiting) return;
        if (_busy && _benchmarkTask is not { IsCompleted: false })
        {
            Balloon("Please wait", "Finish the current operation before exiting.", ToolTipIcon.Warning);
            return;
        }
        _exiting = true;
        _exitStatus = "Checking Steam Link before closing…";
        _poll.Stop();
        _hudTimer.Stop();
        _latest = null;
        _profileWindow!.MainMenuStrip!.Enabled = false;
        bool close = false;
        try
        {
            _benchmarkCancel?.Cancel();
            if (_benchmarkTask is { IsCompleted: false } running) await running;
            await _startupTask;
            while (_reading) await Task.Delay(100);
            // Elevation transfers ownership to the same app. Leave the journal
            // and installed patches for the elevated instance's actual exit.
            if (handoff) { close = true; return; }
            if (SteamVrInUse() && await NeedsStoppedRuntimeAsync() && !WaitForSteamVr()) return;
            var issues = await RestoreOnExitAsync();
            if (issues.Count == 0) { close = true; return; }
            _profileNotice = "Cleanup incomplete. " + string.Join(" ", issues);
            close = MessageBox.Show(_profileWindow, string.Join("\n\n", issues) +
                "\n\nExit with cleanup incomplete? Choose No to review the issue and retry. Recovery files are retained.",
                "Steam Link restoration incomplete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            TrayLog("Exit failed: " + error.Message);
            MessageBox.Show(_profileWindow, error.Message, "Could not complete cleanup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (close) ExitApp();
            else
            {
                _exiting = false;
                _profileWindow.MainMenuStrip!.Enabled = true;
                _poll.Start();
                _hudTimer.Start();
                RefreshAv1Menu();
                if (_setupPage.Visible) _ = RefreshSetupPageAsync();
            }
        }
    }
}
