using SteamFrame.Core;

namespace CodecSwapper
{
    /// <summary>Only settings owned by the external driver. Steam Link keeps its own bandwidth and link controls.</summary>
    public static class SteamVrPanel
    {
        public static Dictionary<string, int> Values(ProfileView view, HudSettings hud, bool recording)
        {
            var p = view.Profile;
            return new()
            {
                ["useAv1"] = view.Selected == StreamCodec.Av1 ? 1 : 0,
                ["baseH264"] = view.Selected == StreamCodec.H264 ? 1 : 0,
                ["tenBit"] = p.OutputDepth == 10 ? 1 : 0,
                ["gopSeconds"] = p.GopSeconds,
                ["cbr"] = p.RateControl == "cbr" ? 1 : 0,
                ["preset"] = p.Preset, ["vbvFrames"] = p.VbvFrames, ["multipass"] = p.MultiPass,
                ["hud"] = hud.Enabled ? 1 : 0, ["right"] = hud.IsLeft ? 0 : 1,
                ["autoShow"] = hud.AutoShow ? 1 : 0, ["record"] = recording ? 1 : 0,
                ["review"] = 0, ["reset"] = 0
            };
        }

        public static (StreamCodec Codec, StreamProfile Profile) Merge(ProfileView view, FramePreferences preferences,
            IReadOnlyDictionary<string, int> edits)
        {
            bool av1 = edits.GetValueOrDefault("useAv1", view.Selected == StreamCodec.Av1 ? 1 : 0) == 1;
            bool h264 = edits.GetValueOrDefault("baseH264", view.Selected == StreamCodec.H264 ? 1 : 0) == 1;
            var codec = av1 ? StreamCodec.Av1 : h264 ? StreamCodec.H264 : StreamCodec.Hevc;
            var p = codec == view.Selected ? view.Profile : preferences.Profile(codec);
            // SteamVR can deliver a codec selection and a tuning edit together.
            // Inherit untouched fields from the selected codec, never the old page.
            if (edits.TryGetValue("cbr", out var cbr)) p = p with { RateControl = cbr == 1 ? "cbr" : "vbr" };
            if (edits.TryGetValue("preset", out var preset)) p = p with { Preset = preset };
            if (edits.TryGetValue("vbvFrames", out var vbv)) p = p with { VbvFrames = vbv };
            if (edits.TryGetValue("multipass", out var passes)) p = p with { MultiPass = passes };
            if (av1 && edits.TryGetValue("tenBit", out var depth)) p = p with { OutputDepth = depth == 1 ? 10 : 8 };
            if (av1 && edits.TryGetValue("gopSeconds", out var gop)) p = p with { GopSeconds = gop };
            return p.Valid ? (codec, p) : (view.Selected, view.Profile);
        }

        // The first read seeds SteamVR from the tray. A stale toggle cannot start a recording or reopen a prompt.
        public static bool IsEdit(int desired, int? previous, int actual) =>
            previous.HasValue && previous.Value == desired && actual != desired;
    }

    public sealed partial class TrayApp
    {
        private Dictionary<string, int>? _panelValues;
        private long _nextPanelRead;
        private bool _panelReading;

        private async Task PollSteamVrPanelAsync()
        {
            if (!_steamVrSeen) { _panelValues = null; return; }
            if (_panelReading || _busy || _exiting || Environment.TickCount64 < _nextPanelRead) return;
            _nextPanelRead = Environment.TickCount64 + 1500;
            var view = ProfileView();
            if (view.Busy || view.Blocked) return;
            _panelReading = true;
            try
            {
                var desired = SteamVrPanel.Values(view, _hudSettings, _statsService.Recording);
                var last = _panelValues;
                var edits = await Task.Run(() => OpenVrSettings.SyncCodecPanel(_paths, desired, last));
                if (edits is null) { _panelValues = null; _nextPanelRead += 8500; return; }
                if (!_steamVrSeen || _busy || _exiting || ProfileView() is not { Busy: false, Blocked: false } now ||
                    now.Selected != view.Selected || now.Profile != view.Profile || now.Active != view.Active)
                { _panelValues = null; return; }
                _panelValues = desired;
                foreach (var pair in edits)
                    if (pair.Key is not ("review" or "reset")) _panelValues[pair.Key] = pair.Value;
                if (edits.Count == 0) return;

                if (edits.TryGetValue("hud", out var hud)) _hudSettings.Enabled = hud == 1;
                if (edits.TryGetValue("right", out var right)) _hudSettings.Hand = right == 1 ? "right" : "left";
                if (edits.TryGetValue("autoShow", out var autoShow)) _hudSettings.AutoShow = autoShow == 1;
                if (edits.ContainsKey("hud") || edits.ContainsKey("right") || edits.ContainsKey("autoShow"))
                {
                    SaveHud();
                    ApplyHudEnabled();
                }
                if (edits.TryGetValue("record", out var record) && _statsService.Recording != (record == 1)) ToggleRecording();
                if (edits.ContainsKey("reset")) _healthReader?.ResetCounters();

                var (codec, profile) = SteamVrPanel.Merge(view, _preferences, edits);
                var changed = codec != view.Selected || profile != view.Profile;
                if (changed) Edit(codec, profile);
                if (changed || edits.ContainsKey("review"))
                {
                    _display = false;
                    _rateMenu.Text = ProfileView().CanApply ? "Pending stream changes…" : "Stream and encoder settings…";
                    // A settings edit may open review, never apply or restart by itself.
                    if (_hud is { Running: true })
                    {
                        PushHudView();
                        _hud.Send(new() { Type = "review-profiles" });
                    }
                    else ShowProfiles();
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _panelValues = null;
                _nextPanelRead += 8500;
                HudLog("SteamVR settings page unavailable: " + error.Message);
            }
            finally { _panelReading = false; }
        }
    }
}

namespace SteamFrame.Core
{
    public static partial class OpenVrSettings
    {
        // Use the tray's existing serialized OpenVR connection, including its shutdown gate.
        internal static Dictionary<string, int>? SyncCodecPanel(SteamPaths paths, Dictionary<string, int> desired,
            Dictionary<string, int>? previous) => Session<Dictionary<string, int>?>(paths, table =>
        {
            const string section = "driver_steamframe";
            int error = 0;
            if (Function<GetInt>(table, 6)(section, "profileSchema", ref error) != 1 || error != 0) return null;
            var edits = new Dictionary<string, int>();
            foreach (var (key, wanted) in desired)
            {
                bool slider = key is "preset" or "vbvFrames" or "multipass" or "gopSeconds";
                int observed = slider ? checked((int)Math.Round(Function<GetFloat>(table, 7)(section, key, ref error))) :
                    Function<GetBool>(table, 5)(section, key, ref error) ? 1 : 0;
                Check(error, "Read " + key);
                if (observed == wanted) continue;
                if (CodecSwapper.SteamVrPanel.IsEdit(wanted, previous?[key], observed))
                {
                    edits[key] = observed;
                    if (key is not ("review" or "reset")) continue;
                }
                if (slider) Function<SetFloat>(table, 3)(section, key, wanted, ref error);
                else Function<SetBool>(table, 1)(section, key, wanted == 1, ref error);
                Check(error, "Set " + key);
            }
            return edits;
        });
    }
}
