using SteamFrame.Core;
using System.Text.Json;

namespace CodecSwapper;

/// <summary>Shared availability rules for the desktop shortcuts and setup page.</summary>
public sealed record DriverActions(bool Install, bool Remove, bool Apply500, bool Apply1000, bool Restore, bool Slider)
{
    public static DriverActions For(SteamVrDriverState? driver, bool packaged, BitratePatchStatus? patch,
        bool steamVrRunning, bool sessionBlocked, bool busy)
    {
        if (busy || sessionBlocked || steamVrRunning || patch?.VrServerRunning == true)
            return new(false, false, false, false, false, false);
        return new(packaged && (driver is SteamVrDriverState.NotInstalled or SteamVrDriverState.Outdated),
            driver is SteamVrDriverState.Installed or SteamVrDriverState.Outdated,
            patch?.CanApply == true,
            patch?.CanApply == true || patch is { CanRestore: true, InstalledCapMbps: 500 },
            patch?.CanRestore == true, true);
    }
}

public sealed partial class TrayApp
{
    private readonly TabPage _setupPage = new("Setup and driver patches") { AutoScroll = true, UseVisualStyleBackColor = true };
    private readonly Label _pairingStatus = new(), _driverStatus = new(), _patchStatus = new(), _sliderStatus = new(), _setupHint = new();
    private readonly Button _pairFrame = new(), _driverAdd = new(), _driverRemove = new(), _apply500 = new(), _apply1000 = new(),
        _restoreDriver = new(), _setSlider = new(), _undoSlider = new(), _inspectDriver = new(), _recheckSetup = new();
    private SteamVrDriverState? _registeredDriver;
    private BitratePatchStatus? _inspectedPatch;
    private bool _checkingSetup, _sliderCanInstall, _sliderCanRestore;
    private int _setupRevision;
    private string _lastConnectionCheck = "";

    private TabPage BuildSetupPage()
    {
        var layout = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, ColumnCount = 1, Padding = new Padding(14),
            GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Line(Label label, string text)
        {
            label.Text = text;
            label.AutoSize = true;
            label.Dock = DockStyle.Fill;
            label.Margin = new Padding(4, 4, 4, 6);
            layout.Controls.Add(label);
        }
        void Title(string text) => Line(new Label { Font = new Font(layout.Font, FontStyle.Bold), Margin = new Padding(4) }, text);
        void Actions(params (Button Button, string Text, Func<Task> Action)[] buttons)
        {
            var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
            foreach (var (button, text, action) in buttons)
            {
                button.AutoSize = true;
                button.Padding = new Padding(6, 3, 6, 3);
                button.Text = text;
                button.Click += async (_, _) => await action();
                row.Controls.Add(button);
            }
            layout.Controls.Add(row);
        }
        Title("Frame connection");
        Line(_pairingStatus, "Checking saved pairing…");
        Actions((_pairFrame, "Set up or check Frame…", RunPairingAsync));
        Title("Codec Swapper SteamVR driver");
        Line(_driverStatus, "Checking registration…");
        Actions((_driverAdd, "Install or update", () => RunDriverChangeAsync(true)),
            (_driverRemove, "Remove driver…", () => RunDriverChangeAsync(false)));
        Title("Steam Link bitrate patch (optional)");
        Line(_patchStatus, "Checking driver and backup…");
        Actions((_apply500, "Install 500 Mbps…", () => RunAsync(() => PatchAsync(true))),
            (_apply1000, "Install 1,000 Mbps…", () => RunAsync(InstallAutoCeilingAsync)),
            (_restoreDriver, "Restore original…", () => RunAsync(() => PatchAsync(false))),
            (_inspectDriver, "Driver details…", () => RunAsync(ShowDriverDetailsAsync)));
        Title("Steam Link manual slider (optional)");
        Line(_sliderStatus, "Checking the Steam Link settings file…");
        Actions((_setSlider, "Set slider to 500 Mbps…", () => RunAsync(() => ChangeLinkSliderAsync(false))),
            (_undoSlider, "Restore slider…", () => RunAsync(() => ChangeLinkSliderAsync(true))));
        Line(_setupHint, "");
        Actions((_recheckSetup, "Refresh status", RefreshSetupPageAsync),
            (new Button(), "Go to stream settings", () => { _profileWindow?.ShowStreamPage(); return Task.CompletedTask; }));
        _setupPage.Controls.Add(layout);
        _setupPage.VisibleChanged += async (_, _) => { if (_setupPage.Visible) await RefreshSetupPageAsync(); };
        return _setupPage;
    }

    private bool SessionBlocked => _av1Status.Live || _av1Status.Orphaned || _av1Status.Stale;
    private bool SetupBusy => _busy || _exiting || _controller.Current.State is TrayState.Arming or TrayState.Disarming;

