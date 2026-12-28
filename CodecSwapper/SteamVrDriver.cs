using System.Diagnostics;
using System.Text.Json;
using SteamFrame.Core;

namespace CodecSwapper;

public enum SteamVrDriverState { NotInstalled, Installed, Outdated }

/// <summary>
/// The optional SteamVR driver: the hook DLL registered once as a SteamVR external driver, so every SteamVR start
/// has it resident (streaming stock HEVC until something switches it). Registration goes through SteamVR's own vrpathreg.
/// </summary>
public sealed class SteamVrDriver(SteamPaths steam, string packageDirectory, string installDirectory, string pathsFile, Func<string[], (int Code, string Output)>? run = null, string? legacyDirectory = null)
{
    private readonly Func<string[], (int Code, string Output)> _run = run ?? (arguments => RunVrPathReg(steam, arguments));

    public static SteamVrDriver ForThisPc(SteamPaths steam) => new(steam, Path.Combine(AppContext.BaseDirectory, "CodecLab", "Backend", "Driver"), Path.Combine(AppData.Root, "Driver"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath"), null,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamFrameTray", "Driver"));

    // Remove only the four resources shipped by the retired Codec Swapper settings page.
    // This folder is our own registered external driver, never Valve's vrlink directory.
    private static readonly string[] RetiredPanelFiles =
    [
        "resources/settings/settingsschema.vrsettings",
        "resources/settings/default.vrsettings",
        "resources/localization/localization.json",
        "resources/localization/localization_en_us.json"
    ];

    private string InstalledDll => Path.Combine(installDirectory, "bin", "win64", "driver_steamframe.dll");

    public bool PackageAvailable => File.Exists(Path.Combine(packageDirectory, "bin", "win64", "driver_steamframe.dll"));

    /// <summary>Whether SteamVR's driver list names our folder, and whether the installed copy matches this tray's.</summary>
    public SteamVrDriverState Inspect()
    {
        if (!IsRegistered()) return SteamVrDriverState.NotInstalled;
        var package = Path.Combine(packageDirectory, "bin", "win64", "driver_steamframe.dll");
        if (!File.Exists(InstalledDll)) return SteamVrDriverState.Outdated;
        if (File.Exists(package) && !FilesEqual(package, InstalledDll)) return SteamVrDriverState.Outdated;
        var resources = Path.Combine(packageDirectory, "resources");
        if (Directory.Exists(resources))
        {
            foreach (var source in Directory.EnumerateFiles(resources, "*", SearchOption.AllDirectories))
            {
                var installed = Path.Combine(installDirectory, Path.GetRelativePath(packageDirectory, source));
                if (!File.Exists(installed) || !FilesEqual(source, installed)) return SteamVrDriverState.Outdated;
            }
        }
        if (PackageAvailable && RetiredPanelFiles.Any(relative =>
                !File.Exists(Path.Combine(packageDirectory, relative)) && File.Exists(Path.Combine(installDirectory, relative))))
            return SteamVrDriverState.Outdated;
        return SteamVrDriverState.Installed;
    }

    public bool IsRegistered() => IsRegistered(installDirectory);

