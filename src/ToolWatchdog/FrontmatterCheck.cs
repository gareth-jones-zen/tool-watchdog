using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BackgroundTools.Frontmatter;

namespace ToolWatchdog;

/// <summary>A header line that doesn't read, as a [[frontmatter]] check reports it: the file (as shown), the line, what's
/// wrong, and the line as it should be when there's an obvious fix.</summary>
public sealed record FrontmatterFinding(string File, int Line, string What, string? Fixed);

/// <summary>What [[frontmatter]] read last time (0.8.0): each file's size, time and result, so a pass reads only the files
/// that changed. Saved by `run` beside the state file; `check` uses it without writing it. Only the files seen in this
/// pass are saved, so one deleted or no longer matched is forgotten.</summary>
public sealed class FrontmatterCache
{
    internal sealed record Entry(long Size, long Ticks, bool Header, IReadOnlyList<(int Line, string What, string? Fixed)> Problems);

    private readonly Dictionary<string, Entry> before;
    private readonly Dictionary<string, Entry> seen = new(StringComparer.OrdinalIgnoreCase);

    public FrontmatterCache() : this(new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase))
    {
    }

    private FrontmatterCache(Dictionary<string, Entry> before) => this.before = before;

    /// <summary>How many files this pass actually read (the rest came from the cache).</summary>
    public int Read { get; private set; }

    internal Entry Get(string path, long size, long ticks, Func<Entry> read)
    {
        if (!(before.TryGetValue(path, out var entry) && entry.Size == size && entry.Ticks == ticks))
        {
            entry = read();
            Read++;
        }
        seen[path] = entry;
        return entry;
    }

    /// <summary>The cache file, or an empty cache if it's missing or can't be read.</summary>
    public static FrontmatterCache Load(string path)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject root && root["files"] is JsonObject files)
                foreach (var (file, node) in files)
                {
                    if (node is not JsonObject e || e["size"]?.GetValue<long>() is not { } size || e["time"]?.GetValue<long>() is not { } ticks)
                        continue;
                    var problems = (e["problems"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(p => (p["line"]?.GetValue<int>() ?? 0, p["what"]?.GetValue<string>() ?? "", p["fixed"]?.GetValue<string>()))
                        .ToList();
                    entries[file] = new Entry(size, ticks, e["header"]?.GetValue<bool>() ?? false, problems);
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                          or InvalidOperationException or FormatException)
        {
            entries.Clear();
        }
        return new FrontmatterCache(entries);
    }

    /// <summary>The files seen in this pass, written through a temporary file. A failure is ignored: the next pass just
    /// reads every file again.</summary>
    public void Save(string path)
    {
        try
        {
            var files = new JsonObject();
            foreach (var (file, e) in seen.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
            {
                var problems = new JsonArray();
                foreach (var (line, what, fix) in e.Problems)
                    problems.Add((JsonNode)new JsonObject { ["line"] = line, ["what"] = what, ["fixed"] = fix });
                files[file] = new JsonObject { ["size"] = e.Size, ["time"] = e.Ticks, ["header"] = e.Header, ["problems"] = problems };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, new JsonObject { ["version"] = 1, ["files"] = files }.ToJsonString(), new UTF8Encoding(false));
            WinBackground.AtomicFile.Replace(temp, path, "tool-watchdog's frontmatter cache");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public static partial class Checks
{
    /// <summary>OneDrive's (or any cloud provider's) online-only file: reading it would download it.</summary>
    private const FileAttributes OnlineOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;   // RECALL_ON_OPEN, RECALL_ON_DATA_ACCESS

    /// <summary>A [[frontmatter]] (0.8.0): every markdown file the patterns match (less the excluded) whose header doesn't
    /// read, by background-tools-lib's Frontmatter.Check, the same check the hook and the fixer use. Only files changed
    /// since the cache are read; online-only files are skipped, so a pass never starts a download.</summary>
    public static Check Frontmatter(Config config, FrontmatterRule rule, FrontmatterCache cache)
    {
        var check = new Check { Kind = "frontmatter", Name = rule.Name };
        var excludes = rule.Exclude.Select(ExcludePattern).ToList();
        var files = rule.Files.SelectMany(p => Glob(p, recursive: true)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !excludes.Any(x => x.IsMatch(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        int count = 0, headers = 0, skipped = 0;
        var broken = new List<(string Shown, IReadOnlyList<(int Line, string What, string? Fixed)> Problems)>();
        foreach (var file in files)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(file);
                if (!info.Exists)
                    continue;   // a folder named like a file, or gone since it was listed
                if ((info.Attributes & OnlineOnly) != 0)
                {
                    skipped++;
                    continue;
                }
                var entry = cache.Get(file, info.Length, info.LastWriteTimeUtc.Ticks, () =>
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var problems = BackgroundTools.Frontmatter.Frontmatter.Check(text);
                    return new FrontmatterCache.Entry(info.Length, info.LastWriteTimeUtc.Ticks, HasHeader(text),
                        problems.Select(p => (p.Line, p.What, p.Fixed)).ToList());
                });
                count++;
                if (entry.Header)
                    headers++;
                if (entry.Problems.Count > 0)
                    broken.Add((Shown(config, file), entry.Problems));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped++;   // in use or gone: the next pass sees it
            }
        }
        check.Findings = broken.SelectMany(b => b.Problems.Select(p => new FrontmatterFinding(b.Shown, p.Line, p.What, p.Fixed))).ToList();
        check.Counted = count;
        check.Headers = headers;
        var counted = $"{Check.Plural(N(count), "file")}, {N(headers)} with a header";
        var skippedText = skipped > 0 ? $"; {N(skipped)} not read (online-only or in use)" : "";
        if (broken.Count == 0)
        {
            check.Detail = count == 0 && skipped == 0 ? "no files" : $"{counted}, all read{skippedText}";
            return check;
        }
        check.Stale = true;
        string Named((string Shown, IReadOnlyList<(int Line, string What, string? Fixed)> Problems) b) =>
            $"{b.Shown} line {b.Problems[0].Line} ({b.Problems[0].What}" + (b.Problems.Count > 1 ? $", and {b.Problems.Count - 1} more" : "") + ")";
        check.Detail = (broken.Count == 1 ? "1 file doesn't read: " : $"{N(broken.Count)} files don't read: ") +
                       string.Join("; ", broken.Take(5).Select(Named)) + (broken.Count > 5 ? $"; and {N(broken.Count - 5)} more" : "") +
                       (rule.Fix is { } fix ? $". Fix: {fix}" : "");
        return check;
    }

    /// <summary>Whether a text starts with a header's opening <c>---</c> (after any BOM).</summary>
    internal static bool HasHeader(string text)
    {
        if (text.StartsWith('﻿'))
            text = text[1..];
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).TrimEnd() == "---";
    }

    /// <summary>An exclude pattern as a test of a full path: ** any depth (including none), * and ? within a folder, case
    /// ignored; a match also excludes everything below it, so "archive" and "archive/**" are the same.</summary>
    internal static Regex ExcludePattern(string pattern)
    {
        var full = Path.GetFullPath(pattern.Replace('/', '\\'));
        var regex = new StringBuilder("^");
        for (var i = 0; i < full.Length; i++)
        {
            if (full[i] == '*' && i + 1 < full.Length && full[i + 1] == '*')
            {
                if (i + 2 < full.Length && full[i + 2] == '\\')
                {
                    regex.Append(@"(?:.*\\)?");
                    i += 2;
                }
                else
                {
                    regex.Append(".*");
                    i++;
                }
            }
            else if (full[i] == '*')
                regex.Append(@"[^\\]*");
            else if (full[i] == '?')
                regex.Append(@"[^\\]");
            else
                regex.Append(Regex.Escape(full[i].ToString()));
        }
        regex.Append(@"(?:\\.*)?$");
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}