    private void UpdateSetupButtons()
    {
        if (!_setupPage.Visible || _setupPage.IsDisposed) return;
        bool running = OpenVrSettings.IsRunning;
        var allowed = DriverActions.For(_registeredDriver, _driver.PackageAvailable, _inspectedPatch,
            running, SessionBlocked, SetupBusy || _checkingSetup);
        _pairFrame.Enabled = !SetupBusy && !_av1Status.Live && !_av1Status.Stale;
        _driverAdd.Enabled = allowed.Install;
        _driverRemove.Enabled = allowed.Remove;
        _apply500.Enabled = allowed.Apply500;
        _apply1000.Enabled = allowed.Apply1000;
        _restoreDriver.Enabled = allowed.Restore;
        _setSlider.Enabled = allowed.Slider && _sliderCanInstall;
        _undoSlider.Enabled = allowed.Slider && _sliderCanRestore;
        _inspectDriver.Enabled = !SetupBusy;
        _recheckSetup.Enabled = !SetupBusy && !_checkingSetup;
        _setupHint.Text = SetupBusy ? "An operation is in progress…" :
            SessionBlocked ? "Restore HEVC or resolve the recovery warning before changing drivers." :
            running ? "Close SteamVR, then refresh status to enable driver and slider changes." :
            _checkingSetup ? "Checking installed files…" :
            _inspectedPatch?.VrServerRunning == true ? "Refresh status now that SteamVR has closed." :
            "Minimize to keep changes active. Exiting restores Steam Link and removes the Codec Swapper driver. For access errors use App → Restart as administrator.";
    }

    private async Task RefreshSetupPageAsync()
    {
        if (!_setupPage.Visible || _setupPage.IsDisposed || _exiting) return;
        var revision = ++_setupRevision;
        _checkingSetup = true;
        _registeredDriver = null;
        _inspectedPatch = null;
        _sliderCanInstall = _sliderCanRestore = false;
        UpdateSetupButtons();
        try
        {
            var configured = _setup.IsConfigured();
            _pairingStatus.Text = (configured ? $"Saved pairing for {_setup.Host}. " :
                "Enable Developer Mode, set a user password and wake the Frame. Connect the dongle or use Wi-Fi. ") +
                (_setup.HasLocalPrerequisites ? "" : "Local prerequisites missing. Run the Frame check for details. ") +
                _lastConnectionCheck;
            var av1 = _av1Trial.IsPackaged(out _) ? (_av1Trial.UsesStock72 ? "Stock 7.2 AV1 files present." : "Legacy AV1 files present.") :
                "AV1 files missing or incomplete. Use the full package for AV1.";
            try
            {
                var driver = await Task.Run(_driver.Inspect);
                if (revision != _setupRevision || _exiting) return;
                _registeredDriver = driver;
                _driverStatus.Text = (driver switch
                {
                    SteamVrDriverState.Installed => "Installed.",
                    SteamVrDriverState.Outdated => "Update required.",
                    _ => "Not installed."
                }) + (_driver.PackageAvailable ? " Required for H.264 and HEVC encoder options. " :
                    " Driver files missing from this package. ") + av1;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            { if (revision == _setupRevision) _driverStatus.Text = e.Message; }
            if (revision != _setupRevision || _exiting) return;
            try
            {
                var patch = await _patch.InspectAsync();
                if (revision != _setupRevision || _exiting) return;
                _inspectedPatch = patch;
                _driverLimit = patch.InstalledCapMbps;
                _patchStatus.Text = patch.LimitStatus + ". " +
                    (patch.BackupState == BitrateBackupState.VerifiedOriginal ? "Original backup verified. " : "") +
                    (patch.CanApply || patch.CanRestore ? "The 1,000 Mbps option also tries to expand the manual slider." : patch.Message);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            { if (revision == _setupRevision) _patchStatus.Text = e.Message; }
            if (revision != _setupRevision || _exiting) return;
            var slider = await ReadSliderStatusAsync();
            if (revision != _setupRevision || _exiting) return;
            _sliderStatus.Text = slider.Message;
            _sliderCanInstall = slider.Install;
            _sliderCanRestore = slider.Restore;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { if (revision == _setupRevision && !_exiting) _sliderStatus.Text = e.Message; }
        finally
        {
            if (revision == _setupRevision && !_exiting) { _checkingSetup = false; UpdateSetupButtons(); }
        }
    }

    private async Task<(bool Install, bool Restore, string Message)> ReadSliderStatusAsync()
    {
        using var document = JsonDocument.Parse(await RunLinkSliderAsync(null));
        var root = document.RootElement;
        return (root.GetProperty("install").GetBoolean(), root.GetProperty("restore").GetBoolean(),
            root.GetProperty("message").GetString() ?? "Slider status unavailable.");
    }

    private Task RunPairingAsync() => RunAsync(() =>
    {
        RefreshAv1Menu();
        if (_av1Status.Live || _av1Status.Stale) throw new InvalidOperationException("Restore HEVC before changing the Frame connection.");
        ShowSetup();
        return Task.CompletedTask;
    });

    private Task RunDriverChangeAsync(bool install) => RunAsync(async () =>
    {
        EnsureNoAv1Trial();
        if (OpenVrSettings.IsRunning) throw new InvalidOperationException("Close SteamVR before changing the driver.");
        if (!install && MessageBox.Show(_profileWindow, "Remove Codec Swapper's SteamVR driver? H.264 and HEVC encoder options will be unavailable.",
            "Remove driver", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        EnsureNoAv1Trial();
        if (OpenVrSettings.IsRunning) throw new InvalidOperationException("Close SteamVR before changing the driver.");
        await Task.Run(() => { if (install) _driver.Install(); else _driver.Remove(); });
        Balloon("SteamVR driver", install ? "Installed and registered." : "Removed.", ToolTipIcon.Info);
    });
}