    private bool IsRegistered(string directory)
    {
        try { return ReadRegistration(directory); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { return false; }
    }

    // Cleanup must distinguish absence from an unreadable driver list.
    private bool ReadRegistration(string directory)
    {
        if (!File.Exists(pathsFile)) return false;
        using var document = JsonDocument.Parse(File.ReadAllText(pathsFile));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Cannot verify SteamVR driver registration.");
        if (!document.RootElement.TryGetProperty("external_drivers", out var drivers) || drivers.ValueKind == JsonValueKind.Null) return false;
        if (drivers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid SteamVR driver list.");
        var wanted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return drivers.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.String &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.GetString()!)), wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Copies the driver into the tray's data folder and registers it. SteamVR must be closed: it holds the DLL while it runs.</summary>
    public void Install()
    {
        if (!PackageAvailable) throw new InvalidOperationException("This tray build does not include the driver files.");
        UnregisterLegacy();
        try { CopyPackage(); }
        catch (IOException) { throw new InvalidOperationException("The driver file is in use. Close SteamVR and try again."); }
        if (!IsRegistered())
        {
            var (code, output) = _run(["adddriver", installDirectory]);
            if (code != 0 || !IsRegistered()) throw new InvalidOperationException("SteamVR's driver registration failed: " + output.Trim());
        }
    }

    private static readonly string[] InstalledFiles = [.. RetiredPanelFiles, "driver.vrdrivermanifest", "bin/win64/driver_steamframe.dll"];
    private IEnumerable<string> DriverDirectories => new[] { installDirectory, legacyDirectory }.OfType<string>();
    public bool HasInstalledFiles => DriverDirectories.Any(directory => InstalledFiles.Any(relative => File.Exists(Path.Combine(directory, relative))));
    public bool NeedsExitCleanup => HasInstalledFiles || DriverDirectories.Any(ReadRegistration);

    // Automatic exit never recursively deletes a directory. Unregister only our
    // paths and remove only known application files, keeping unrelated files.
    public void UnregisterForExit()
    {
        foreach (var directory in DriverDirectories)
        {
            if (ReadRegistration(directory))
            {
                var result = _run(["removedriver", directory]);
                if (result.Code != 0 || !File.Exists(pathsFile) || ReadRegistration(directory))
                    throw new InvalidOperationException("Could not unregister Codec Swapper. " + result.Output.Trim());
            }
            foreach (var relative in InstalledFiles)
            {
                var file = Path.Combine(directory, relative);
                if (!File.Exists(file)) continue;
                for (var parent = new DirectoryInfo(Path.GetDirectoryName(file)!); parent != null; parent = parent.Parent)
                {
                    if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Unexpected redirect in Codec Swapper driver directory.");
                    if (parent.FullName.Equals(Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)) break;
                }
                File.Delete(file);
            }
        }
    }

    public void Remove()
    {
        UnregisterLegacy();
        if (IsRegistered())
        {
            var (code, output) = _run(["removedriver", installDirectory]);
            if (code != 0 || IsRegistered()) throw new InvalidOperationException("Removing the driver from SteamVR failed: " + output.Trim());
        }
        try { if (Directory.Exists(installDirectory)) Directory.Delete(installDirectory, true); }
        catch (IOException) { /* still loaded by a running SteamVR; it is unregistered, so the next start does not load it */ }
    }

    /// <summary>Before the rename the driver lived in the SteamFrameTray data folder; SteamVR would keep loading (or listing) that copy next to this one.</summary>
    private void UnregisterLegacy()
    {
        if (legacyDirectory is null || !IsRegistered(legacyDirectory)) return;
        _run(["removedriver", legacyDirectory]);
        try { if (Directory.Exists(legacyDirectory)) Directory.Delete(legacyDirectory, true); }
        catch (IOException) { /* still loaded by a running SteamVR; it is unregistered, so the next start does not load it */ }
    }

    private void CopyPackage()
    {
        foreach (var file in Directory.EnumerateFiles(packageDirectory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(installDirectory, Path.GetRelativePath(packageDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        foreach (var relative in RetiredPanelFiles)
            if (!File.Exists(Path.Combine(packageDirectory, relative)) && File.Exists(Path.Combine(installDirectory, relative)))
                File.Delete(Path.Combine(installDirectory, relative));
    }

    private static bool FilesEqual(string a, string b)
    {
        var first = new FileInfo(a);var second = new FileInfo(b);
        return first.Length == second.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    private static (int Code, string Output) RunVrPathReg(SteamPaths steam, string[] arguments)
    {
        var tool = Path.Combine(steam.SteamVrRoot, "bin", "win64", "vrpathreg.exe");
        if (!File.Exists(tool)) throw new InvalidOperationException("SteamVR's vrpathreg.exe was not found; is SteamVR installed?");
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("vrpathreg did not start.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(15000)) { try { process.Kill(); } catch (InvalidOperationException) { } throw new InvalidOperationException("vrpathreg did not finish."); }
        return (process.ExitCode, output);
    }
}
