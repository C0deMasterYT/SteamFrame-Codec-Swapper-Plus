using System.Text.Json;
using System.Text.Json.Nodes;
using SteamFrame.Core;

namespace CodecSwapper;

/// <summary>Durable, per-key undo for changes outside the two codec supervisors.
/// Only the first value is saved. Each new write updates the expected value,
/// so edits made later in Steam Link survive the restore.</summary>
public sealed class SteamLinkRestore(string config, string journal)
{
    private const string Section = "driver_vrlink";
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "targetBandwidth", "recommendedBandwidthMbit", "automaticBandwidth", "allowMultipleLinks",
        "automaticStreamFormatWidth", "streamFormatWidth", "useSharpening", "sharpeningStrength",
        "enableQoS", "showAdvancedGraphs"
    };
    private readonly object _gate = new();
    public bool Pending => File.Exists(journal);

    private static JsonObject Parse(string text) => JsonNode.Parse(text, documentOptions:
        new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
        ?? throw new InvalidDataException("Expected a settings object. The file was left untouched.");

    private static bool Scalar(JsonNode? node) => node?.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private JsonObject ReadLog()
    {
        if (!Pending) return new JsonObject { ["config"] = Path.GetFullPath(config), ["keys"] = new JsonObject() };
        var log = Parse(File.ReadAllText(journal));
        if (!string.Equals(log["config"]?.GetValue<string>(), Path.GetFullPath(config), StringComparison.OrdinalIgnoreCase)
            || log["keys"] is not JsonObject keys)
            throw new InvalidDataException("The recovery record does not match this Steam installation.");
        foreach (var (key, value) in keys)
        {
            if (!Allowed.Contains(key) || value is not JsonObject entry || entry["had"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ||
                !entry.ContainsKey("original") || !Scalar(entry["expected"]) ||
                (entry["original"] != null && !Scalar(entry["original"])) ||
                (entry.ContainsKey("previous") && !Scalar(entry["previous"])))
                throw new InvalidDataException("Invalid Steam Link recovery record.");
        }
        return log;
    }

    private static void AtomicWrite(string path, JsonObject data, Action? beforeReplace = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            beforeReplace?.Invoke();
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Record(IReadOnlyDictionary<string, object?> changes, bool temporaryCodec = false)
    {
        lock (_gate)
        {
            var log = ReadLog();
            var keys = log["keys"]!.AsObject();
            var configRoot = File.Exists(config) ? Parse(File.ReadAllText(config)) : new JsonObject();
            var section = configRoot[Section]?.AsObject();
            foreach (var (key, value) in changes)
            {
                if (!Allowed.Contains(key) || value is not (int or bool or double or float))
                    throw new InvalidDataException("Unexpected Steam Link setting: " + key);
                if (keys[key] is not JsonObject entry)
                {
                    entry = new JsonObject { ["had"] = section?.ContainsKey(key) == true,
                        ["original"] = section?[key]?.DeepClone() };
                    keys[key] = entry;
                }
                if (entry["original"] != null && !Scalar(entry["original"]))
                    throw new InvalidDataException("Unexpected value in Steam Link settings for " + key);
                // The AV1 supervisor may already have put the preceding HEVC or
                // H.264 value back by the time we close the desktop application.
                if (temporaryCodec && entry["expected"] != null && !entry.ContainsKey("previous"))
                    entry["previous"] = entry["expected"]!.DeepClone();
                if (!temporaryCodec) entry.Remove("previous");
                entry["expected"] = JsonSerializer.SerializeToNode(value);
            }
            AtomicWrite(journal, log);
        }
    }

    public void RecordTarget(int mbps) => Record(new Dictionary<string, object?>
        { ["targetBandwidth"] = (double)mbps, ["recommendedBandwidthMbit"] = mbps });

    public void RecordWidth(int width, bool temporaryCodec = false, bool held = false)
    {
        Record(new Dictionary<string, object?> { ["automaticStreamFormatWidth"] = false, ["streamFormatWidth"] = width }, temporaryCodec);
        // The hook writes the capped value now and the requested one when it releases the stream.
        if (held && width > StreamWidth.H264Limit)
            Record(new Dictionary<string, object?> { ["streamFormatWidth"] = StreamWidth.H264Limit }, temporaryCodec: true);
    }

    private static bool Same(JsonNode? a, JsonNode? b)
    {
        if (JsonNode.DeepEquals(a, b)) return true;
        // SteamVR writes floats even for integer bandwidth targets.
        return a is JsonValue av && b is JsonValue bv && av.TryGetValue<double>(out var x) &&
            bv.TryGetValue<double>(out var y) && Math.Abs(x - y) < 0.000001;
    }

    public void Restore(Func<bool> running, string widthFile)
    {
        lock (_gate)
        {
            if (!Pending && !File.Exists(widthFile)) return;
            void RequireStopped()
            {
                if (running()) throw new InvalidOperationException("SteamVR is still running. Close it before restoring settings.");
            }
            RequireStopped();
            var log = ReadLog();
            var keys = log["keys"]!.AsObject();
            var width = StreamWidth.ReadRestore(widthFile);
            if (File.Exists(widthFile) && (width is null || width.Value.Automatic is not (0 or 1)))
                throw new InvalidDataException("The saved H.264 width is unreadable. It was retained.");
            // A previous build may have left the native hook's width record without a desktop journal.
            if (width is { } saved)
            {
                keys["streamFormatWidth"] ??= new JsonObject { ["had"] = true, ["original"] = saved.Width, ["expected"] = Math.Min(saved.Width, StreamWidth.H264Limit) & ~31 };
                keys["automaticStreamFormatWidth"] ??= new JsonObject { ["had"] = true, ["original"] = saved.Automatic == 1, ["expected"] = false };
            }
            if (!File.Exists(config) && width == null && keys.All(pair => pair.Value!["had"]!.GetValue<bool>() == false))
            {
                File.Delete(journal);
                return;
            }
            var source = File.ReadAllText(config);
            var root = Parse(source);
            var section = root[Section]?.AsObject();
            bool changed = false;
            if (section != null)
            {
                foreach (var (key, item) in keys)
                {
                    var entry = item!.AsObject();
                    if (!section.TryGetPropertyValue(key, out var current)) continue;
                    if (!Same(current, entry["expected"]) &&
                        !(entry.ContainsKey("previous") && Same(current, entry["previous"])) &&
                        !(key == "streamFormatWidth" && width is { } prior && Same(current, JsonValue.Create((double)(Math.Min(prior.Width, StreamWidth.H264Limit) & ~31))))) continue;
                    if (entry["had"]!.GetValue<bool>())
                    {
                        if (Same(current, entry["original"])) continue;
                        section[key] = entry["original"]?.DeepClone();
                    }
                    else section.Remove(key);
                    changed = true;
                }
            }
            if (changed)
            {
                AtomicWrite(config, root, () =>
                {
                    RequireStopped();
                    if (File.ReadAllText(config) != source) throw new IOException("SteamVR settings changed during restore. Retry.");
                });
                if (!JsonNode.DeepEquals(root, Parse(File.ReadAllText(config))))
                    throw new IOException("Restored SteamVR settings could not be verified.");
            }
            RequireStopped();
            if (width.HasValue) File.Delete(widthFile);
            if (Pending) File.Delete(journal);
        }
    }
}
