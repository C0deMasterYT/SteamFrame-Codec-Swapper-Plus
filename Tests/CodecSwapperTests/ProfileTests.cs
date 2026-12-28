using CodecSwapper;
using SteamFrame.Core;
using System.Text.Json;

namespace CodecSwapperTests;

public sealed class ProfileTests
{
    private static ProfileView View(StreamCodec codec, StreamProfile? draft = null)
    {
        var saved = StreamProfile.Default(codec);
        return new(codec, codec, draft ?? saved, saved, false, true, false, 1000, "", 1024);
    }

    [Fact]
    public void Only_the_known_failed_v2_ssh_handshake_can_be_checked()
    {
        const string saved = """
          {"protocol_version":1,"state":"error","active_codec":"Unknown","supervisor_revision":"profiles-stock72-v2",
           "operation_id":"","last_result":{"ok":false,"error":"Frame administrator session ended before the expected response. SSH/sudo diagnostics: SSH connection failed."},
           "stream_pid":0,"restoration_confirmed":false,"failure_phase":"Frame administrator handshake","recovery_errors":[],"root_exit_code":255}
          """;
        static bool Eligible(string text)
        {
            using var doc = JsonDocument.Parse(text);
            return Av1StartupCheck.IsHandshakeFailure(doc.RootElement);
        }
        Assert.True(Eligible(saved));
        Assert.False(Eligible(saved.Replace("255", "1")));
        Assert.False(Eligible(saved.Replace("SSH connection failed", "Other error")));
        Assert.False(Eligible(saved.Replace("administrator handshake", "codec activation")));
        Assert.False(Eligible(saved.Replace("[]", "[\"rollback failed\"]")));
        Assert.False(Eligible(saved.Replace("\"stream_pid\":0", "\"stream_pid\":1234")));
        var updated = saved.Replace("profiles-stock72-v2", "paired-ssh-v3");
        Assert.False(Eligible(updated));
        Assert.True(Eligible(updated.Replace("\"stream_pid\"", "\"startup_unchanged\":true,\"stream_pid\"")));
    }

