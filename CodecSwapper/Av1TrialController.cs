using System.Diagnostics;
using System.Text.Json;
using SteamFrame.Core;

namespace CodecSwapper;

/// <summary>Only a failed initial SSH handshake is eligible for a read-only stock check.
/// Inventory, preparation, stream and rollback failures always keep their recovery lock.</summary>
public static class Av1StartupCheck
{
    public static bool IsHandshakeFailure(JsonElement status)
    {
        static bool Has(JsonElement obj, string name, JsonValueKind kind) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == kind;
        static string? Text(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int? Number(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var v) ? v : null;
        if (status.ValueKind != JsonValueKind.Object || Number(status, "protocol_version") != 1 ||
            Text(status, "state") != "error" || Text(status, "active_codec") != "Unknown" ||
            Text(status, "failure_phase") != "Frame administrator handshake" ||
            Text(status, "operation_id") != "" || Number(status, "stream_pid") != 0 ||
            !Has(status, "restoration_confirmed", JsonValueKind.False) ||
            !Has(status, "recovery_errors", JsonValueKind.Array) || status.GetProperty("recovery_errors").GetArrayLength() != 0 ||
            !Has(status, "last_result", JsonValueKind.Object) || status.TryGetProperty("output_sample", out _))
            return false;
        var result = status.GetProperty("last_result");
        if (!Has(result, "ok", JsonValueKind.False)) return false;
        var exit = Number(status, "root_exit_code");
        return Text(status, "supervisor_revision") switch
        {
            "paired-ssh-v3" => exit is 1 or 255 && Has(status, "startup_unchanged", JsonValueKind.True),
            // Older packages did not record the explicit no-changes flag.
            "profiles-stock72-v2" => exit == 255 && !status.TryGetProperty("startup_unchanged", out _) &&
                Text(result, "error") == "Frame administrator session ended before the expected response. SSH/sudo diagnostics: SSH connection failed.",
            _ => false
        };
    }

    public static bool HostSettingsReleased(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) return false;
            using var document = JsonDocument.Parse(stream);
            var saved = document.RootElement;
            return saved.GetProperty("protocol_version").GetInt32() == 1 &&
                   saved.GetProperty("original").ValueKind == JsonValueKind.Object &&
                   saved.GetProperty("applied").ValueKind == JsonValueKind.Null &&
                   saved.GetProperty("applied_preferred_refresh").ValueKind == JsonValueKind.Null;
        }
        catch (FileNotFoundException) { return true; } // The first attempt never wrote a journal.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or FormatException or InvalidOperationException) { return false; }
    }
}

/// <summary>
/// Controls the separately packaged, temporary AV1 Frame trial. It deliberately
/// does not share the legacy H.264 supervisor's status files or request protocol.
/// </summary>
internal sealed class Av1TrialController
{
    public const int TargetMbps = 100;
    public const int Stock72MaxTargetMbps = 480;
    public StreamProfile Profile { get; set; } = StreamProfile.Default(StreamCodec.Av1);
    public int TrialOutputDepth => UsesStock72 ? Profile.OutputDepth : 8;
    // The session ceiling must survive a later raise of Steam Link's live manual target.
    public int TrialTargetMbps => UsesStock72 ? Stock72MaxTargetMbps : TargetMbps;
    public const int Fps = 120;
    public bool UsesStock72 => File.Exists(Path.Combine(_packageDirectory, "root_stock72.py"));
    public int TrialFps => UsesStock72 ? 90 : Fps;

    private readonly string _packageDirectory;
    private readonly string _runtimeDirectory;
    private readonly string _sessionDirectory;
    private Process? _ownedProcess;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Av1TrialController(string appDataRoot)
    {
        _packageDirectory = Path.Combine(AppContext.BaseDirectory, "CodecLab", "AV1");
        _runtimeDirectory = Path.Combine(AppContext.BaseDirectory, "CodecLab", "runtime");
        _sessionDirectory = Path.Combine(Path.GetFullPath(appDataRoot), "AV1TrialSession");
    }

    public bool IsPackaged(out string reason)
    {
        var required = new[]
        {
            Path.Combine(_runtimeDirectory, "python.exe"),
            Path.Combine(_packageDirectory, "codec_supervisor.py"),
            Path.Combine(_packageDirectory, "Backend", "SteamFrameAV1Backend.dll"),
            Path.Combine(_packageDirectory, "Backend", "trial_control.exe"),
            Path.Combine(_packageDirectory, UsesStock72 ? "root_stock72.py" : "root_session.py")
        };
        if (!UsesStock72)
            required = required.Concat(new[]
            {
                Path.Combine(_packageDirectory, "Assets", "steam-frame-av1-lab.ko"),
                Path.Combine(_packageDirectory, "Assets", "decoder-source.zip")
            }).ToArray();
        var missing = required.FirstOrDefault(path => !File.Exists(path));
        if (missing is not null)
        {
            reason = "AV1 trial package is incomplete: " + Path.GetRelativePath(AppContext.BaseDirectory, missing) +
                ". Package using -IncludeStock72AV1 for audited stock 7.2, or build the validated legacy module with -IncludeExperimentalAV1.";
            return false;
        }
        reason = "";
        return true;
    }

