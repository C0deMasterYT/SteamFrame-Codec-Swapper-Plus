using System.Text.Json;
using SteamFrame.Core;
using CodecSwapper;

namespace CodecSwapperTests;

public sealed class SteamVrDriverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "driver-" + Guid.NewGuid().ToString("N"));
    private readonly List<string[]> _calls = [];
    private readonly SteamVrDriver _driver;
    private string Package => Path.Combine(_root, "package");
    private string Installed => Path.Combine(_root, "installed");
    private string Legacy => Path.Combine(_root, "legacy");
    private string Paths => Path.Combine(_root, "openvrpaths.vrpath");

    public SteamVrDriverTests()
    {
        Directory.CreateDirectory(Path.Combine(Package, "bin", "win64"));
        File.WriteAllText(Path.Combine(Package, "bin", "win64", "driver_steamframe.dll"), "v1");
        File.WriteAllText(Path.Combine(Package, "driver.vrdrivermanifest"), "{}");
        File.WriteAllText(Paths, "{\"external_drivers\":null}");
        _driver = new SteamVrDriver(new SteamPaths(_root, _root), Package, Installed, Paths, Run, Legacy);
    }

    // Behaves like vrpathreg: edits the driver list in the paths file.
    private (int, string) Run(string[] arguments)
    {
        _calls.Add(arguments);
        var drivers = new List<string>();
        using (var document = JsonDocument.Parse(File.ReadAllText(Paths)))
            if (document.RootElement.TryGetProperty("external_drivers", out var list) && list.ValueKind == JsonValueKind.Array)
                drivers.AddRange(list.EnumerateArray().Select(d => d.GetString()!));
        if (arguments[0] == "adddriver") drivers.Add(arguments[1]); else drivers.Remove(arguments[1]);
        File.WriteAllText(Paths, JsonSerializer.Serialize(new { external_drivers = drivers }));
        return (0, "");
    }

    [Fact]
    public void Changed_or_missing_settings_resources_trigger_a_driver_update()
    {
        var relative = Path.Combine("resources", "settings", "settingsschema.vrsettings");
        _driver.Install();
        Directory.CreateDirectory(Path.Combine(Package, "resources", "settings"));
        File.WriteAllText(Path.Combine(Package, relative), "[]");
        Assert.Equal(SteamVrDriverState.Outdated, _driver.Inspect());
        _driver.Install();
        Assert.Equal(SteamVrDriverState.Installed, _driver.Inspect());
        File.WriteAllText(Path.Combine(Installed, relative), "older");
        Assert.Equal(SteamVrDriverState.Outdated, _driver.Inspect());
        _driver.Install();
        Assert.Equal("[]", File.ReadAllText(Path.Combine(Installed, relative)));
    }

    [Fact]
    public void Updating_removes_only_retired_codec_swapper_page_resources()
    {
        _driver.Install();
        string[] retired = ["resources/settings/settingsschema.vrsettings",
            "resources/settings/default.vrsettings", "resources/localization/localization.json",
            "resources/localization/localization_en_us.json"];
        foreach (var relative in retired)
        {
            var path = Path.Combine(Installed, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "old Codec Swapper page");
        }
        var unrelated = Path.Combine(Installed, "resources", "keep.txt");
        File.WriteAllText(unrelated, "keep");
        var valve = Path.Combine(_root, "drivers", "vrlink", retired[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(valve)!);
        File.WriteAllText(valve, "Steam Link");
        Assert.Equal(SteamVrDriverState.Outdated, _driver.Inspect());
        _driver.Install();
        Assert.All(retired, relative => Assert.False(File.Exists(Path.Combine(Installed, relative))));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal("Steam Link", File.ReadAllText(valve));
        Assert.Equal(SteamVrDriverState.Installed, _driver.Inspect());
        Assert.Single(_calls);
    }

    [Fact]
    public void Installing_or_removing_also_unregisters_the_folder_used_before_the_rename()
    {
        Directory.CreateDirectory(Legacy);
        Run(["adddriver", Legacy]);
        _driver.Install();
        Assert.DoesNotContain(JsonSerializer.Serialize(Legacy), File.ReadAllText(Paths));
        Assert.False(Directory.Exists(Legacy));
    }

    [Fact]
    public void Installing_copies_the_package_and_registers_it_once()
    {
        Assert.Equal(SteamVrDriverState.NotInstalled, _driver.Inspect());
        _driver.Install();
        _driver.Install();
        Assert.True(File.Exists(Path.Combine(Installed, "bin", "win64", "driver_steamframe.dll")));
        Assert.True(File.Exists(Path.Combine(Installed, "driver.vrdrivermanifest")));
        Assert.Single(_calls);
        Assert.Equal(SteamVrDriverState.Installed, _driver.Inspect());
    }

    [Fact]
    public void A_different_installed_copy_is_reported_as_outdated_and_updated_by_installing()
    {
        _driver.Install();
        File.WriteAllText(Path.Combine(Package, "bin", "win64", "driver_steamframe.dll"), "v2");
        Assert.Equal(SteamVrDriverState.Outdated, _driver.Inspect());
        _driver.Install();
        Assert.Equal(SteamVrDriverState.Installed, _driver.Inspect());
        Assert.Equal("v2", File.ReadAllText(Path.Combine(Installed, "bin", "win64", "driver_steamframe.dll")));
    }

    [Fact]
    public void Automatic_exit_removes_our_driver_and_preserves_other_files_and_registrations()
    {
        var other = Path.Combine(_root, "other-driver");
        Run(["adddriver", other]);
        _driver.Install();
        var keep = Path.Combine(Installed, "keep.txt");
        File.WriteAllText(keep, "unrelated");
        _driver.UnregisterForExit();
        Assert.False(_driver.IsRegistered());
        Assert.False(_driver.HasInstalledFiles);
        Assert.Equal("unrelated", File.ReadAllText(keep));
        Assert.Contains(JsonSerializer.Serialize(other), File.ReadAllText(Paths));
        _driver.UnregisterForExit();
        Assert.Single(_calls.Where(call => call[0] == "removedriver"));
    }

    [Fact]
    public void Failed_registration_check_keeps_the_driver_files()
    {
        _driver.Install();
        File.WriteAllText(Paths, """{"external_drivers":"unreadable"}""");
        Assert.Throws<InvalidDataException>(() => _driver.UnregisterForExit());
        Assert.True(_driver.HasInstalledFiles);
    }

    [Fact]
    public void Removing_unregisters_and_deletes_the_copy()
    {
        _driver.Install();
        _driver.Remove();
        Assert.Equal(SteamVrDriverState.NotInstalled, _driver.Inspect());
        Assert.False(Directory.Exists(Installed));
        Assert.Equal("removedriver", _calls[^1][0]);
    }

    [Fact]
    public void Other_registered_drivers_are_not_mistaken_for_ours()
    {
        File.WriteAllText(Paths, JsonSerializer.Serialize(new { external_drivers = new[] { Path.Combine(_root, "someone-else") } }));
        Assert.Equal(SteamVrDriverState.NotInstalled, _driver.Inspect());
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }
}
