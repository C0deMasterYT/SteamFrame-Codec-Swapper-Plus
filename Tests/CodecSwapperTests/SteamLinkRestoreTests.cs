using System.Text.Json.Nodes;
using CodecSwapper;

namespace CodecSwapperTests;

public sealed class SteamLinkRestoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("codec-exit-");
    private string Config => Path.Combine(_root.FullName, "steamvr.vrsettings");
    private string Journal => Path.Combine(_root.FullName, "restore.json");
    private string Width => Path.Combine(_root.FullName, "width-restore.txt");
    private SteamLinkRestore Undo => new(Config, Journal);
    private JsonObject Link => JsonNode.Parse(File.ReadAllText(Config))!["driver_vrlink"]!.AsObject();

    [Fact]
    public void Multiple_writes_restore_first_value_and_absence_even_after_relaunch()
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":200,"useSharpening":true}}""");
        Undo.RecordTarget(327);
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":327,"recommendedBandwidthMbit":327}}""");
        Undo.RecordTarget(480);
        Undo.Record(new Dictionary<string, object?> { ["automaticBandwidth"] = false, ["allowMultipleLinks"] = true });
        File.WriteAllText(Config, """
            {"driver_vrlink":{"targetBandwidth":480.0,"recommendedBandwidthMbit":480,
            "automaticBandwidth":false,"allowMultipleLinks":true,"useSharpening":false},"audio":{"volume":25}}
            """);
        Undo.Restore(() => false, Width);
        Assert.Equal(200, Link["targetBandwidth"]!.GetValue<int>());
        Assert.False(Link.ContainsKey("automaticBandwidth"));
        Assert.False(Link.ContainsKey("allowMultipleLinks"));
        Assert.False(Link.ContainsKey("recommendedBandwidthMbit"));
        Assert.False(Link["useSharpening"]!.GetValue<bool>());
        Assert.Equal(25, JsonNode.Parse(File.ReadAllText(Config))!["audio"]!["volume"]!.GetValue<int>());
        Assert.False(File.Exists(Journal));
        Undo.Restore(() => false, Width);
    }

    [Fact]
    public void A_later_native_edit_wins_and_unchanged_values_are_removed()
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":200,"sharpeningStrength":0.2}}""");
        Undo.RecordTarget(300);
        Undo.Record(new Dictionary<string, object?> { ["sharpeningStrength"] = 0.45 });
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":411,"recommendedBandwidthMbit":300,"sharpeningStrength":0.44999999}}""");
        Undo.Restore(() => false, Width);
        Assert.Equal(411, Link["targetBandwidth"]!.GetValue<int>());
        Assert.Equal(0.2, Link["sharpeningStrength"]!.GetValue<double>());
        Assert.False(Link.ContainsKey("recommendedBandwidthMbit"));
    }

    [Theory]
    [InlineData(350)]
    [InlineData(480)]
    public void Av1_overlay_and_prior_manual_target_both_unwind_to_the_original(int final)
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":200}}""");
        Undo.RecordTarget(350);
        File.WriteAllText(Config, """{"driver_vrlink":{"targetBandwidth":350}}""");
        Undo.Record(new Dictionary<string, object?> { ["targetBandwidth"] = 100 }, temporaryCodec: true);
        Undo.Record(new Dictionary<string, object?> { ["targetBandwidth"] = 480 }, temporaryCodec: true);
        File.WriteAllText(Config, $$"""{"driver_vrlink":{"targetBandwidth":{{final}} } }""");
        Undo.Restore(() => false, Width);
        Assert.Equal(200, Link["targetBandwidth"]!.GetValue<int>());
    }

    [Fact]
    public void Restore_refuses_a_restarted_runtime_or_concurrent_edit_and_keeps_the_journal()
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"streamFormatWidth":1344}}""");
        Undo.RecordWidth(1024);
        const string active = """{"driver_vrlink":{"streamFormatWidth":1024,"automaticStreamFormatWidth":false}}""";
        File.WriteAllText(Config, active);
        File.WriteAllText(Width, "1344 1");
        int checks = 0;
        Assert.Throws<InvalidOperationException>(() => Undo.Restore(() => ++checks == 2, Width));
        Assert.Equal(active, File.ReadAllText(Config));
        Assert.True(Undo.Pending);
        checks = 0;
        Assert.Throws<IOException>(() => Undo.Restore(() =>
        {
            if (++checks == 2) File.AppendAllText(Config, " ");
            return false;
        }, Width));
        Assert.True(File.Exists(Width));
        Assert.True(Undo.Pending);
        Undo.Restore(() => false, Width);
        Assert.Equal(1344, Link["streamFormatWidth"]!.GetValue<int>());
        Assert.False(Link.ContainsKey("automaticStreamFormatWidth"));
        Assert.False(File.Exists(Width));
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1536)]
    public void Width_changed_during_h264_restores_even_after_the_hook_releases_it(int final)
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"streamFormatWidth":1344}}""");
        Undo.RecordWidth(1024, temporaryCodec: true);
        Undo.RecordWidth(1536, held: true);
        File.WriteAllText(Config, $$"""{"driver_vrlink":{"streamFormatWidth":{{final}} } }""");
        Undo.Restore(() => false, Width);
        Assert.Equal(1344, Link["streamFormatWidth"]!.GetValue<int>());
    }

    [Fact]
    public void A_previous_hook_width_record_is_honored_without_a_desktop_journal()
    {
        File.WriteAllText(Config, """{"driver_vrlink":{"streamFormatWidth":1024,"automaticStreamFormatWidth":false}}""");
        File.WriteAllText(Width, "1344 1");
        Undo.Restore(() => false, Width);
        Assert.Equal(1344, Link["streamFormatWidth"]!.GetValue<int>());
        Assert.True(Link["automaticStreamFormatWidth"]!.GetValue<bool>());
    }

    [Fact]
    public void Unknown_keys_and_mismatched_installations_cannot_be_restored()
    {
        File.WriteAllText(Config, "{}");
        Assert.Throws<InvalidDataException>(() => Undo.Record(new Dictionary<string, object?> { ["other"] = true }));
        Undo.RecordTarget(480);
        var other = new SteamLinkRestore(Path.Combine(_root.FullName, "other"), Journal);
        Assert.Throws<InvalidDataException>(() => other.Restore(() => false, Width));
        Assert.True(Undo.Pending);
        Assert.Equal("{}", File.ReadAllText(Config));
    }

    public void Dispose() => _root.Delete(true);
}