    public Av1TrialSnapshot ReadStatus()
    {
        var path = Path.Combine(_sessionDirectory, "status.json");
        if (!File.Exists(path)) return Av1TrialSnapshot.NotStarted;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 65536) throw new InvalidDataException("AV1 trial status is too large.");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var state = root.GetProperty("state").GetString() ?? "unknown";
            var codec = root.GetProperty("active_codec").GetString() ?? "Unknown";
            var message = root.GetProperty("message").GetString() ?? "AV1 trial status unavailable.";
            var pid = root.GetProperty("owner_pid").GetInt32();
            var created = root.GetProperty("owner_created_epoch").GetDouble();
            var updated = root.GetProperty("updated_epoch").GetDouble();
            var target = root.TryGetProperty("target_mbps", out var t) ? t.GetInt32() : TargetMbps;
            var fps = root.TryGetProperty("fps", out var f) ? f.GetInt32() : Fps;
            if (root.GetProperty("protocol_version").GetInt32() != 1 || pid <= 0 ||
                !double.IsFinite(created) || !double.IsFinite(updated) ||
                state is not ("starting" or "switching" or "ready" or "error" or "closed") ||
                codec is not ("HEVC" or "AV1" or "H.264" or "Unknown"))
                throw new InvalidDataException("AV1 trial status is incompatible.");
            var ownerAlive = ProcessMatchesOwner(pid, created);
            var heartbeatAge = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - updated;
            var closed = state == "closed";
            if (UsesStock72 && closed && (!root.TryGetProperty("restoration_confirmed", out var restored) || restored.ValueKind != JsonValueKind.True))
                throw new InvalidDataException("Stock restoration was not confirmed.");
            var orphaned = !closed && !ownerAlive;
            var stale = !closed && ownerAlive && (heartbeatAge > 6 || heartbeatAge < -2);
            var checkable = UsesStock72 && orphaned && Av1StartupCheck.IsHandshakeFailure(root) &&
                Av1StartupCheck.HostSettingsReleased(Path.Combine(_sessionDirectory, "host-original.json"));
            var detail = stale
                ? message + " AV1 service heartbeat is stale. Do not start another trial; inspect the Frame and SteamVR before proceeding."
                : orphaned
                    ? message + " The AV1 service exited before confirming restoration. Do not start another trial until the Frame is checked and HEVC is restored."
                    : message;
            return new(state, codec, detail, pid, created, target, fps,
                Live: !closed && ownerAlive, Orphaned: orphaned, Stale: stale,
                CanCheckFrame: checkable,
                LiveBandwidth: UsesStock72 && state == "ready" && codec == "AV1" && target == Stock72MaxTargetMbps &&
                    root.TryGetProperty("live_bandwidth", out var dynamicRate) && dynamicRate.ValueKind == JsonValueKind.True);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                      InvalidOperationException or InvalidDataException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        {
            return new("error", "Unknown",
                "AV1 trial status cannot be trusted (" + error.GetType().Name + "). Do not start another trial until the Frame is checked.",
                0, 0, TargetMbps, Fps, Live: false, Orphaned: true, Stale: true);
        }
    }

    private string _lastGeneration = "";
    private ulong _lastLocks;
    private double _lastAdvance;

    public EncoderSnapshot ReadOutput(Av1TrialSnapshot status)
    {
        var gap = new EncoderSnapshot { PairedCodecTrialPresent = true, CodecReadFailed = true, Message = "Waiting for live AV1 output." };
        if (!status.Live || status.Stale || status.State != "ready" || status.ActiveCodec != "AV1") return gap;
        try
        {
            using var file = new FileStream(Path.Combine(_sessionDirectory, "status.json"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 65536) return gap;
            using var document = JsonDocument.Parse(file);
            var root = document.RootElement;
            if (root.GetProperty("owner_pid").GetInt32() != status.OwnerPid ||
                root.GetProperty("owner_created_epoch").GetDouble() != status.OwnerCreatedEpoch ||
                root.GetProperty("state").GetString() != "ready" || !root.TryGetProperty("output_sample", out var output)) return gap;
            var pid = output.GetProperty("pid").GetInt32();
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - output.GetProperty("observed_epoch").GetDouble();
            if (pid <= 0 || pid != root.GetProperty("stream_pid").GetInt32() || age is < -1 or > 3) return gap;
            var generation = $"av1-{status.OwnerPid}-{status.OwnerCreatedEpoch:R}-{pid}";
            var locks = output.GetProperty("locks").GetUInt64();
            var timestamp = output.GetProperty("timestamp").GetDouble();
            if (_lastGeneration != generation || locks < _lastLocks) _lastAdvance = 0;
            else if (locks > _lastLocks) _lastAdvance = timestamp;
            _lastLocks = locks;
            _lastGeneration = generation;
            var depth = output.GetProperty("bitstream_bit_depth").GetUInt32();
            return new()
            {
                ProcessId = pid, Supported = true, Installed = true, PairedCodecTrialPresent = true,
                Generation = generation, TimestampSeconds = timestamp, EncodedFrames = locks,
                EncodedBytes = output.GetProperty("bytes").GetUInt64(), EncodeErrors = output.GetProperty("errors").GetUInt64(),
                LastFrameBytes = output.GetProperty("last_frame_bytes").GetUInt32(), LastFrameQp = output.GetProperty("last_frame_avg_qp").GetUInt32(),
                Active = _lastAdvance > 0 && timestamp - _lastAdvance < 3, Codec = "AV1", CodecObserved = locks > 0,
                CodecSource = "AV1 encoder output", BitDepth = depth is 8 or 10 ? depth : null,
                Message = "Waiting for advancing AV1 frames."
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException) { return gap; }
    }

    public async Task CheckFailedStartAsync(FramePreferences preferences, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            var before = ReadStatus();
            if (!before.CanCheckFrame) throw new InvalidOperationException("This failure needs manual recovery inspection.");
            var helper = await File.ReadAllTextAsync(Path.Combine(_packageDirectory, "root_stock72.py"), token);
            var reply = await FrameSsh.ExecuteAsync(preferences, helper, token);
            if (reply.Trim() != "stock-verified")
                throw new InvalidOperationException("Could not verify stock Iris and unmounted VRLink. The recovery lock remains in place.");
            // The Python owner uses this same file for its entire lifetime. Exclude a concurrent
            // start, then re-read the owner, failure and host journal before archiving anything.
            using var lease = File.Open(Path.Combine(_sessionDirectory, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (ReadStatus() != before) throw new InvalidOperationException("The session changed during recovery. Check it again.");
            var archive = Path.Combine(_sessionDirectory, $"failed-handshake-{before.OwnerPid}-{Guid.NewGuid():N}.json");
            File.Move(Path.Combine(_sessionDirectory, "status.json"), archive, false);
        }
        finally { _gate.Release(); }
    }

    public async Task<Av1TrialSnapshot> StartAsync(FramePreferences preferences, SteamPaths steamPaths,
        string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 256 ||
            password.Contains('\r') || password.Contains('\n'))
            throw new ArgumentException("Enter the Frame administrator password.", nameof(password));
        if (!IsPackaged(out var packageError)) throw new InvalidOperationException(packageError);
        if (!FrameAddress.IsValid(preferences.SshHost) || (!UsesStock72 && preferences.SshHost != FrameAddress.DongleHost))
            throw new InvalidOperationException("Check the paired address in Frame connection.");
        if (!Path.IsPathFullyQualified(preferences.SshKey) || !File.Exists(preferences.SshKey) ||
            !Path.IsPathFullyQualified(preferences.SshKnownHosts) || !File.Exists(preferences.SshKnownHosts))
            throw new InvalidOperationException("Trusted SteamOS Devkit SSH key and known-hosts files are required.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = ReadStatus();
            if (before.Live || before.Orphaned || before.Stale)
                throw new InvalidOperationException(before.Message);
            if (before.State != "closed" && before.State != "not-started")
                throw new InvalidOperationException("The previous AV1 trial has not confirmed closure. Inspect the Frame before retrying.");

            Directory.CreateDirectory(_sessionDirectory);
            var configPath = Path.Combine(_sessionDirectory, "config-" + Guid.NewGuid().ToString("D") + ".json");
            var profile = UsesStock72 ? Profile : StreamProfile.Default(StreamCodec.Av1);
            if (!profile.Valid) throw new InvalidOperationException("Check the AV1 encoder options.");
            var config = new
            {
                protocol_version = 1,
                initial_codec = "AV1",
                steam_root = steamPaths.SteamRoot,
                steamvr_root = steamPaths.SteamVrRoot,
                ssh_host = preferences.SshHost,
                ssh_key = Path.GetFullPath(preferences.SshKey),
                ssh_known_hosts = Path.GetFullPath(preferences.SshKnownHosts),
                target_mbps = TrialTargetMbps,
                live_bandwidth = UsesStock72,
                automatic_bandwidth = profile.Automatic,
                manual_mbps = profile.ManualMbps,
                allow_multiple_links = profile.MultipleLinks,
                gop_seconds = profile.GopSeconds,
                preset = profile.Preset,
                vbv_frames = profile.VbvFrames,
                multipass = profile.MultiPass,
                cbr = profile.RateControl == "cbr" ? 1 : 0,
                output_bit_depth = TrialOutputDepth,
                fps = TrialFps
            };
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(config), cancellationToken)
                .ConfigureAwait(false);

            var python = Path.Combine(_runtimeDirectory, "python.exe");
            var supervisor = Path.Combine(_packageDirectory, "codec_supervisor.py");
            var info = new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _packageDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add(supervisor);
            info.ArgumentList.Add("--service");
            info.ArgumentList.Add("--session-dir");
            info.ArgumentList.Add(_sessionDirectory);
            info.ArgumentList.Add("--config");
            info.ArgumentList.Add(configPath);
            _ownedProcess?.Dispose();
            _ownedProcess = Process.Start(info) ?? throw new InvalidOperationException("The AV1 trial companion did not start.");
            _ = DrainAsync(_ownedProcess.StandardOutput);
            _ = DrainAsync(_ownedProcess.StandardError);
            try
            {
                await _ownedProcess.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { password }))
                    .ConfigureAwait(false);
                await _ownedProcess.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw new InvalidOperationException("AV1 authentication could not be submitted. The password was not saved.");
            }
            finally
            {
                _ownedProcess.StandardInput.Close();
                password = "";
            }
            return await WaitForAsync(_ownedProcess.Id, ready: true, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            password = "";
            _gate.Release();
        }
    }

    public async Task<Av1TrialSnapshot> CloseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var status = ReadStatus();
            if (status.State == "closed" || status.State == "not-started") return status;
            if (!status.Live) throw new InvalidOperationException(status.Message);
            var id = Guid.NewGuid().ToString("D");
            var directory = Path.Combine(_sessionDirectory, "requests");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "request-" + id + ".json");
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            {
                protocol_version = 1, id, action = "close"
            }), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, false);
            return await WaitForAsync(status.OwnerPid, ready: false, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public void RequestCloseNoWait()
    {
        try
        {
            var status = ReadStatus();
            if (!status.Live) return;
            var id = Guid.NewGuid().ToString("D");
            var directory = Path.Combine(_sessionDirectory, "requests");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "request-" + id + ".json");
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                protocol_version = 1, id, action = "close"
            }));
            File.Move(temporary, path, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The supervised session still has its own bounded expiry and rollback path.
        }
    }

    private async Task<Av1TrialSnapshot> WaitForAsync(int ownerPid, bool ready, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = ReadStatus();
            if (status.OwnerPid == ownerPid)
            {
                if (ready && status.State == "ready") return status;
                if (ready && status.State == "closed") throw new InvalidOperationException(status.Message);
                if (!ready && status.State == "closed" && !ProcessMatchesOwner(ownerPid, status.OwnerCreatedEpoch))
                    return status;
                if (status.State == "error")
                    throw new InvalidOperationException(status.Message);
            }
            if (_ownedProcess is { HasExited: true } && status.State != "closed")
                throw new InvalidOperationException("AV1 companion exited before confirming the requested state. Check the session status and Frame rollback.");
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException(ready
            ? "The AV1 trial did not reach a verified streaming state. Check its status and the Frame rollback before retrying."
            : "The AV1 trial has not confirmed stock HEVC restoration. Leave SteamVR closed and inspect the Frame before retrying.");
    }

    private static bool ProcessMatchesOwner(int pid, double createdEpoch)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            var actual = new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() / 1000.0;
            return Math.Abs(actual - createdEpoch) <= 2;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                      System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try { await reader.ReadToEndAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }
}

internal sealed record Av1TrialSnapshot(
    string State, string ActiveCodec, string Message, int OwnerPid, double OwnerCreatedEpoch,
    int TargetMbps, int Fps, bool Live, bool Orphaned, bool Stale, bool LiveBandwidth = false, bool CanCheckFrame = false)
{
    public bool Busy => Live && State is "starting" or "switching";
    public static Av1TrialSnapshot NotStarted { get; } =
        new("not-started", "Unknown", "No AV1 trial has been started.", 0, 0,
            Av1TrialController.TargetMbps, Av1TrialController.Fps, false, false, false);
}





