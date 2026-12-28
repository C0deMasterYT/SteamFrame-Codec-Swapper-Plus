using CodecSwapper;
using SteamFrame.Core;

namespace CodecSwapperTests;

public sealed class ProfileTests
{
    private static ProfileView View(StreamCodec codec, StreamProfile? draft = null)
    {
        var saved = StreamProfile.Default(codec);
        return new(codec, codec, draft ?? saved, saved, false, true, false, 1000, "", 1024);
    }

    [Fact]
    public void Native_settings_only_stage_changed_fields_for_the_selected_profile()
    {
        var prefs = new FramePreferences();
        prefs.StoreProfile(StreamCodec.Av1, new(419, true, true, "cbr", 3, 4, 2, 10, 1));
        var view = View(StreamCodec.Hevc);
        var native = SteamVrPanel.Values(view, new HudSettings(), false);
        Assert.DoesNotContain("automaticBandwidth", native.Keys);
        Assert.DoesNotContain("targetBandwidth", native.Keys);
        Assert.DoesNotContain("allowMultipleLinks", native.Keys);
        Assert.False(SteamVrPanel.IsEdit(0, null, 1));
        Assert.False(SteamVrPanel.IsEdit(1, 0, 0));
        Assert.True(SteamVrPanel.IsEdit(0, 0, 1));
        var result = SteamVrPanel.Merge(view, prefs, new Dictionary<string, int>
            { ["useAv1"] = 1, ["preset"] = 6, ["gopSeconds"] = 3 });
        Assert.Equal(StreamCodec.Av1, result.Codec);
        Assert.Equal(new StreamProfile(419, true, true, "cbr", 6, 4, 2, 10, 3), result.Profile);
        Assert.Equal(3, prefs.Profile(StreamCodec.Av1).Preset);
        var edited = view with { Profile = result.Profile, Selected = result.Codec, Saved = prefs.Profile(result.Codec) };
        Assert.Equal("Restart SteamVR", edited.ActionLabel);
        var revert = SteamVrPanel.Merge(edited, prefs, new Dictionary<string, int> { ["useAv1"] = 0 });
        Assert.Equal(StreamCodec.Hevc, revert.Codec);
        Assert.Equal(view.Profile, revert.Profile);
        var bad = SteamVrPanel.Merge(view, prefs, new Dictionary<string, int> { ["preset"] = 9 });
        Assert.Equal(view.Profile, bad.Profile);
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
