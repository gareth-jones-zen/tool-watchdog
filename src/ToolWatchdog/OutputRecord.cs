using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ToolWatchdog;

/// <summary>What the [[output]] checks remember between passes (0.11.0): when each output was first checked, and whether
/// a file has ever been found for it. An output nothing has produced yet is "not started", not stale, for its own limit
/// from that first check; one found once and then gone is stale at once, as before. Kept beside the state file
/// (<c>&lt;state&gt;-outputs.json</c>), read and written by both `check` and `run`, so the briefing and the scheduled
/// pass agree. Entries no longer in the settings are dropped when it's saved.</summary>
public sealed class OutputRecord
{
    internal sealed record Entry(DateTime FirstChecked, bool Started);

    private const string Format = "yyyy-MM-ddTHH:mm:ss";

    private readonly Dictionary<string, Entry> entries;
    private bool changed;

    public OutputRecord() : this(new Dictionary<string, Entry>(StringComparer.Ordinal))
    {
    }

    private OutputRecord(Dictionary<string, Entry> entries) => this.entries = entries;

    /// <summary>The record, or an empty one if the file is missing or doesn't read (every output then starts again).</summary>
    public static OutputRecord Load(string path)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject root)
                foreach (var (name, node) in root)
                    if (node is JsonObject e && e["first_checked"] is JsonValue fv && fv.TryGetValue<string>(out var text)
                        && DateTime.TryParseExact(text, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var first))
                        entries[name] = new Entry(first, e["started"] is JsonValue sv && sv.TryGetValue<bool>(out var started) && started);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                          or InvalidOperationException or FormatException)
        {
            entries.Clear();
        }
        return new OutputRecord(entries);
    }

    /// <summary>An output seen in this pass: its first check is kept (or is now), and it's started once a file is found.</summary>
    internal Entry Seen(string name, DateTime now, bool found)
    {
        var before = entries.GetValueOrDefault(name);
        var entry = new Entry(before?.FirstChecked ?? now, (before?.Started ?? false) || found);
        if (entry != before)
        {
            entries[name] = entry;
            changed = true;
        }
        return entry;
    }

    /// <summary>Saves the outputs still in the settings, through a temporary file, when anything changed. False when it
    /// couldn't be written: the not-started outputs then fall back to stale (a first check that can't be kept would give
    /// them their grace for ever).</summary>
    public bool Save(string path, IEnumerable<string> names)
    {
        var keep = names.ToHashSet(StringComparer.Ordinal);
        var dropped = entries.Keys.Where(k => !keep.Contains(k)).ToList();
        foreach (var name in dropped)
            entries.Remove(name);
        if (!changed && dropped.Count == 0)
            return true;
        try
        {
            var root = new JsonObject();
            foreach (var (name, e) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
                root[name] = new JsonObject { ["first_checked"] = e.FirstChecked.ToString(Format, CultureInfo.InvariantCulture), ["started"] = e.Started };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            using (var stream = File.Create(temp))
            using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
                root.WriteTo(writer);
            WinBackground.AtomicFile.Replace(temp, path, "tool-watchdog's record of outputs first checked");
            changed = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
