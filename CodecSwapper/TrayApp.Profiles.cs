using SteamFrame.Core;

namespace CodecSwapper;

public sealed partial class TrayApp
{
    private Av1TrialSnapshot _av1Status = Av1TrialSnapshot.NotStarted;
    private ProfileWindow? _profileWindow;
    private StreamCodec? _editing;
    private StreamProfile? _draft;
    private string _profileNotice = "";
    private string _frameCheckNotice = "";
    private long _followAfter;
    private int? _driverLimit;
    private int? _pendingWidth;
    private bool? _linksAllowed;
    private bool? _liveAuto;
    private long _liveAutoUntil;
    private bool _display;
    private (bool? Sharpen, int? Strength, bool? Graphs, bool? Qos) _displayValues;
    private DisplayView DisplayState()
    {
        var stats = _lastSample;
        string output = stats is { CodecVerified: true, Mbps: double mbps } && DateTimeOffset.Now - stats.At < TimeSpan.FromSeconds(4)
            ? $"{stats.Codec}    {mbps:0.0} Mbps encoded    {stats.Fps:0.0} fps    {stats.EncodeErrors} encoder errors"
            : "Live encoder output unavailable. Open the stream monitor or enable the HUD to sample.";
        return new(_hudSettings.Enabled, !_hudSettings.IsLeft, _hudSettings.AutoShow, _statsService.Recording,
            _displayValues.Sharpen, _displayValues.Strength, _displayValues.Graphs, _displayValues.Qos, output);
    }
    private bool _reading;
    private StreamCodec ActiveCodec => _av1Status.Live ? StreamCodec.Av1 :
        _controller.Current.IsArmed ? StreamCodec.H264 : StreamCodec.Hevc;
    private StreamProfile CurrentProfile => _preferences.Profile(ActiveCodec);
    private ProfileView ProfileView()
    {
        var selected = _editing ?? ActiveCodec;
        var saved = _preferences.Profile(selected);
        var draft = _draft ?? saved;
        var blocked = _av1Status.Orphaned || _av1Status.Stale;
        var notice = _av1Status.CanCheckFrame
            ? (_frameCheckNotice.Length > 0 ? _frameCheckNotice :
                "AV1 stopped during SSH startup. Choose Check Frame to verify stock VRLink and the saved settings before retrying.")
            : blocked ? _av1Status.Message : _profileNotice;
        return new(ActiveCodec, selected, draft, saved, _busy || _exiting || _av1Status.Busy || _controller.Current.State is TrayState.Arming or TrayState.Disarming,
            _av1Trial.UsesStock72 && _av1Trial.IsPackaged(out _), blocked, _driverLimit, notice,
            ActiveCodec == StreamCodec.H264 ? Math.Min(_hudWidth, StreamWidth.H264Limit) : _hudWidth, _pendingWidth, _linksAllowed, _display ? DisplayState() : null, _av1Status.LiveBandwidth, _av1Status.CanCheckFrame);
    }

    private Task<EncoderSnapshot> ReadStreamOutputAsync()
    {
        var status = _av1Trial.ReadStatus();
        if (status.Live || status.Orphaned || status.Stale) return Task.FromResult(_av1Trial.ReadOutput(status));
        return _probe.GetSnapshotAsync();
    }

