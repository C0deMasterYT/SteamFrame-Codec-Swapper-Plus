using System.Diagnostics;
using Microsoft.Win32;
using SteamFrame.Core;

namespace CodecSwapper;

/// <summary>The desktop application and shared dashboard controller. All state lives in <see cref="TrayController"/>.</summary>
public sealed partial class TrayApp : ApplicationContext
{
    private readonly FramePreferences _preferences = LoadPreferences();
    private readonly SteamPaths _paths = SteamPaths.Current;
    private readonly CodecController _codec;
    private readonly Av1TrialController _av1Trial = new(AppData.Root);
    private readonly TrayController _controller;
    private readonly IDriverPatch _patch;
    private readonly LiveBitrate _liveBitrate;
    private readonly EncoderProbe _probe = new();
    private readonly StatsService _statsService;
    private readonly StatsForm _stats;
    private readonly ToolStripMenuItem _record = new("Record stream log");
    private readonly ToolStripMenuItem _resetCounters = new("Reset dropped-frame counters");
    private HealthReader? _healthReader;
    private readonly System.Windows.Forms.Timer _activationTimer = new() { Interval = 400 };
    private readonly EventWaitHandle _activation = new(false, EventResetMode.AutoReset, Program.ActivationEvent);
    private string _desktopNotice = "";
    private string _streamStatus = "";
    private DashboardWatch _dashboardWatch = null!;
    private int _dashboardWatchBusy;