    [Fact]
    public void Recovery_refuses_pending_or_unreadable_host_changes()
    {
        var directory = Directory.CreateTempSubdirectory("av1-startup-");
        try
        {
            var path = Path.Combine(directory.FullName, "host-original.json");
            Assert.True(Av1StartupCheck.HostSettingsReleased(path));
            const string clean = """{"protocol_version":1,"original":{"targetBandwidth":500},"applied_preferred_refresh":null,"applied":null}""";
            File.WriteAllText(path, clean);
            Assert.True(Av1StartupCheck.HostSettingsReleased(path));
            foreach (var dirty in new[] { "{", "{}", clean.Replace("null,", "90,"), clean.Replace("null}", "{}}") })
            {
                File.WriteAllText(path, dirty);
                Assert.False(Av1StartupCheck.HostSettingsReleased(path));
                Assert.Equal(dirty, File.ReadAllText(path));
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void The_recovery_control_cannot_apply_or_restart_a_stream()
    {
        var blocked = View(StreamCodec.Av1) with { Blocked = true, CanCheckFrame = true };
        var controls = ProfilePanel.Controls(blocked);
        Assert.True(controls.Single(x => x.Key == "check-frame").Enabled);
        Assert.DoesNotContain(controls, x => x.Key is "restart" or "apply");
        Assert.False(ProfilePanel.Controls(blocked with { Busy = true }).Single(x => x.Key == "check-frame").Enabled);
        Assert.DoesNotContain(ProfilePanel.Controls(blocked with { CanCheckFrame = false }), x => x.Key == "check-frame");
    }

    [Fact]
    public void Desktop_and_dashboard_stage_changes_without_mutating_saved_profiles()
    {
        var prefs = new FramePreferences();
        prefs.StoreProfile(StreamCodec.Av1, new(419, true, true, "cbr", 3, 4, 2, 10, 1));
        var view = View(StreamCodec.Av1, prefs.Profile(StreamCodec.Av1)) with { Saved = prefs.Profile(StreamCodec.Av1) };
        var draft = ProfilePanel.Change(view, "preset", 6);
        draft = ProfilePanel.Change(view with { Profile = draft }, "gop", 3);
        Assert.Equal(new StreamProfile(419, true, true, "cbr", 6, 4, 2, 10, 3), draft);
        Assert.Equal(3, prefs.Profile(StreamCodec.Av1).Preset);
        Assert.Equal("Restart SteamVR", (view with { Profile = draft }).ActionLabel);
    }

    [Fact]
    public void Auto_never_writes_a_manual_or_recommended_rate()
    {
        var profile = new StreamProfile(327, Automatic: true);
        var values = LiveBitrate.PolicyValues(profile);
        Assert.Single(values);
        Assert.Equal(true, values["automaticBandwidth"]);
        Assert.False(values.ContainsKey("allowMultipleLinks"));
        Assert.False(values.ContainsKey("targetBandwidth"));
        Assert.False(values.ContainsKey("recommendedBandwidthMbit"));
        Assert.Equal(true, LiveBitrate.PolicyValues(profile with { MultipleLinks = true })["allowMultipleLinks"]);
        Assert.Equal(false, LiveBitrate.PolicyValues(profile with { MultipleLinks = false })["allowMultipleLinks"]);
        var text = HevcOptions.Text(new() { CodecTargetMbps = 327, AutomaticBandwidth = true });
        Assert.Contains("hold_target=0", text);
        Assert.DoesNotContain("\ntarget=", text);
        var manual = ProfilePanel.Change(View(StreamCodec.Av1, profile), "auto", 0);
        Assert.Equal(327, manual.ManualMbps);
        Assert.Equal(327, manual.Av1Budget);
        Assert.Equal(480, profile.Av1Budget);
        Assert.Equal(480, (manual with { ManualMbps = 500 }).Av1Budget);
    }

    [Fact]
    public void Live_AV1_applies_bitrate_only_and_requires_restart_for_encoder_or_link_edits()
    {
        var view = View(StreamCodec.Av1, new(327, VbvFrames: 1)) with { LiveBandwidth = true };
        Assert.True(view.CanApply);
        Assert.False(view.Restart);
        Assert.True((view with { LiveBandwidth = false }).FullRestart);
        var auto = view with { Profile = view.Profile with { Automatic = true } };
        Assert.False(auto.Restart);
        var values = LiveBitrate.LiveAv1Values(auto.Profile with { MultipleLinks = true });
        Assert.Single(values);
        Assert.Equal(true, values["automaticBandwidth"]);
        var manual = LiveBitrate.LiveAv1Values(view.Profile);
        Assert.Equal(327.0, manual["targetBandwidth"]);
        Assert.Equal(327, manual["recommendedBandwidthMbit"]);
        Assert.False(manual.ContainsKey("allowMultipleLinks"));
        Assert.True((view with { Profile = view.Profile with { OutputDepth = 10 } }).FullRestart);
        Assert.True((view with { Profile = view.Profile with { GopSeconds = 2 } }).FullRestart);
        Assert.True((view with { Profile = view.Profile with { MultipleLinks = true } }).FullRestart);
    }

    [Fact]
    public async Task Auto_observations_never_change_the_saved_manual_target()
    {
        var prefs = new FramePreferences { CodecTargetMbps = 327, AutomaticBandwidth = true };
        var live = new FakeLive { Target = 499 };
        var controller = new TrayController(new FakeCodec(), new FakeVault(), new FakePatch(), prefs, () => Task.CompletedTask, live);
        await controller.RefreshAsync();
        live.Target = 825;
        await controller.RefreshAsync();
        Assert.Equal(327, controller.TargetMbps);
        Assert.Empty(live.Applied);
    }

    [Fact]
    public async Task Profiles_survive_round_trip_and_migrate_independently()
    {
        var path = Path.GetTempFileName();
        try
        {
            var p = new FramePreferences { CodecTargetMbps = 280, HookPreset = 3, HookVbvFrames = 4 };
            p.StoreProfile(StreamCodec.Hevc, p.Profile(StreamCodec.Hevc));
            p.StoreProfile(StreamCodec.H264, p.Profile(StreamCodec.H264) with { ManualMbps = 430 });
            p.StoreProfile(StreamCodec.Av1, new(480, true, true, "vbr", 2, 1, 0, 10, 3));
            await p.SaveAsync(path);
            var read = FramePreferences.Load(path);
            Assert.Equal(280, read.Profile(StreamCodec.Hevc).ManualMbps);
            Assert.Equal(430, read.Profile(StreamCodec.H264).ManualMbps);
            Assert.Equal(3, read.Profile(StreamCodec.H264).Preset);
            Assert.Equal(10, read.Profile(StreamCodec.Av1).OutputDepth);
            Assert.True(read.Profile(StreamCodec.Av1).MultipleLinks);
            Assert.Throws<ArgumentOutOfRangeException>(() => read.StoreProfile(StreamCodec.H264, new(501)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Restart_is_explicit_and_reverting_clears_it()
    {
        var hevc = View(StreamCodec.Hevc);
        Assert.False(hevc.CanApply);
        Assert.False((hevc with { Profile = new(499) }).Restart);
        Assert.True((hevc with { PendingWidth = 1280 }).Restart);
        Assert.True((hevc with { Profile = new(Automatic: true, Preset: 3) }).Restart);
        Assert.False((hevc with { Profile = new(Automatic: true) }).Restart);
        Assert.True((hevc with { Profile = new(MultipleLinks: true) }).Restart);
        var av1 = View(StreamCodec.Av1, new(480, OutputDepth: 10));
        Assert.Equal("Restart SteamVR", av1.ActionLabel);
        Assert.True(av1.CanApply);
        Assert.False((av1 with { Blocked = true }).CanApply);
        Assert.False((av1 with { Av1Available = false }).CanApply);
        Assert.True(View(StreamCodec.H264, new(Preset: 3)).Restart);
        var message = new HudMessage { Type = "profiles", Profile = av1 };
        Assert.Equal(av1, HudMessage.Parse(message.ToLine())?.Profile);
    }

    [Fact]
    public void All_controls_fit_and_the_manual_slider_can_reach_every_integer()
    {
        foreach (var codec in Enum.GetValues<StreamCodec>())
        {
            var view = View(codec);
            var controls = ProfilePanel.Controls(view);
            foreach (var c in controls)
            {
                Assert.True(c.Bounds.Left >= 0 && c.Bounds.Right <= ProfilePanel.W);
                Assert.True(c.Bounds.Top >= 0 && c.Bounds.Bottom <= ProfilePanel.H);
                Assert.DoesNotContain(controls, other => other != c && c.Bounds.IntersectsWith(other.Bounds));
            }
            var r = controls.Single(c => c.Key == "slider").Bounds;
            var rates = Enumerable.Range(r.Left, r.Width).Select(x => ProfilePanel.Slider(r, x)).Distinct();
            Assert.Equal(Enumerable.Range(25, 476), rates);
            Assert.Equal(codec == StreamCodec.Av1, controls.Any(c => c.Key == "depth"));
            Assert.False(ProfilePanel.Controls(view with { Profile = view.Profile with { Automatic = true } })
                .Single(c => c.Key == "slider").Enabled);
        }
    }
}