    private async Task ReadCapAsync()
    {
        try { _driverLimit = (await _patch.InspectAsync()).InstalledCapMbps; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { _driverLimit = null; }
    }

    private async Task InstallAutoCeilingAsync()
    {
        EnsureNoAv1Trial();
        var state = await _patch.InspectAsync();
        if (state.VrServerRunning) throw new InvalidOperationException("Close SteamVR before installing the override.");
        if (state.InstalledCapMbps == 1000) return;
        if (!state.CanApply && !state.CanRestore) throw new InvalidOperationException(state.Message);
        if (MessageBox.Show("Allow Steam Link to request up to 1,000 Mbps? This changes both driver ceilings. " +
            "This also sets the built-in Steam Link slider to 25–500 Mbps on recognized layouts. Wildcard menus may also show the original slider. AV1 stays at 480 Mbps and H.264 at 500 Mbps. " +
            "Actual rates depend on the encoder and link. An existing 500 Mbps override will be restored first. " +
            "The original driver backup is retained.", "Steam Link driver limits", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        EnsureNoAv1Trial();
        if (OpenVrSettings.IsRunning) throw new InvalidOperationException("Close SteamVR before installing the override.");
        if (state.IsPatched) await _patch.RestoreAsync();
        var result = await new BitratePatcher().ApplyAutoAsync(_paths.Driver);
        _driverLimit = result.InstalledCapMbps;
        if (_driverLimit != 1000 || !result.CanRestore) throw new InvalidOperationException(result.Message);
        try
        {
            var slider = await RunLinkSliderAsync(restore: false);
            TrayLog(result.Message + " " + slider);
            Balloon("1,000 Mbps driver ceiling installed", slider, ToolTipIcon.Info);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var warning = "The 1,000 Mbps driver ceiling is installed. The built-in slider could not be verified. " +
                error.Message + " You can still use the 500 Mbps slider in Codec Swapper.";
            TrayLog(warning);
            MessageBox.Show(warning, "Steam Link slider", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task RefreshStreamAsync()
    {
        if (_busy || _exiting || _reading) return;
        _reading = true;
        try
        {
            var av1 = _av1Trial.ReadStatus();
            if (av1.Live || av1.Orphaned || av1.Stale) return;
            if (_av1Status.Live) _profileNotice = av1.Message;
            var liveAuto = _steamVrSeen && Environment.TickCount64 < _liveAutoUntil ? _liveAuto : null;
            if (Environment.TickCount64 >= _followAfter && (liveAuto ?? LiveBitrate.ReadAutomatic(_paths.Config, _paths.Defaults)) is bool automatic &&
                automatic != _preferences.AutomaticBandwidth)
            {
                _preferences.AutomaticBandwidth = automatic;
                WriteHevcOptions();
            }
            await _controller.RefreshAsync();
            if (_busy || _av1Trial.ReadStatus().Live || Environment.TickCount64 < _followAfter) return;
            var observed = CurrentProfile with { ManualMbps = _controller.TargetMbps, Automatic = _preferences.AutomaticBandwidth };
            if (observed != CurrentProfile)
            {
                _preferences.StoreProfile(ActiveCodec, observed);
                await _preferences.SaveAsync(AppData.SettingsPath);
            }
        }
        finally { _reading = false; }
    }

    private void ShowProfiles(StreamCodec? codec = null, StreamProfile? draft = null)
    {
        if (codec is { } selection) Edit(selection, draft ?? _preferences.Profile(selection));
        if (_profileWindow is null || _profileWindow.IsDisposed) return;
        if (codec.HasValue) _profileWindow.ShowStreamPage();
        _profileWindow.Show();
        if (_profileWindow.WindowState == FormWindowState.Minimized) _profileWindow.WindowState = FormWindowState.Normal;
        _profileWindow.Activate();
        _ = ReadCapAsync();
    }

    private void Edit(StreamCodec codec, StreamProfile profile)
    {
        _display = false;
        if (codec != (_editing ?? ActiveCodec)) _pendingWidth = null;
        _editing = codec;
        _draft = profile;
        _profileNotice = "";
    }

    private void ProfileAction(string key, int value)
    {
        if (_busy || _exiting) return;
        if (key == "page")
        {
            _display = value == 1;
            if (_display) _ = ReadDisplayAsync();
            return;
        }
        var view = ProfileView();
        if (view.Display != null)
        {
            if (!view.Blocked) _ = RunAsync(() => ChangeDisplayAsync(key, value));
            return;
        }
        if (key == "discard")
        {
            _pendingWidth = null; _editing = null; _draft = null; _profileNotice = "";
            return;
        }
        if (key == "later")
        {
            _profileNotice = "Pending. Choose Apply or Restart when you are ready.";
            return;
        }
        if (key == "check-frame" && view.Blocked && view.CanCheckFrame)
        {
            _ = RunAsync(CheckFrameAsync);
            return;
        }
        if (view.Blocked) return;
        if (key == "apply" || key == "restart")
        {
            // A delayed dashboard message may never turn a live apply into a restart.
            if ((key == "restart") != view.Restart || !view.CanApply) return;
            _ = RunAsync(() => ApplyProfileAsync(view));
            return;
        }
        if (key == "codec" && value is >= 0 and <= 2)
        {
            var codec = (StreamCodec)value;
            if (codec != view.Selected) Edit(codec, _preferences.Profile(codec));
            return;
        }
        if (key == "width")
        {
            if (view.Active != view.Selected || view.Selected == StreamCodec.Av1) return;
            if (value == 0 && view.Selected != StreamCodec.Hevc) return;
            if (value != 0 && (value != StreamWidth.Snapped(value) ||
                (view.Selected == StreamCodec.H264 && value > StreamWidth.H264Limit))) return;
            _pendingWidth = value;
            _profileNotice = "Width change pending. Steam Link may need to restart the stream.";
            return;
        }
        var next = ProfilePanel.Change(view, key, value);
        if (next.Valid && next != view.Profile) Edit(view.Selected, next);
    }

    private async Task ReadDisplayAsync()
    {
        try { _displayValues = await Task.Run(() => OpenVrSettings.ReadDisplayControls(_paths)); }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        { _displayValues = default; }
    }

    private async Task ChangeDisplayAsync(string key, int value)
    {
        bool on = value == 1;
        switch (key)
        {
            case "record": if (_statsService.Recording != on) ToggleRecording(); return;
            case "counters": _healthReader?.ResetCounters(); return;
            case "hud": _hudSettings.Enabled = on; break;
            case "autoshow": _hudSettings.AutoShow = on; break;
            case "hand": _hudSettings.Hand = on ? "right" : "left"; break;
            default:
                Dictionary<string, object?> changes = key switch
                {
                    "sharpen" => new() { ["useSharpening"] = on },
                    "strength" when _displayValues.Strength is int percent =>
                        new() { ["sharpeningStrength"] = Math.Clamp(percent + Math.Sign(value) * 5, 0, 100) / 100.0 },
                    "graphs" => new() { ["showAdvancedGraphs"] = on },
                    "qos" => new() { ["enableQoS"] = on },
                    _ => new()
                };
                if (changes.Count == 0) return;
                _undo.Record(changes);
                await Task.Run(() => OpenVrSettings.Apply(_paths, changes));
                await ReadDisplayAsync();
                _profileNotice = "SteamVR accepted the setting.";
                return;
        }
        SaveHud();
        ApplyHudEnabled();
    }

    private async Task CheckFrameAsync()
    {
        try
        {
            if (!_setup.IsConfigured()) throw new InvalidOperationException("Complete Frame connection under Frame, then check again.");
            _frameCheckNotice = "Checking the paired headset and saved settings…";
            await _av1Trial.CheckFailedStartAsync(_preferences);
            _frameCheckNotice = "";
            _profileNotice = "Stock VRLink and Iris verified. No pending host changes. Select AV1 and review your settings.";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _frameCheckNotice = error.Message + " Check Frame connection under Frame.";
        }
        finally { RefreshAv1Menu(); }
    }

    private async Task ApplyProfileAsync(ProfileView view)
    {
        var next = view.Profile;
        var selected = view.Selected;
        var before = _av1Trial.ReadStatus();
        if (before.Live && before.Stale && view.Selected == StreamCodec.Hevc)
        {
            await EndAv1TrialAsync();
            return;
        }
        if (before.Orphaned || before.Stale || before.Busy || before.Live != (view.Active == StreamCodec.Av1))
            throw new InvalidOperationException("The codec session changed. Check its status and try again. " + before.Message);
        if (_controller.Current.State is TrayState.Arming or TrayState.Disarming || _reading)
            throw new InvalidOperationException("The codec service is updating. Try again in a moment.");
        if (!next.Valid || view.Active != ActiveCodec) throw new InvalidOperationException("The selected stream changed. Review the settings.");
        if (!before.Live && (selected is StreamCodec.Av1 or StreamCodec.H264) && (!_setup.IsConfigured() || !_setup.HasLocalPrerequisites))
        {
            _profileNotice = "Complete Frame setup on the PC, then review your pending changes.";
            ShowSetup();
            return;
        }
        _profileNotice = "Applying settings…";
        _latest = null;
        try
        {
            if (view.LiveAv1Rate)
            {
                if (!before.LiveBandwidth || before.OwnerPid != _av1Status.OwnerPid ||
                    before.OwnerCreatedEpoch != _av1Status.OwnerCreatedEpoch)
                    throw new InvalidOperationException("AV1 session changed. Review the new stream before applying.");
                var liveChanges = LiveBitrate.LiveAv1Values(next);
                _undo.Record(liveChanges, temporaryCodec: true);
                await Task.Run(() => OpenVrSettings.Apply(_paths, liveChanges));
                _av1Trial.Profile = next;
                _profileNotice = next.Automatic ? "Steam Link is adapting the bitrate." :
                    $"Steam Link target {next.ManualMbps} Mbps. AV1 limit {next.Av1Budget} Mbps.";
            }
            else if (selected == StreamCodec.Av1)
            {
                if (!_av1Trial.IsPackaged(out var why)) throw new InvalidOperationException(why);
                if (!_av1Trial.UsesStock72 || !_setup.IsConfigured())
                    throw new InvalidOperationException("AV1 requires the stock 7.2 package and a paired address in Frame connection.");
                if (_driver.Inspect() == SteamVrDriverState.Outdated)
                    throw new InvalidOperationException("Close SteamVR and update the Codec Swapper driver before starting AV1.");
                _frameCheckNotice = "";
                _profileNotice = $"Checking paired SSH at {_preferences.SshHost}…";
                try
                {
                    var response = await FrameSsh.ExecuteAsync(_preferences, "print('frame-ready')\n", CancellationToken.None);
                    if (response.Trim() != "frame-ready") throw new IOException("Unexpected Frame reply.");
                }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or ArgumentException)
                {
                    _profileNotice = $"Paired SSH at {_preferences.SshHost} failed. Wake the Frame and check Frame connection under Frame. The stream was left alone.";
                    return;
                }
                _profileNotice = "Confirm the Frame password on the PC.";
                var password = PromptDialog.Ask("Frame administrator password",
                    "AV1 temporarily mounts the verified Frame client and restarts SteamVR. The password is used once over trusted SSH and is not saved.", true);
                if (string.IsNullOrEmpty(password)) { _profileNotice = "Cancelled. No settings changed."; return; }
                try
                {
                    _profileNotice = "Restoring the previous session and starting AV1…";
                    if (before.Live) await EndAv1TrialAsync();
                    if (_controller.Current.IsArmed || _preferences.KeepH264) await DisarmAsync();
                    var legacy = await _codec.ReadStatusAsync();
                    if (legacy.Live) await _codec.CloseAsync();
                    for (var i = 0; i < 40 && !(await _codec.ReadStatusAsync()).CanStart; i++) await Task.Delay(150);
                    if (!(await _codec.ReadStatusAsync()).CanStart || _preferences.KeepH264)
                        throw new InvalidOperationException("The previous codec service did not release the stream.");
                    var probe = await _probe.GetSnapshotAsync();
                    if (probe.Installed && !probe.PairedCodecTrialPresent) await _probe.StopAsync();
                    // Save the pre-AV1 values before the supervisor applies its temporary policy.
                    // A later live change can differ from the supervisor's initial values.
                    _undo.Record(LiveBitrate.LiveAv1Values(next), temporaryCodec: true);
                    _av1Trial.Profile = next;
                    var result = await _av1Trial.StartAsync(_preferences, _paths, password);
                    if (result.ActiveCodec != "AV1" || !result.Live) throw new InvalidOperationException(result.Message);
                    _profileNotice = result.Message;
                }
                finally { password = ""; }
            }
            else
            {
                if (selected == StreamCodec.H264 && (!_setup.IsConfigured() || !await EnsureDriverAsync()))
                    throw new InvalidOperationException("Finish Frame setup and install the current driver for H.264.");
                if (view.EncoderChanged && WarnWithoutDriver()) return;
                if (before.Live) await EndAv1TrialAsync();
                EnsureNoAv1Trial();
                if (selected == StreamCodec.Hevc && _controller.Current.IsArmed) await DisarmAsync();
                // A simple return from AV1 has already restored the saved settings. Keep external edits.
                if (!before.Live || selected != StreamCodec.Hevc || next != view.Saved)
                    await ApplyLegacyProfileAsync(view);
            }
            _preferences.StoreProfile(selected, next);
            await _preferences.SaveAsync(AppData.SettingsPath);
            _pendingWidth = null; _editing = null; _draft = null;

            if (selected != StreamCodec.Av1) _profileNotice = "Settings saved.";
            await ReadCapAsync();
        }
        finally
        {
            _followAfter = Environment.TickCount64 + 10000;
            RefreshAv1Menu();
        }
    }

    private async Task ApplyLegacyProfileAsync(ProfileView view)
    {
        var profile = view.Profile;
        var previous = (_preferences.HookRateControl, _preferences.HookPreset, _preferences.HookVbvFrames,
            _preferences.HookMultiPass, _preferences.AutomaticBandwidth, _preferences.CodecTargetMbps);
        var switchToH264 = view.Selected == StreamCodec.H264 && !_controller.Current.IsArmed;
        try
        {
            (_preferences.HookRateControl, _preferences.HookPreset, _preferences.HookVbvFrames,
                _preferences.HookMultiPass, _preferences.AutomaticBandwidth, _preferences.CodecTargetMbps) =
                (profile.RateControl, profile.Preset, profile.VbvFrames, profile.MultiPass, profile.Automatic, profile.ManualMbps);
            WriteHevcOptions();
            if (switchToH264)
            {
                _undo.RecordWidth(StreamWidth.H264Limit, temporaryCodec: true);
                if (!await _controller.ArmAsync(AskPassword, ConfirmPatch)) throw new OperationCanceledException();
            }
            await _liveBitrate.ApplyPolicyAsync(profile);
            var targetChanged = view.Active != view.Selected || profile.Automatic != view.Saved.Automatic ||
                profile.ManualMbps != view.Saved.ManualMbps;
            if (!profile.Automatic && targetChanged)
                await _controller.ChangeTargetAsync(profile.ManualMbps, AskPassword, ConfirmPatch);
            else if (view.EncoderChanged && view.Selected == StreamCodec.Hevc && !profile.Automatic)
                await _controller.ApplyEncoderOptionsAsync();
            if (view.PendingWidth is int width)
            {
                if (width == 0) await _liveBitrate.AutomaticWidthAsync();
                else await ChangeWidthAsync(width, confirmed: true);
                await ReadHudWidthAsync();
            }
            if (!switchToH264 && view.EncoderChanged && view.Selected == StreamCodec.H264)
                await _controller.ApplyEncoderOptionsAsync();
            else if ((view.LinksChanged || view.PendingWidth == 0 ||
                (view.EncoderChanged && profile.Automatic && view.Selected == StreamCodec.Hevc)) &&
                OpenVrSettings.IsRunning && view.Active == view.Selected)
            {
                var stream = new FrameStreamControl(_preferences);
                if (await stream.StopAsync())
                {
                    try { await Task.Delay(FrameStreamControl.SettleTime); }
                    finally { await stream.StartAsync(); }
                }
            }
        }
        catch
        {
            (_preferences.HookRateControl, _preferences.HookPreset, _preferences.HookVbvFrames,
                _preferences.HookMultiPass, _preferences.AutomaticBandwidth, _preferences.CodecTargetMbps) = previous;
            WriteHevcOptions();
            _profileNotice = "Change interrupted. Check Steam Link before retrying.";
            throw;
        }
    }
}