    /// <summary>The watch lists processes and reads logs, so it runs off the UI thread; a tick that is still running makes the next one skip.</summary>
    private void TickDashboardWatch()
    {
        if (Interlocked.Exchange(ref _dashboardWatchBusy, 1) == 1) return;
        _ = Task.Run(() => { try { _dashboardWatch.Tick(); } finally { Volatile.Write(ref _dashboardWatchBusy, 0); } });
    }
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 2000 };
    private readonly ToolStripMenuItem _av1TrialMenu = new("AV1");
    private readonly ToolStripMenuItem _stopAv1Trial = new("Restore HEVC…");
    private readonly ToolStripMenuItem _installSlider = new("Set Steam Link slider to 500 Mbps…");
    private readonly ToolStripMenuItem _restoreSlider = new("Restore Steam Link slider…");
    private readonly ToolStripMenuItem _highCap = new("Install 1,000 Mbps driver ceiling…");
    private readonly ToolStripMenuItem _statsItem = new("Stream monitor");
    private readonly ToolStripMenuItem _benchmarkItem = new("Bitrate benchmark…");
    private readonly ToolStripMenuItem _startup = new("Start with Windows");
    private readonly ToolStripMenuItem _password = new("Frame password");
    private readonly ToolStripMenuItem _setPassword = new("Set or change…");
    private readonly ToolStripMenuItem _forgetPassword = new("Forget Frame password");
    private readonly ToolStripMenuItem _patchMenu = new("Steam Link driver limits");
    private readonly ToolStripMenuItem _patchState = new() { Enabled = false };
    private readonly ToolStripMenuItem _driverDetails = new("Driver details…");
    private readonly ToolStripMenuItem _installPatch = new("Install 500 Mbps driver ceiling");
    private readonly ToolStripMenuItem _removePatch = new("Restore original driver");
    private readonly ToolStripMenuItem _admin = new("Restart as administrator");
    private readonly ToolStripMenuItem _driverMenu = new("SteamVR driver");
    private readonly SteamVrDriver _driver;
    private readonly SetupCheck _setup;
    private bool _busy, _exiting;

    public TrayApp(bool autostart)
    {
        SteamFrame.Core.AdaptivePatchScanner.LayoutLearned += TrayLog;
        _av1Status = _av1Trial.ReadStatus();
        // An active or unresolved AV1 mount owns temporary host settings. Never adopt those as HEVC defaults.
        if (!_av1Status.Live && !_av1Status.Orphaned && !_av1Status.Stale)
            LiveBitrate.SeedProfiles(_preferences, _paths, firstLaunch: !File.Exists(AppData.SettingsPath));
        _preferences.HevcProfile ??= _preferences.Profile(StreamCodec.Hevc);
        _preferences.H264Profile ??= _preferences.Profile(StreamCodec.H264);
        _av1Trial.Profile = _preferences.Profile(StreamCodec.Av1);
        _codec = new CodecController(sessionDirectory: AppData.SessionDirectory, steamPaths: _paths);
        _patch = new DriverPatch(new BitratePatcher(), _paths.Driver);
        _liveBitrate = new LiveBitrate(_paths);
        _driver = SteamVrDriver.ForThisPc(_paths);
        // A driver left over from an older build must never meet a newer tray (the two would disagree about the hook): bring it up to date while SteamVR is closed.
        var driverBehind = false;
        try
        {
            if (!_av1Status.Live && !_av1Status.Orphaned && !_av1Status.Stale && _driver.Inspect() == SteamVrDriverState.Outdated)
            {
                if (OpenVrSettings.IsRunning) driverBehind = true;   // SteamVR has the old DLL open; it can only be replaced once SteamVR is closed
                else _driver.Install();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { /* the SteamVR driver menu still offers it */ }
        _controller = new TrayController(new CodecServiceAdapter(_codec), new CredentialVault(new FrameCredentialStore()), _patch, _preferences, () => _preferences.SaveAsync(AppData.SettingsPath), _liveBitrate, () => _driver.Inspect() == SteamVrDriverState.Installed);
        _controller.Log = TrayLog;
        _setup = new SetupCheck(new ProcessRunner(), _preferences, () => _preferences.SaveAsync(AppData.SettingsPath), new CredentialVault(new FrameCredentialStore()), SetupEnvironment.ForThisPc(_paths, Path.Combine(AppContext.BaseDirectory, "CodecLab")), _patch);
        _statsService = new StatsService(new StatsSampler(ReadStreamOutputAsync, () => _probe.StartAsync(), health: (_healthReader = new HealthReader(_paths, AppData.DiagnosticsDirectory)).ReadAsync, monitorAllowed: () => !_busy && !_controller.Current.IsArmed && !_av1Trial.ReadStatus().Live && !_av1Trial.ReadStatus().Orphaned, timing: now => EncodeTiming.Read(AppData.EncodeTimingPath, now)), () => _controller.Current);
        _stats = new StatsForm(_statsService);
        CreateMainWindow();
        SystemEvents.SessionEnding += OnSessionEnding;
        _controller.Changed += Render;
        Render(_controller.Current);
        _dashboardWatch = new DashboardWatch(Path.Combine(AppData.Root, "dashboard-watch.log"), _paths.SteamVrRoot, _paths.SteamRoot, () => _controller.Current.State.ToString(), expression => new FrameStreamControl(_preferences).EvaluateAsync(expression));
        _controller.Changed += NoteSwitchForDashboardHeal;
        _poll.Tick += async (_, _) => { TickDashboardWatch(); try { await RefreshStreamAsync(); } catch (Exception) { /* the next poll retries */ } RefreshAv1Menu(); };
        _poll.Start();
        _activationTimer.Tick += (_, _) => { if (_activation.WaitOne(0) && !_exiting) ShowProfiles(); };
        _activationTimer.Start();
        StartHud();
        _profileWindow!.Show();
        if (autostart) _profileWindow.WindowState = FormWindowState.Minimized;
        if (driverBehind)
            Balloon("SteamVR driver is out of date", "SteamVR is running with an older codec driver than this app. Close SteamVR, then use Drivers > SteamVR driver > Install, or codec changes may fail.", ToolTipIcon.Warning);
        _ = StartAsync(autostart);
    }

    private static FramePreferences LoadPreferences()
    {
        var preferences = FramePreferences.Load(AppData.SettingsPath);
        // The tray keeps its pinned host key with its own files, never in the full app's folder.
        if (string.IsNullOrWhiteSpace(preferences.SshKnownHosts) || !AppData.IsInside(preferences.SshKnownHosts)) preferences.SshKnownHosts = AppData.KnownHosts;
        return preferences;
    }

    private async Task StartAsync(bool autostart)
    {
        var av1 = _av1Trial.ReadStatus();
        if (av1.Live || av1.Orphaned || av1.Stale) { RefreshAv1Menu(); return; }
        try { await _controller.StartAsync(); }
        catch (Exception error) { Balloon("SteamFrame Codec Swapper", error.Message, ToolTipIcon.Error); }
        if (_exiting || _profileWindow is not { IsDisposed: false } window) return;
        if (!_setup.IsConfigured() || !_setup.HasLocalPrerequisites)
        {
            window.ShowSetupPage();
            if (!autostart && !SetupBusy && !SessionBlocked)
                window.BeginInvoke(new Action(async () =>
                {
                    if (!_exiting && !SetupBusy && _setupPage.Visible && !SessionBlocked) await RunPairingAsync();
                }));
        }
    }

    private MenuStrip BuildMenu()
    {
        var menu = new MenuStrip();
        _av1TrialMenu.Click += async (_, _) =>
        {
            if (_av1Trial.UsesStock72) ShowProfiles(StreamCodec.Av1);
            else await RunAsync(StartLegacyAv1Async);
        };
        _stopAv1Trial.Click += async (_, _) =>
        {
            if (!_av1Status.Stale) { ShowProfiles(StreamCodec.Hevc); return; }
            if (MessageBox.Show("The AV1 heartbeat is stale. Request a supervised restore and restart SteamVR?",
                "Restore HEVC", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                await RunAsync(EndAv1TrialAsync);
        };
        _installSlider.Click += async (_, _) => await RunAsync(() => ChangeLinkSliderAsync(false));
        _restoreSlider.Click += async (_, _) => await RunAsync(() => ChangeLinkSliderAsync(true));
        _highCap.Click += async (_, _) => await RunAsync(InstallAutoCeilingAsync);
        _statsItem.Click += (_, _) => ToggleStats();
        _benchmarkItem.Click += (_, _) => ShowBenchmark();
        _record.Click += (_, _) => ToggleRecording();
        _resetCounters.Click += (_, _) => _healthReader?.ResetCounters();
        _startup.Click += (_, _) => { try { StartupRegistration.Set(!StartupRegistration.IsEnabled); } catch (Exception error) { Balloon("Start with Windows", error.Message, ToolTipIcon.Error); } };
        _setPassword.Click += async (_, _) => await RunAsync(SetPasswordAsync);
        _forgetPassword.Click += async (_, _) => await RunAsync(() =>
        {
            _controller.ForgetPassword();
            _lastConnectionCheck = "";
            return Task.CompletedTask;
        });
        _password.DropDownItems.AddRange([_setPassword, _forgetPassword]);
        _installPatch.Click += async (_, _) => await RunAsync(() => PatchAsync(install: true));
        _removePatch.Click += async (_, _) => await RunAsync(() => PatchAsync(install: false));
        _admin.Click += async (_, _) => { if (!_busy && !_exiting && !_av1Status.Live && !_av1Status.Orphaned && !_av1Status.Stale && Elevation.RestartElevated()) await ExitAsync(); };
        _driverDetails.Click += async (_, _) => await RunAsync(ShowDriverDetailsAsync);
        _patchMenu.DropDownItems.AddRange([_patchState, _driverDetails, new ToolStripSeparator(), _installPatch, _highCap, _removePatch,
            new ToolStripSeparator(), _installSlider, _restoreSlider]);
        _patchMenu.DropDownOpening += async (_, _) =>
        {
            _installSlider.Enabled = _restoreSlider.Enabled = false;
            await RefreshPatchMenuAsync();
            try
            {
                var slider = await ReadSliderStatusAsync();
                var editable = !SetupBusy && !SessionBlocked && !OpenVrSettings.IsRunning;
                _installSlider.Enabled = editable && slider.Install;
                _restoreSlider.Enabled = editable && slider.Restore;
                _installSlider.ToolTipText = _restoreSlider.ToolTipText = OpenVrSettings.IsRunning
                    ? "Close SteamVR to change the built-in controls." : slider.Message;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { _installSlider.ToolTipText = _restoreSlider.ToolTipText = error.Message; }
        };
        BuildDriverMenu();
        var hudMenu = BuildHudMenu();
        var setup = new ToolStripMenuItem("Frame connection…");
        setup.Click += async (_, _) => await RunPairingAsync();
        var openLogs = new ToolStripMenuItem("Open logs folder");
        openLogs.Click += (_, _) => { try { Directory.CreateDirectory(AppData.LogsDirectory); Process.Start(new ProcessStartInfo(AppData.LogsDirectory) { UseShellExecute = true }); } catch (Exception) { } };
        var folder = new ToolStripMenuItem("Open supervisor files");
        folder.Click += (_, _) => { try { Directory.CreateDirectory(_codec.SessionDirectory); Process.Start(new ProcessStartInfo(_codec.SessionDirectory) { UseShellExecute = true }); } catch (Exception) { } };
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += async (_, _) => await ExitAsync();
        var av1Files = new ToolStripMenuItem("Open AV1 session files");
        av1Files.Click += (_, _) => { try { var path = Path.Combine(AppData.Root, "AV1TrialSession"); Directory.CreateDirectory(path); Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception e) { Balloon("Session files", e.Message, ToolTipIcon.Warning); } };
        var app = new ToolStripMenuItem("App");
        app.DropDownItems.AddRange([_startup, _admin, new ToolStripSeparator(), exit]);
        app.DropDownOpening += (_, _) =>
        {
            _startup.Checked = StartupRegistration.IsEnabled;
            _admin.Visible = !Elevation.IsElevated;
            _admin.Enabled = !_busy && !_exiting && !_av1Status.Live && !_av1Status.Orphaned && !_av1Status.Stale;
        };
        var frame = new ToolStripMenuItem("Frame");
        frame.DropDownItems.AddRange([setup, _password, _stopAv1Trial, _av1TrialMenu]);
        frame.DropDownOpening += (_, _) =>
        {
            RefreshAv1Menu();
            setup.Enabled = !_busy && !_exiting && !_av1Status.Live && !_av1Status.Stale;
            _password.Enabled = !_busy && !_exiting && !_av1Status.Live && !_av1Status.Stale && !_av1Status.Orphaned;
            _forgetPassword.Enabled = _controller.HasPassword;
        };
        var monitor = new ToolStripMenuItem("Monitoring");
        monitor.DropDownItems.AddRange([_statsItem, _benchmarkItem, _record, _resetCounters]);
        monitor.DropDownOpening += (_, _) =>
        {
            RefreshAv1Menu();
            _statsItem.Checked = _stats.Visible;
            _record.Checked = _statsService.Recording;
        };
        var drivers = new ToolStripMenuItem("Drivers");
        drivers.DropDownItems.AddRange([_patchMenu, _driverMenu]);
        drivers.DropDownOpening += (_, _) => RefreshAv1Menu();
        var logs = new ToolStripMenuItem("Logs");
        logs.DropDownItems.AddRange([openLogs, folder, av1Files]);
        menu.Items.AddRange([app, frame, drivers, monitor, hudMenu, logs]);
        return menu;
    }

    private void CreateMainWindow()
    {
        _profileWindow = new ProfileWindow(ProfileView, ProfileAction, BuildMenu(), BuildSetupPage(), () => _exiting ? "Restoring codec settings before closing…" : string.Join("  |  ", new[] { _streamStatus, _desktopNotice }.Where(x => x.Length > 0)));
        _profileWindow.FormClosing += async (_, e) =>
        {
            if (e.CloseReason == CloseReason.WindowsShutDown) { try { _controller.RequestCloseNoWait(); } catch (Exception) { } _av1Trial.RequestCloseNoWait(); return; }
            if (_exiting) { e.Cancel = true; return; }
            e.Cancel = true;
            if (_busy) { Balloon("Please wait", "Finish the current operation before exiting.", ToolTipIcon.Warning); return; }
            await ExitAsync();
        };
    }

    /// <summary>Registers the hook as a SteamVR driver: loaded at every SteamVR start, streaming HEVC until H.264 is chosen.</summary>
    private void BuildDriverMenu()
    {
        var state = new ToolStripMenuItem { Enabled = false };
        var install = new ToolStripMenuItem("Install (or update)");
        var remove = new ToolStripMenuItem("Remove");
        void Refresh()
        {
            var current = _driver.Inspect();
            state.Text = current switch { SteamVrDriverState.Installed => "Installed: loads with SteamVR", SteamVrDriverState.Outdated => "Installed, but not this app's version", _ => "Not installed" };
            var actions = DriverActions.For(current, _driver.PackageAvailable, null, OpenVrSettings.IsRunning, SessionBlocked, SetupBusy);
            install.Enabled = actions.Install;
            remove.Enabled = actions.Remove;
        }
        install.Click += async (_, _) => await RunDriverChangeAsync(true);
        remove.Click += async (_, _) => await RunDriverChangeAsync(false);
        _driverMenu.DropDownOpening += (_, _) => Refresh();
        _driverMenu.DropDownItems.AddRange([state, new ToolStripSeparator(), install, remove]);
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        // Windows is signing out or shutting down: ask both isolated supervisors to restore without blocking shutdown.
        try { _controller.RequestCloseNoWait(); } catch (Exception) { }
        _av1Trial.RequestCloseNoWait();
    }

    private async Task ChangeTargetAsync(int mbps)
    {
        var profile = CurrentProfile with { ManualMbps = mbps, Automatic = false };
        if (ActiveCodec == StreamCodec.Av1 || CurrentProfile.Automatic)
        {
            ShowProfiles(ActiveCodec, profile);
            return;
        }
        EnsureNoAv1Trial();
        await _controller.ChangeTargetAsync(mbps, AskPassword, ConfirmPatch);
        _preferences.StoreProfile(ActiveCodec, profile);
        await _preferences.SaveAsync(AppData.SettingsPath);
        await WarnAboveStockCeilingAsync(mbps);
    }

    private async Task ChangeWidthAsync(int width, bool confirmed = false)
    {
        EnsureNoAv1Trial();
        try
        {
            // A resize makes the Frame's decoder resize in place, and while another program encodes on the Frame (a screen recorder) its recovery from a
            // glitch can fail and lose the stream. Then the stream restarts around the change, so the decoder starts fresh at the new size.
            IReadOnlyList<string>? encoding = null;
            if (OpenVrSettings.IsRunning && await StreamWidth.ChangesStreamAsync(_paths, width))
            {
                if (!confirmed)
                {
                    ShowProfiles(ActiveCodec);
                    _pendingWidth = ActiveCodec == StreamCodec.H264 ? Math.Min(width, StreamWidth.H264Limit) : width;
                    _profileNotice = "Width change pending. Steam Link may need to restart the stream.";
                    return;
                }
                encoding = await new FrameStreamControl(_preferences).ChangeWithRestartAsync(() => StreamWidth.ApplyAsync(_paths, width));
            }
            if (encoding is null) await StreamWidth.ApplyAsync(_paths, width);
            else
            {
                TrayLog("Width " + width + ": the stream was restarted around the change because " + string.Join(", ", encoding) + " has the Frame's video encoder open");
                Balloon("Stream width", string.Join(", ", encoding) + " is using the Frame's video encoder, so the stream restarted to change the width safely.", ToolTipIcon.Info);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        { if (confirmed) throw; Balloon("Stream width not changed", error.Message, ToolTipIcon.Warning); }
    }

    /// <summary>SteamVR accepts bitrates up to 350 Mbps, but its unpatched driver streams at most 232: the setting changes and the user is told it will not show yet.</summary>
    private async Task WarnAboveStockCeilingAsync(int mbps)
    {
        if (mbps <= TrayController.StockCeilingMbps) return;
        BitratePatchStatus state;
        try { state = await _patch.InspectAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return; }
        if (state.IsPatched || !state.IsSupported) return;
        Balloon("Bitrate above " + TrayController.StockCeilingMbps + " Mbps", $"{mbps} Mbps is set, but SteamVR's unpatched driver streams at most {TrayController.StockCeilingMbps} Mbps. Close SteamVR, then use the Drivers > Steam Link driver limits > Install.", ToolTipIcon.Warning);
    }

    /// <summary>Rate control, preset and VBV reach the encoder only through the SteamVR driver; without it a change does nothing, so say so (on the HUD too). True when it did.</summary>
    private bool WarnWithoutDriver()
    {
        if (_driver.Inspect() == SteamVrDriverState.Installed) return false;
        Balloon("Encoder settings", "Encoder settings only work through the SteamVR driver, which is not installed (or not this version), so they have no effect yet. Close SteamVR, then use the Drivers > SteamVR driver > Install.", ToolTipIcon.Warning);
        return true;
    }


    private void EnsureNoAv1Trial()
    {
        var status = _av1Trial.ReadStatus();
        if (status.Live || status.Orphaned || status.Stale)
            throw new InvalidOperationException("Restore HEVC before changing this setting. " + status.Message);
    }

    private void RefreshAv1Menu()
    {
        var status = _av1Trial.ReadStatus();
        _av1Status = status;
        var blocked = status.Stale || status.Orphaned || status.Busy;
        var conflict = blocked || status.Live;
        _stopAv1Trial.Visible = status.Live;
        _stopAv1Trial.Enabled = status.Live && (!status.Busy || status.Stale) && !_busy;
        _av1TrialMenu.Visible = !_av1Trial.UsesStock72 && _av1Trial.IsPackaged(out _);
        _av1TrialMenu.Enabled = !conflict && !_busy;
        _av1TrialMenu.Text = "Legacy AV1 trial…";
        // Keep diagnostics and Frame connection reachable during recovery. Mutation is gated separately.
        _driverMenu.Enabled = !conflict && !_busy;
        _patchMenu.Enabled = true;
        _benchmarkItem.Enabled = !conflict && !_busy && !CurrentProfile.Automatic;
        UpdateSetupButtons();
        _streamStatus = conflict ? (status.Live ? $"AV1 • {status.State} • {status.TargetMbps} Mbps max" : "AV1 recovery needs inspection") : _controller.Current.Message;
    }

    // Explicit legacy packages keep their fixed, separately confirmed trial.
    private async Task StartLegacyAv1Async()
    {
        EnsureNoAv1Trial();
        if (_av1Trial.UsesStock72) throw new InvalidOperationException("Open Stream and encoder settings for stock 7.2.");
        if (!_av1Trial.IsPackaged(out var reason)) throw new InvalidOperationException(reason);
        if (!_setup.IsConfigured() || _preferences.SshHost != "10.35.78.1")
            throw new InvalidOperationException("Complete trusted Frame setup over the dongle at 10.35.78.1 first.");
        if (_controller.Current.IsArmed || _preferences.KeepH264 || (await _codec.ReadStatusAsync()).Live)
            throw new InvalidOperationException("Close the previous codec session before starting a legacy trial.");
        if (_driver.Inspect() == SteamVrDriverState.Outdated)
            throw new InvalidOperationException("Close SteamVR and update the Codec Swapper driver first.");
        if (MessageBox.Show("Restart SteamVR for the legacy 8-bit AV1 trial at 100 Mbps and 120 Hz? " +
            "This can close your game. It temporarily loads the matching decoder module and Frame client over the dongle.",
            "Legacy AV1 trial", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var password = PromptDialog.Ask("Frame administrator password", "The password is used once over trusted SSH.", true);
        if (string.IsNullOrEmpty(password)) return;
        try
        {
            var probe = await _probe.GetSnapshotAsync();
            if (probe.Installed && !probe.PairedCodecTrialPresent) await _probe.StopAsync();
            var result = await _av1Trial.StartAsync(_preferences, _paths, password);
            Balloon("Legacy AV1", result.Message, ToolTipIcon.Info);
        }
        finally { password = ""; RefreshAv1Menu(); }
    }

    private async Task EndAv1TrialAsync()
    {
        var status = _av1Trial.ReadStatus();
        if (!status.Live)
        {
            if (status.Orphaned || status.Stale) throw new InvalidOperationException(status.Message);
            return;
        }
        var closed = await _av1Trial.CloseAsync();
        if (closed.State != "closed") throw new InvalidOperationException(closed.Message);
        Balloon("AV1 session ended", "Stock HEVC decoder, Frame client and the saved stream settings have been restored.", ToolTipIcon.Info);
        TrayLog("AV1 trial closed: " + closed.Message);
        RefreshAv1Menu();
    }

    private static Task<string?> AskPassword() =>
        Task.FromResult(PromptDialog.Ask("Frame password", "Enter the Frame user password. It is kept in Windows Credential Manager (encrypted for this Windows account) so H.264 can come back after SteamVR or the PC restarts, and is stored only once the Frame accepts it.", true));

    private void ShowSetup()
    {
        ShowProfiles();
        _profileWindow?.ShowSetupPage();
        using var dialog = new SetupForm(_setup, _preferences);
        dialog.ShowDialog(_profileWindow);
        _lastConnectionCheck = dialog.LastResult;
    }

    private async Task ArmAsync()
    {
        EnsureNoAv1Trial();
        TrayLog("Arm requested");
        if (!_setup.IsConfigured()) { ShowSetup(); Balloon("Setup needed", "Finish the connection check, then choose H.264.", ToolTipIcon.Warning); return; }
        if (!await EnsureDriverAsync()) return;
        await _controller.ArmAsync(AskPassword, ConfirmPatch);
        if (_controller.Current.State is TrayState.Armed or TrayState.Waiting) await WarnAboveStockCeilingAsync(_controller.TargetMbps);
    }

    /// <summary>H.264 works through the SteamVR driver. Missing or out of date: offer to install it, or say what to do if SteamVR is holding the old one.</summary>
    private Task<bool> EnsureDriverAsync()
    {
        if (_driver.Inspect() == SteamVrDriverState.Installed) return Task.FromResult(true);
        if (!_driver.PackageAvailable) { Balloon("SteamVR driver", "This build does not include the SteamVR driver, which H.264 needs.", ToolTipIcon.Error); return Task.FromResult(false); }
        if (OpenVrSettings.IsRunning)
        {
            // Nothing can be installed while SteamVR has the driver open, and a dialog on the desktop is invisible in the headset: say it on both.
            Balloon("H.264 needs the SteamVR driver", "Close SteamVR, then choose H.264 again (or Drivers > SteamVR driver > Install).", ToolTipIcon.Warning);
            return Task.FromResult(false);
        }
        var answer = MessageBox.Show("H.264 needs the CodecSwapper SteamVR driver, which is " + (_driver.IsRegistered() ? "not this app's version." : "not installed.") +
            " It is a small driver SteamVR loads at start to carry the H.264 encoder; it can be removed from Drivers at any time.\n\nInstall it now?",
            "SteamVR driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, 0);
        if (answer != DialogResult.Yes) return Task.FromResult(false);
        try { _driver.Install(); return Task.FromResult(true); }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        { Balloon("SteamVR driver", error.Message, ToolTipIcon.Error); return Task.FromResult(false); }
    }

    private Task<bool> ConfirmPatch(BitratePatchStatus status)
    {
        if (status.VrServerRunning)
        {
            // The patch edits a file SteamVR has open, and a dialog on the desktop is invisible in the headset: say it on both.
            Balloon("Bitrate limit patch needed", $"Above {TrayController.PatchFreeMaxMbps} Mbps needs the bitrate patch. Close SteamVR, then use the Drivers > Steam Link driver limits > Install.", ToolTipIcon.Warning);
            return Task.FromResult(false);
        }
        var answer = MessageBox.Show($"Bitrates above {TrayController.PatchFreeMaxMbps} Mbps need a small patch to SteamVR's Steam Link driver (driver_vrlink.dll). A verified backup of the original is kept and the patch can be removed from Drivers.\n\n" +
            (status.CapsOnly ? "This SteamVR version is only partly recognised: only the bitrate limits will be raised. H.264 is the safer choice; stock HEVC may not hold high bitrates.\n\n" : "") +
            "Install the patch now?",
            "Bitrate limit patch", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, 0);
        return Task.FromResult(answer == DialogResult.Yes);
    }

    private async Task DisarmAsync()
    {
        EnsureNoAv1Trial();
        TrayLog("Disarm requested");
        await _controller.DisarmAsync(
            () => Task.FromResult(PromptDialog.Ask("Frame password", "The Frame password is needed to restore SteamVR's stock settings.", true)));
    }

    /// <summary>Who asked for a codec change, so a switch that goes back by itself can be traced.</summary>
    private TrayState _healLastState = TrayState.Disarmed;
    private CancellationTokenSource? _heal;

    /// <summary>A second after a codec switch finishes, checks that the Frame's dashboard still has the PC's windows and says so when it does not.</summary>
    private void NoteSwitchForDashboardHeal(TraySnapshot snapshot)
    {
        var was = _healLastState;
        _healLastState = snapshot.State;
        if (snapshot.State is TrayState.Arming or TrayState.Disarming) { _heal?.Cancel(); return; }
        // Any busy state that settles counts: a switch back to H.264 pressed while the switch to HEVC is still finishing goes Disarming -> Armed without an Arming in between,
        // and the check was skipped for exactly those (the windows stayed missing after 2 of 3 quick switches).
        var finished = was is TrayState.Arming or TrayState.Disarming && snapshot.State is TrayState.Armed or TrayState.Disarmed;
        if (!finished || !_preferences.HealDashboard) return;
        _heal?.Cancel();
        var source = _heal = new CancellationTokenSource();
        var frame = new FrameStreamControl(_preferences);
        var ui = SynchronizationContext.Current ?? new SynchronizationContext();
        var heal = new DashboardHeal(expression => frame.EvaluateAsync(expression), RunNudgeAsync, () => ui.Post(_ => Balloon("Dashboard windows missing", "The Frame's dashboard has no desktop or Steam window. Press + in the dashboard and add any window to bring them back.", ToolTipIcon.Warning), null), _dashboardWatch.Note);
        _ = Task.Run(async () =>
        {
            try { await heal.RunAsync(source.Token); }
            catch (OperationCanceledException) { /* another switch started */ }
            catch (Exception error) when (error is not OutOfMemoryException) { _dashboardWatch.Note("HEAL failed: " + error.Message); }
        });
    }

    /// <summary>Runs the short helper process that does what the dashboard's + does; returns its exit code (-1 when it could not be started or hung).</summary>
    private static async Task<int> RunNudgeAsync()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, DashboardNudge.Argument) { UseShellExecute = false, CreateNoWindow = true });
            if (process is null) return -1;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { process.Kill(); } catch (InvalidOperationException) { } return -1; }
            return process.ExitCode;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return -1; }
    }

    private static void TrayLog(string what)
    {
        try
        {
            var callers = string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(2).Take(6).Select(f => f.GetMethod()?.Name ?? "?"));
            Directory.CreateDirectory(AppData.Root);
            File.AppendAllText(Path.Combine(AppData.Root, "tray.log"), DateTime.Now.ToString("HH:mm:ss.fff ") + what + " (" + callers + ")" + Environment.NewLine);
        }
        catch (IOException) { /* diagnostics only */ }
    }

    private async Task SetPasswordAsync()
    {
        var text = PromptDialog.Ask("Frame password", "Enter the Frame user password to store in Windows Credential Manager.", true);
        if (string.IsNullOrEmpty(text)) return;
        _controller.SavePassword(text);
        _lastConnectionCheck = "";
    }

    private async Task<string> RunLinkSliderAsync(bool? restore)
    {
        if (restore.HasValue)
        {
            EnsureNoAv1Trial();
            if (OpenVrSettings.IsRunning) throw new InvalidOperationException("Close SteamVR first.");
        }
        string lab = Path.Combine(AppContext.BaseDirectory, "CodecLab");
        string python = Path.Combine(lab, "runtime", "python.exe");
        string helper = Path.Combine(lab, "link_slider.py");
        if (!File.Exists(python) || !File.Exists(helper))
            throw new InvalidOperationException("Missing the Steam Link slider helper. Rebuild the full Codec Swapper package.");
        var result = await new ProcessRunner().RunAsync(python,
            ["-I", "-B", helper, restore switch { null => "status", true => "restore", false => "install" }, _paths.SteamVrRoot], null,
            TimeSpan.FromSeconds(30), CancellationToken.None);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error)
                ? "Could not verify the Steam Link slider." : result.Error.Trim());
        return result.Output.Trim();
    }

    private async Task ChangeLinkSliderAsync(bool restore)
    {
        var action = restore ? "Restore the original Steam Link slider from its matching backup?" :
            "Set the built-in Steam Link target slider to 25–500 Mbps? A verified backup will be kept. Wildcard menus may also show the original slider.";
        if (MessageBox.Show(action + " This leaves Auto and the installed driver ceiling unchanged.",
            "Steam Link target bitrate", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var message = await RunLinkSliderAsync(restore);
        TrayLog(message);
        Balloon("Steam Link target bitrate", message, ToolTipIcon.Info);
    }

    private async Task ShowDriverDetailsAsync()
    {
        string report;
        try
        {
            var status = await _patch.InspectAsync();
            report = status.LimitStatus + "\n" + status.Message + "\n\n" + status.Details;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            report = $"Steam Link driver inspection failed.\n{_paths.Driver}\n{error.Message}";
        }
        using var dialog = new Form
        {
            Text = "Steam Link driver details", StartPosition = FormStartPosition.CenterScreen,
            MinimumSize = new Size(440, 320), ClientSize = new Size(740, 460), MinimizeBox = false,
            Padding = new Padding(12), AutoScaleMode = AutoScaleMode.Dpi
        };
        var details = new TextBox
        {
            Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
            Text = report.ReplaceLineEndings(), WordWrap = true, BackColor = SystemColors.Window
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
            Padding = new Padding(0, 8, 0, 0)
        };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        var copy = new Button { Text = "Copy driver details", AutoSize = true };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(details.Text); copy.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                details.Focus();
                details.SelectAll();
                copy.Text = "Press Ctrl+C to copy";
            }
        };
        actions.Controls.Add(close);
        actions.Controls.Add(copy);
        dialog.Controls.Add(details);
        dialog.Controls.Add(actions);
        dialog.CancelButton = close;
        dialog.ShowDialog();
    }

    private async Task RefreshPatchMenuAsync()
    {
        _patchState.Text = "Checking Steam Link driver…";
        _installPatch.Enabled = _removePatch.Enabled = _highCap.Enabled = false;
        try
        {
            var state = await _patch.InspectAsync();
            _driverLimit = state.InstalledCapMbps;
            var actions = DriverActions.For(null, false, state, OpenVrSettings.IsRunning, SessionBlocked, SetupBusy);
            _highCap.Enabled = actions.Apply1000;
            _patchState.Text = state.LimitStatus;
            _driverDetails.ToolTipText = state.VerificationError.Length > 0 ? state.VerificationError : state.Message;
            _installPatch.Enabled = actions.Apply500;
            _removePatch.Enabled = actions.Restore;
            _installPatch.ToolTipText = _removePatch.ToolTipText = state.VrServerRunning ? "Close SteamVR first." : "";
        }
        catch (Exception error) { _patchState.Text = "Could not check: " + error.Message; _installPatch.Enabled = _removePatch.Enabled = _highCap.Enabled = false; }
    }

    private async Task PatchAsync(bool install)
    {
        try
        {
            EnsureNoAv1Trial();
            var state = await _patch.InspectAsync();
            if (state.VrServerRunning) throw new InvalidOperationException("Close SteamVR first.");
            if (install ? !state.CanApply : !state.CanRestore) throw new InvalidOperationException(state.Message);
            var prompt = install ? "Install the 500 Mbps Steam Link ceiling? A backup of the original driver will be retained."
                : "Restore the verified original Steam Link driver? This leaves the slider setting unchanged.";
            if (MessageBox.Show(_profileWindow, prompt, "Steam Link driver", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            EnsureNoAv1Trial();
            if (OpenVrSettings.IsRunning) throw new InvalidOperationException("Close SteamVR first.");
            var done = install ? await _patch.ApplyAsync() : await _patch.RestoreAsync();
            _driverLimit = done.InstalledCapMbps;
            Balloon("Bitrate limit patch", done.Message, done.IsPatched != install || (install && done.CapsOnly) ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Windows denied access to SteamVR's driver folder. Use App > Restart as administrator, then try again.");
        }
    }

    private void ToggleRecording()
    {
        try
        {
            if (_statsService.Recording)
            {
                var path = _statsService.LogPath;
                _statsService.StopRecording();
                Balloon("Stats log saved", path ?? "", ToolTipIcon.Info);
            }
            else Balloon("Recording stats", _statsService.StartRecording(RunHeader()), ToolTipIcon.Info);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Balloon("Stats log", error.Message, ToolTipIcon.Error); }
    }

    /// <summary>The setup being measured, written at the top of the log so a run explains itself.</summary>
    private IEnumerable<string> RunHeader()
    {
        var snapshot = _controller.Current;
        var lines = new List<string>
        {
            "SteamFrame Codec Swapper run log", "started " + DateTimeOffset.Now.ToString("O"), $"tray state {snapshot.State}: {snapshot.Message}",
            $"hook rate control {_preferences.HookRateControl.ToUpperInvariant()}, preset P{_preferences.HookPreset}, VBV {_preferences.HookVbvFrames} frame(s) of the average bitrate",
            $"tray target {snapshot.TargetMbps} Mbps", "armed H.264 " + (snapshot.IsArmed ? "yes" : "no"),
        };
        try
        {
            if (OpenVrSettings.IsRunning)
            {
                var live = OpenVrSettings.Read(_paths);
                lines.Add($"SteamVR targetBandwidth {live.Target:0} Mbps, automatic bandwidth {live.Automatic}, multiple links {live.MultipleLinks}, stream width {live.StreamWidth} (automatic {live.AutomaticWidth}), starting rate {live.StartingMbit?.ToString() ?? "default"}");
            }
            else lines.Add("SteamVR was not running when the log started");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException) { lines.Add("SteamVR settings could not be read: " + error.Message); }
        lines.Add("columns: mbps is measured encoder output; enc_* is what the encoder was configured with; held_* are frames the sender held back; comp_* are PC compositor counters");
        return lines;
    }

    private void ToggleStats()
    {
        if (_stats.Visible) _stats.Hide();
        else _stats.Show();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _exiting) { Balloon("SteamFrame Codec Swapper", "Another action is still running.", ToolTipIcon.Warning); return; }
        await ExecuteAsync(action);
        if (_setupPage.Visible && !_exiting) await RefreshSetupPageAsync();
    }

    // A slider or setting changed while an action runs is not an error: the newest choice waits (a newer one replaces it) and is applied when the running action ends.
    private Func<Task>? _latest;

    private async Task RunLatestAsync(Func<Task> action)
    {
        if (_exiting) return;
        if (_busy) { _latest = action; return; }
        await ExecuteAsync(action);
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        _busy = true;
        UpdateSetupButtons();
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Balloon("SteamFrame Codec Swapper", error.Message, ToolTipIcon.Error); }
        finally { _busy = false; }
        while (_latest is { } next && !_exiting)
        {
            _latest = null;
            _busy = true;
            try { await next(); }
            catch (OperationCanceledException) { }
            catch (Exception error) { Balloon("SteamFrame Codec Swapper", error.Message, ToolTipIcon.Error); }
            finally { _busy = false; }
        }
    }

    /// <summary>How long Exit waits for the switch back to Default (HEVC) before it closes anyway; the supervisor finishes the restore in the background.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(15);

    private async Task ExitAsync()
    {
        // Prevent a second close from bypassing the supervised restoration.
        if (_exiting || _busy) return;
        _exiting = true;
        _benchmarkCancel?.Cancel();
        if (_benchmarkTask is { IsCompleted: false } running) await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(8)));   // the run puts the user's bitrate target back first
        var av1Exit = _av1Trial.ReadStatus();
        if (av1Exit.Live)
        {
            var restore = EndAv1TrialAsync();
            try
            {
                if (await Task.WhenAny(restore, Task.Delay(ExitGrace)) != restore)
                {
                    TrayLog($"Exit: AV1-to-HEVC restoration did not finish in {ExitGrace.TotalSeconds:0} s; the supervised trial will continue its rollback path");
                    _av1Trial.RequestCloseNoWait();
                    _ = restore.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                else await restore;
            }
            catch (Exception error) { Balloon("AV1 trial", "The supervised restore is still responsible for returning the Frame to HEVC: " + error.Message, ToolTipIcon.Warning); _av1Trial.RequestCloseNoWait(); }
        }
        else if (av1Exit.Orphaned || av1Exit.Stale)
        {
            Balloon("AV1 trial needs inspection", av1Exit.Message, ToolTipIcon.Warning);
        }
        if (_controller.Current.IsArmed)
        {
            // H.264 is kept only while the tray is running and armed. If the Frame cannot be reached (or the switch hangs) the tray closes after a short
            // wait anyway: the supervisor notices the tray is gone and keeps retrying the restore for ten minutes.
            var disarm = DisarmAsync();
            try
            {
                if (await Task.WhenAny(disarm, Task.Delay(ExitGrace)) != disarm)
                {
                    TrayLog($"Exit: switching back to Default (HEVC) did not finish in {ExitGrace.TotalSeconds:0} s; closing anyway");
                    _ = disarm.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                else await disarm;
            }
            catch (Exception error) { Balloon("SteamFrame Codec Swapper", "H.264 will be released in the background: " + error.Message, ToolTipIcon.Warning); }
        }
        // A session kept open for fast switching ends with the tray (the supervisor also notices the tray is gone).
        try { _controller.RequestCloseNoWait(); } catch (Exception) { /* the supervisor closes itself */ }
        ExitApp();
    }

    private void ExitApp()
    {
        _poll.Stop();
        _poll.Dispose();
        _activationTimer.Stop();
        _activationTimer.Dispose();
        _activation.Dispose();
        _profileWindow?.Dispose();
        StopHud();
        _stats.Dispose();
        _benchmarkForm?.Dispose();
        _statsService.Dispose();
        SystemEvents.SessionEnding -= OnSessionEnding;
        ExitThread();
    }

    private int _hevcTargetWritten;

    private void Render(TraySnapshot snapshot)
    {
        // The HEVC hook holds the encoder to the user's target, so it is told whenever the target changes.
        if (!_av1Status.Live && snapshot.TargetMbps != _hevcTargetWritten) { _hevcTargetWritten = snapshot.TargetMbps; WriteHevcOptions(); }
        if (!_av1Status.Live && !_av1Status.Orphaned && !_av1Status.Stale) _streamStatus = snapshot.Message;
    }

    private void Balloon(string title, string text, ToolTipIcon icon)
    {
        if (icon is ToolTipIcon.Error or ToolTipIcon.Warning) _profileNotice = text;
        _desktopNotice = title + " — " + text;
        TrayLog(_desktopNotice);
        ShowOnHud(title, text, icon);
    }

}




