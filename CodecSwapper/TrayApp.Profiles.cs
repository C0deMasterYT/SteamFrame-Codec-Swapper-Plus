using SteamFrame.Core;

namespace CodecSwapper;

public sealed partial class TrayApp
{
    private Av1TrialSnapshot _av1Status = Av1TrialSnapshot.NotStarted;
    private ProfileWindow? _profileWindow;
    private StreamCodec? _editing;
    private StreamProfile? _draft;
    private string _profileNotice = "";
    private long _followAfter;
    private int? _driverLimit;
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
        var notice = blocked ? _av1Status.Message : _profileNotice;
        return new(ActiveCodec, selected, draft, saved, _busy || _av1Status.Busy,
            _av1Trial.UsesStock72 && _av1Trial.IsPackaged(out _), blocked, _driverLimit, notice, _hudWidth);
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
            "Manual controls still stop at 500 Mbps. AV1 stays at 480 Mbps and H.264 at 500 Mbps. " +
            "Actual rates depend on the encoder and link. An existing 500 Mbps override will be restored first. " +
            "The original driver backup is retained.", "Steam Link driver limits", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (state.IsPatched) await _patch.RestoreAsync();
        var result = await new BitratePatcher().ApplyAutoAsync(_paths.Driver);
        _driverLimit = result.InstalledCapMbps;
        if (_driverLimit != 1000 || !result.CanRestore) throw new InvalidOperationException(result.Message);
        Balloon("Steam Link driver limits", result.Message, ToolTipIcon.Info);
    }

    private async Task RefreshStreamAsync()
    {
        if (_busy || _reading) return;
        _reading = true;
        try
        {
            var av1 = _av1Trial.ReadStatus();
            if (av1.Live || av1.Orphaned || av1.Stale) return;
            if (_av1Status.Live) _profileNotice = av1.Message;
            if (Environment.TickCount64 >= _followAfter && LiveBitrate.ReadAutomatic(_paths.Config) is bool automatic &&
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
        if (_profileWindow is null || _profileWindow.IsDisposed)
            _profileWindow = new ProfileWindow(ProfileView, ProfileAction);
        _profileWindow.Show();
        _profileWindow.Activate();
        _ = ReadCapAsync();
    }

    private void Edit(StreamCodec codec, StreamProfile profile)
    {
        _editing = codec;
        _draft = profile;
        _profileNotice = "";
    }

    private void ProfileAction(string key, int value)
    {
        if (_busy || _exiting) return;
        var view = ProfileView();
        if (key == "discard")
        {
            _editing = null; _draft = null; _profileNotice = "";
            return;
        }
        if (key == "later")
        {
            _profileNotice = "Pending. Choose Apply or Restart when you are ready.";
            _profileWindow?.Hide();
            _rateMenu.Text = "Pending stream changes…";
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
        if (key == "width" && view.Selected != StreamCodec.Av1)
        {
            _ = RunAsync(() => ChangeWidthAsync(StreamWidth.Snapped(value)));
            return;
        }
        var next = ProfilePanel.Change(view, key, value);
        if (next.Valid && next != view.Profile) Edit(view.Selected, next);
    }

    private async Task ApplyProfileAsync(ProfileView view)
    {
        var next = view.Profile;
        var selected = view.Selected;
        var before = _av1Trial.ReadStatus();
        if (before.Orphaned || before.Stale || before.Busy || before.Live != (view.Active == StreamCodec.Av1))
            throw new InvalidOperationException("The codec session changed. Check its status and try again. " + before.Message);
        if (_controller.Current.State is TrayState.Arming or TrayState.Disarming || _reading)
            throw new InvalidOperationException("The codec service is updating. Try again in a moment.");
        if (!next.Valid || view.Active != ActiveCodec) throw new InvalidOperationException("The selected stream changed. Review the settings.");
        _profileNotice = "Applying settings…";
        _latest = null;
        try
        {
            if (selected == StreamCodec.Av1)
            {
                if (!_av1Trial.IsPackaged(out var why)) throw new InvalidOperationException(why);
                if (!_av1Trial.UsesStock72 || !_setup.IsConfigured() || _preferences.SshHost != "10.35.78.1")
                    throw new InvalidOperationException("AV1 requires the stock 7.2 package and trusted dongle SSH setup at 10.35.78.1.");
                if (_driver.Inspect() == SteamVrDriverState.Outdated)
                    throw new InvalidOperationException("Close SteamVR and update the Codec Swapper driver before starting AV1.");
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
                await ApplyLegacyProfileAsync(view);
            }
            _preferences.StoreProfile(selected, next);
            await _preferences.SaveAsync(AppData.SettingsPath);
            _editing = null; _draft = null;
            _rateMenu.Text = "Stream and encoder settings…";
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
                if (!await _controller.ArmAsync(AskPassword, ConfirmPatch)) throw new OperationCanceledException();
            }
            await _liveBitrate.ApplyPolicyAsync(profile);
            if (!profile.Automatic)
                await _controller.ChangeTargetAsync(profile.ManualMbps, AskPassword, ConfirmPatch);
            if (!switchToH264 && view.EncoderChanged && view.Selected == StreamCodec.H264)
                await _controller.ApplyEncoderOptionsAsync();
            else if (view.LinksChanged && OpenVrSettings.IsRunning && view.Active == view.Selected)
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
