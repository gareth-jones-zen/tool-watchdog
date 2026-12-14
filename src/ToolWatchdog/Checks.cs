using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PyCompat;
using Tomlyn.Model;
using WinBackground;

namespace ToolWatchdog;

/// <summary>One check's result. Key orders follow the Python original's dictionaries, so --json reads the same.</summary>
public sealed class Check
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public string Tool { get; init; } = "";
    public bool Stale { get; set; }
    public bool Skipped { get; set; }

    /// <summary>An output that's a write, while its tool is paused (0.10.0): never stale, and shown as "paused".</summary>
    public bool Paused { get; set; }

    /// <summary>An output nothing has produced yet (0.11.0): false, both while it's "not started" (skipped) and once its
    /// time to start has passed (stale). Null otherwise.</summary>
    public bool? Started { get; set; }
    public bool HasNewest { get; set; }
    public DateTime? Newest { get; set; }
    public string? File { get; set; }
    public string Detail { get; set; } = "";

    /// <summary>A size check's measure (0.4.0): lines and characters across its files, and the files, as shown.</summary>
    public long? Lines { get; set; }
    public long? Chars { get; set; }
    public IReadOnlyList<string>? Files { get; set; }

    /// <summary>A frontmatter check's measure (0.8.0): the files checked, how many have a header, and each line that
    /// doesn't read.</summary>
    public int? Counted { get; set; }
    public int? Headers { get; set; }
    public IReadOnlyList<FrontmatterFinding>? Findings { get; set; }

    /// <summary>Passes in a row a problem must be seen on before it's raised, when the check has its own ([[git]]:
    /// 0.12.0); null for the settings' confirm_runs.</summary>
    public int? ConfirmRuns { get; init; }

    /// <summary>The key a problem is remembered by between runs.</summary>
    public string Key => $"{Kind}|{Name}";

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind, ["name"] = Name, ["tool"] = Tool, ["stale"] = Stale, ["skipped"] = Skipped };
        if (Paused)
            json["paused"] = true;
        if (Started is { } started)
            json["started"] = started;
        if (HasNewest)
            json["newest"] = Newest is { } n ? n.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) : null;
        if (File is not null)
            json["file"] = File;
        if (Kind == "size")
        {
            json["lines"] = Lines;
            json["chars"] = Chars;
            json["files"] = new JsonArray([.. (Files ?? []).Select(f => (JsonNode?)f)]);
        }
        if (Kind == "frontmatter")
        {
            json["files"] = Counted;
            json["headers"] = Headers;
            json["broken"] = new JsonArray([.. (Findings ?? []).Select(f => (JsonNode?)new JsonObject
            {
                ["file"] = f.File, ["line"] = f.Line, ["what"] = f.What, ["fixed"] = f.Fixed,
            })]);
        }
        json["detail"] = Detail;
        return json;
    }

    /// <summary>An age as hours and minutes (0.3.0; "1.1 hours" read oddly): "1h 03m", "45m", "26h 10m".</summary>
    internal static string Age(TimeSpan age)
    {
        var minutes = Math.Max(0, (int)Math.Round(age.TotalMinutes));
        return minutes >= 60 ? $"{minutes / 60}h {minutes % 60:00}m" : $"{minutes}m";
    }

    /// <summary>"1 hour", "2 hours", "1.5 hours": the settings' number as written, with its unit.</summary>
    internal static string Plural(string number, string unit) => number == "1" ? $"1 {unit}" : $"{number} {unit}s";

    /// <summary>One line: "STALE output Preps written: 3 working day(s) old (expected within 2)  [meeting-preps]".</summary>
    public string Line()
    {
        var mark = Skipped ? "-" : Paused ? "paused" : Stale ? "STALE" : "ok";
        mark = mark.Length >= 6 ? mark + " " : mark;
        var where = Stale && Tool.Length > 0 && Kind == "output" ? $"  [{Tool}]" : "";
        var kind = Kind.Length < 7 ? $"{Kind,-7}" : Kind + " ";   // "frontmatter" is longer than the column
        return $"{mark,-6}{kind}{Name}: {Detail}{where}";
    }
}

/// <summary>Where a task was found (0.8.0): in this user's task folder (<c>\right-hand\&lt;username&gt;\</c>, or
/// RIGHT_HAND_TASK_FOLDER), or only in Task Scheduler's root, where tasks were registered before.</summary>
public enum TaskPlace
{
    Folder,
    Root,
}

/// <summary>A task's state as Task Scheduler reports it: Ready, Running, Disabled..., when it last ran (while it's running,
/// when this run started), the result, its description, and its execution time limit (0.8.0; null for none, as a
/// watcher has). Place says where it was found; Root is a second task of the same name in the root, when the folder
/// has one too.</summary>
public sealed record TaskInfo(string State, DateTime? Last, long Result, string? Description = null, TimeSpan? TimeLimit = null,
    TaskPlace Place = TaskPlace.Folder, TaskInfo? Root = null);

/// <summary>An event in the System log the sleep guard reads (0.9.0): Kernel-Power 506 (entering Modern Standby) or 42
/// (entering sleep), or Kernel-General 12 (the system starting).</summary>
public sealed record PowerEvent(DateTime At, string Provider, int Id)
{
    public const string KernelPower = "Microsoft-Windows-Kernel-Power";
    public const string KernelGeneral = "Microsoft-Windows-Kernel-General";

    public bool IsSleep => Provider.Equals(KernelPower, StringComparison.OrdinalIgnoreCase) && Id is 506 or 42;
    public bool IsStart => Provider.Equals(KernelGeneral, StringComparison.OrdinalIgnoreCase) && Id == 12;
}

/// <summary>The tasks as one read of Task Scheduler found them, and (0.9.0) what the System log said, read in the same
/// PowerShell call only when a stopped job was found: Power gives the events from a time on, or throws when the log
/// couldn't be read (or wasn't read that far back). Null when it wasn't read at all.</summary>
public sealed class TaskReadout : Dictionary<string, TaskInfo>
{
    public TaskReadout()
    {
    }

    public TaskReadout(IDictionary<string, TaskInfo> tasks) : base(tasks)
    {
    }

    public Func<DateTime, IReadOnlyList<PowerEvent>>? Power { get; init; }
}

public static partial class Checks
{
    /// <summary>Task Scheduler results that aren't failures: success, running, not yet run, terminated (0x41306: a
    /// watcher ended by a restart or logoff is fine; a job is checked as stopped, 0.9.0), queued (0x41325), a trigger
    /// refused because an instance was already running (0x800710E0: tasks registered to ignore a new instance record
    /// that), and already running (0x8004131F). 0.8.0 added the last three.</summary>
    public static readonly IReadOnlySet<long> TaskResults = new HashSet<long> { 0, 0x41301, 0x41303, Terminated, 0x41325, 0x800710E0, 0x8004131F };

    /// <summary>SCHED_S_TASK_TERMINATED: Task Scheduler ended the run before it finished, at its time limit or by hand
    /// (the result can't say which).</summary>
    public const long Terminated = 0x41306;

    /// <summary>The sleep guard's window starts this long before a stopped run started (0.9.0): on 4 Dec the standby
    /// event came 2-7 seconds before the runs it froze.</summary>
    public static readonly TimeSpan SleepLead = TimeSpan.FromMinutes(1);

    /// <summary>The reserved key the task script puts the System log's answer under: a colon can't be in a task's name.</summary>
    internal const string PowerKey = ":power";

    /// <summary>How long a task may sit Queued (0.8.0). Task Scheduler doesn't record when it was queued, so this is
    /// measured from the start of its last run.</summary>
    public static readonly TimeSpan QueuedLimit = TimeSpan.FromMinutes(30);

    public const string EnvTaskFolder = WinBackground.TaskFolder.OverrideVariable;

    /// <summary>This user's task folder (0.8.0): RIGHT_HAND_TASK_FOLDER if set, else <c>\right-hand\&lt;username&gt;\</c>,
    /// always with a leading and trailing backslash. Worked out by background-tools-lib's <c>TaskFolder.For</c>, the
    /// same code the tools register their tasks with, so the watchdog looks where they put them; the user name is the
    /// process's own (<c>Environment.UserName</c>, as the library's <c>TaskFolder.Current</c>) unless a test gives one.</summary>
    public static string TaskFolder(Func<string, string?> env, string? userName = null) =>
        WinBackground.TaskFolder.For(env(EnvTaskFolder), userName ?? System.Environment.UserName);

    [GeneratedRegex(@"^(\d{4}[-/]\d{2}[-/]\d{2}[ T]\d{2}:\d{2}:\d{2})", RegexOptions.CultureInvariant)]
    private static partial Regex Stamp();   // doc-filer writes 2026/11/10

    [GeneratedRegex(@"(20\d{2})-(\d{2})(?:-(\d{2}))?", RegexOptions.CultureInvariant)]
    private static partial Regex NameDate();

    /// <summary>Every check, in the settings' order: the pause file (when pause_file is set), outputs, logs, sizes, ages,
    /// frontmatter, git, then tasks. The frontmatter cache, when given, saves reading files that haven't changed (a fresh one
    /// reads them all). The pause file is read once a pass. The output record, when given (0.11.0), lets an output nothing
    /// has produced yet read "not started" for its own limit; without one, nothing found is stale at once.</summary>
    public static List<Check> Run(Config config, DateTime now, Func<IReadOnlyList<string>, IReadOnlyDictionary<string, TaskInfo>> taskInfo,
        FrontmatterCache? cache = null, OutputRecord? record = null)
    {
        var pause = Pause.Read(config.PauseFile);
        var checks = new List<Check>();
        if (config.PauseFile is not null)
            checks.Add(PauseCheck(pause, now));
        checks.AddRange(config.Outputs.Select(r => Output(config, r, now, pause, record)));
        checks.AddRange(config.Logs.Select(r => Log(config, r, now)));
        checks.AddRange(config.Sizes.Select(r => Size(config, r)));
        checks.AddRange(config.Ages.Select(r => Age(config, r, now)));
        cache ??= new FrontmatterCache();
        checks.AddRange(config.Frontmatters.Select(r => Frontmatter(config, r, cache)));
        checks.AddRange(config.Gits.Select(Git));
        if (config.Tasks is { Names.Count: > 0 } tasks)
            checks.AddRange(Tasks(tasks, now, taskInfo));
        return checks;
    }

    /// <summary>Every check, as `check` and `run` make them (0.11.0): with the output record beside the state file, read
    /// and saved here. If it can't be saved, an output that would read "not started" is stale, as before 0.11.0, and its
    /// line says why.</summary>
    public static List<Check> RunRecorded(Config config, DateTime now, Func<IReadOnlyList<string>, IReadOnlyDictionary<string, TaskInfo>> taskInfo,
        FrontmatterCache? cache = null)
    {
        if (config.Outputs.Count == 0)
            return Run(config, now, taskInfo, cache);
        var record = OutputRecord.Load(config.OutputsFile);
        var checks = Run(config, now, taskInfo, cache, record);
        if (!record.Save(config.OutputsFile, config.Outputs.Select(o => o.Name)))
            foreach (var check in checks.Where(c => c is { Kind: "output", Started: false, Skipped: true }))
            {
                check.Skipped = false;
                check.Stale = true;
                check.Detail = "nothing found (the record of when outputs were first checked couldn't be saved, so it isn't given time to start)";
            }
        return checks;
    }

    /// <summary>Weekdays after start, up to and including end.</summary>
    public static int WorkingDaysBetween(DateOnly start, DateOnly end)
    {
        var days = 0;
        for (var day = start; day < end;)
        {
            day = day.AddDays(1);
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days++;
        }
        return days;
    }

    // ---- outputs --------------------------------------------------------------------------------------------------

    /// <summary>An [[output]] inside its from/until: the newest product's age against the limit. Nothing found is stale,
    /// unless (0.11.0, with the record) nothing has ever been found: then it's "not started" until the entry's own limit
    /// has passed since it was first checked, and stale after that. A paused tool's write keeps the paused rule.</summary>
    public static Check Output(Config config, OutputRule rule, DateTime now, Pause? pause = null, OutputRecord? record = null)
    {
        var check = new Check { Kind = "output", Name = rule.Name, Tool = rule.Tool };
        var today = DateOnly.FromDateTime(now);
        if ((rule.From is { } from && today < DateOnly.Parse(from, CultureInfo.InvariantCulture)) ||
            (rule.Until is { } until && today >= DateOnly.Parse(until, CultureInfo.InvariantCulture)))
        {
            check.Skipped = true;
            check.Detail = $"not checked now (from {rule.From ?? "-"} until {rule.Until ?? "-"})";
            return check;
        }
        var (when, path) = Newest(rule);
        // A write (0.10.0): while its tool is paused, the product can't be fresh, and that's no fault.
        var at = new DateTimeOffset(now);
        var gate = rule.Writes && pause is not null ? pause.For(rule.Tool, at) : null;
        string Paused(string detail)
        {
            check.Paused = true;
            check.Stale = false;
            return (gate!.Problem is not null ? "paused (the pause file can't be read)" : gate.Describe(at)!) + "; " + detail;
        }
        if (when is not { } newest)
        {
            check.Stale = true;
            if (gate is { Paused: true })
                check.Detail = Paused("nothing found");
            else if (record?.Seen(rule.Name, now, found: false) is { Started: false } entry)
                NotStarted(check, rule.Limit, entry.FirstChecked, now);
            else
                check.Detail = "nothing found";
            return check;
        }
        record?.Seen(rule.Name, now, found: true);
        check.HasNewest = true;
        check.Newest = newest;
        check.File = Shown(config, path!);
        // After a pause, the product's age counts from when the pause ended: the tool writes again at its next run.
        var counted = newest;
        var old = " old";
        if (rule.Writes && pause is not null && gate is not { Paused: true } && PauseEnded(pause, rule.Tool, newest, now) is { } ended)
        {
            counted = ended;
            old = $" since the pause ended {ended.ToString(ended.Date == now.Date ? "HH:mm" : "ddd d MMM HH:mm", CultureInfo.InvariantCulture)}";
        }
        switch (rule.Limit.Unit)
        {
            case "hours":
                var hours = (now - counted).TotalHours;
                check.Stale = hours > rule.Limit.Value;
                check.Detail = $"{Check.Age(now - counted)}{old} (expected within {Check.Plural(rule.Limit.Text, "hour")})";
                break;
            case "working_days":
                var working = WorkingDaysBetween(DateOnly.FromDateTime(counted), today);
                check.Stale = working > rule.Limit.Value;
                check.Detail = $"{Check.Plural(working.ToString(CultureInfo.InvariantCulture), "working day")}{old} (expected within {Check.Plural(rule.Limit.Text, "working day")})";
                break;
            default:
                var days = today.DayNumber - DateOnly.FromDateTime(counted).DayNumber;
                check.Stale = days > rule.Limit.Value;
                check.Detail = $"{Check.Plural(days.ToString(CultureInfo.InvariantCulture), "day")}{old} (expected within {Check.Plural(rule.Limit.Text, "day")})";
                break;
        }
        if (gate is { Paused: true })
            check.Detail = Paused(check.Detail);
        return check;
    }

    /// <summary>An output nothing has ever produced (0.11.0): "not started yet" (skipped, not a problem) while the time
    /// since its first check is within its limit, counted as the limit is; stale after that.</summary>
    private static void NotStarted(Check check, Limit limit, DateTime first, DateTime now)
    {
        check.Started = false;
        var unit = limit.Unit switch { "hours" => "hour", "working_days" => "working day", _ => "day" };
        var within = Check.Plural(limit.Text, unit);
        var (today, since) = (DateOnly.FromDateTime(now), DateOnly.FromDateTime(first));
        var over = limit.Unit switch
        {
            "hours" => (now - first).TotalHours > limit.Value,
            "working_days" => WorkingDaysBetween(since, today) > limit.Value,
            _ => today.DayNumber - since.DayNumber > limit.Value,
        };
        var at = first.ToString(limit.Unit == "hours" ? (first.Date == now.Date ? "HH:mm" : "ddd d MMM HH:mm") : "ddd d MMM", CultureInfo.InvariantCulture);
        check.Stale = over;
        check.Skipped = !over;
        check.Detail = over ? $"nothing found since first checked {at} (expected within {within})"
            : $"not started yet (first checked {at}; a problem after {within})";
    }

    // ---- the pause (0.10.0) -----------------------------------------------------------------------------------------

    /// <summary>The pause file reads: a broken one holds every tool's writes, by hand too, so it's a problem; a pause in
    /// force is said, not raised (the session briefing counts its days).</summary>
    public static Check PauseCheck(Pause pause, DateTime now)
    {
        var check = new Check { Kind = "pause", Name = "Pause file", Tool = "right-hand" };
        if (pause.Problem is { } problem)
        {
            check.Stale = true;
            check.Detail = $"{problem}: every tool's writes are held until it reads; `right-hand resume` rewrites it";
            return check;
        }
        var at = new DateTimeOffset(now);
        var active = pause.Active(at);
        check.Detail = active.Count == 0 ? "reads; nothing paused"
            : "reads; " + string.Join("; ", active.Select(a => new PauseGate(a.Scope, true, a.Entry.Hard, a.Scope, a.Entry, null).Describe(at)));
        return check;
    }

    /// <summary>The end of the latest pause over the tool (its own or all) that ended after the product was written and
    /// before now: from the history, or a pause whose until has passed but that no write has moved there yet. Null: none.</summary>
    internal static DateTime? PauseEnded(Pause pause, string tool, DateTime newest, DateTime now)
    {
        var ends = new List<DateTimeOffset>();
        bool Mine(string scope) => PauseState.IsAll(scope) || string.Equals(scope, tool, StringComparison.OrdinalIgnoreCase);
        ends.AddRange(pause.State.History.Where(w => Mine(w.Scope) && w.To is not null).Select(w => w.To!.Value));
        if (pause.State.All is { Until: { } allEnd })
            ends.Add(allEnd);
        if (pause.State.Tools.TryGetValue(tool, out var own) && own.Until is { } ownEnd)
            ends.Add(ownEnd);
        var local = ends.Select(e => e.LocalDateTime).Where(e => e > newest && e <= now).ToList();
        return local.Count > 0 ? local.Max() : null;
    }

    /// <summary>A file as a check shows it: relative to root when it's under it, otherwise in full.</summary>
    internal static string Shown(Config config, string path) =>
        path.StartsWith(config.Root, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(config.Root, path) : path;

    /// <summary>The newest product's time and file, across the rule's patterns (the first found wins a tie).</summary>
    public static (DateTime? When, string? Path) Newest(OutputRule rule)
    {
        (DateTime When, string Path)? best = null;
        foreach (var file in rule.Files.SelectMany(p => Glob(p)))
        {
            DateTime? when = null;
            if (rule.Date == "name")
            {
                var m = NameDate().Match(Path.GetFileName(file));
                if (m.Success && DateOnly.TryParseExact($"{m.Groups[1].Value}-{m.Groups[2].Value}-{(m.Groups[3].Success ? m.Groups[3].Value : "01")}",
                        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    when = d.ToDateTime(TimeOnly.MinValue);
            }
            else if (rule.Date == "modified")
            {
                try
                {
                    when = System.IO.File.GetLastWriteTime(file);
                }
                catch (IOException)
                {
                }
            }
            else
                when = JsonTime(file, rule.Date[5..]);
            if (when is { } w && (best is null || w > best.Value.When))
                best = (w, file);
        }
        return best is { } b ? (b.When, b.Path) : (null, null);
    }

    /// <summary>An ISO time in a JSON file's top-level field, as its clock reads (any offset is dropped, not
    /// converted, as the Python did); null if the file, the field or the time can't be read.</summary>
    internal static DateTime? JsonTime(string file, string field)
    {
        try
        {
            var node = JsonNode.Parse(System.IO.File.ReadAllText(file, Encoding.UTF8));
            if (node is not JsonObject obj || obj[field] is not JsonValue v || !v.TryGetValue<string>(out var text) || text.Length == 0)
                return null;
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? at.DateTime : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // ---- sizes ----------------------------------------------------------------------------------------------------

    /// <summary>A [[size]] (0.4.0): the files' lines and characters against the budgets. Line endings are counted as
    /// one character whatever the file uses (so a checkout's CRLF doesn't change the count), and a BOM isn't counted.
    /// A file matched by two patterns counts once.</summary>
    public static Check Size(Config config, SizeRule rule)
    {
        var check = new Check { Kind = "size", Name = rule.Name };
        var files = rule.Files.SelectMany(p => Glob(p, recursive: true)).Where(System.IO.File.Exists)
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(f => (Full: f, Shown: Shown(config, f))).OrderBy(f => f.Shown, StringComparer.OrdinalIgnoreCase).ToList();
        var budget = Budget(rule);
        check.Files = files.Select(f => f.Shown).ToList();
        if (files.Count == 0)
        {
            check.Stale = rule.Required;
            check.Detail = rule.Required ? "nothing found" : $"no files yet ({budget})";
            return check;
        }
        var measured = new List<(string Shown, long Lines, long Chars)>();
        foreach (var (full, shown) in files)
        {
            try
            {
                var (lines, chars) = Measure(System.IO.File.ReadAllText(full, Encoding.UTF8));
                measured.Add((shown, lines, chars));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                check.Stale = true;
                check.Detail = $"couldn't read {shown}: {error.Message}";
                return check;
            }
        }
        var (totalLines, totalChars) = (measured.Sum(m => m.Lines), measured.Sum(m => m.Chars));
        check.Lines = totalLines;
        check.Chars = totalChars;
        var detail = $"{Check.Plural(N(totalLines), "line")}, {Check.Plural(N(totalChars), "character")}" +
                     (files.Count > 1 ? $" in {files.Count} files" : "") + $" ({budget})";
        var over = new List<string>();
        if (rule.TotalLines is { } maxLines && totalLines > maxLines)
            over.Add(Check.Plural(N(totalLines - maxLines), "line"));
        if (rule.TotalChars is { } maxChars && totalChars > maxChars)
            over.Add(Check.Plural(N(totalChars - maxChars), "character"));
        var problems = new List<string>();
        if (over.Count > 0)
            problems.Add("over by " + string.Join(" and ", over));
        if (rule.EachChars is { } maxEach && measured.Where(m => m.Chars > maxEach).ToList() is { Count: > 0 } big)
            problems.Add($"over {N(maxEach)} each: " + string.Join(", ", big.Select(m => $"{m.Shown} ({N(m.Chars)})")));
        check.Stale = problems.Count > 0;
        check.Detail = problems.Count > 0 ? $"{detail}: {string.Join("; ", problems)}" : detail;
        return check;
    }

    // ---- ages -----------------------------------------------------------------------------------------------------

    /// <summary>An [[age]] (0.5.0): every file or folder the patterns match, against the oldest allowed. A folder's age is
    /// its newest file's (its own time if it's empty), so one still being written to isn't old. Warns only.</summary>
    public static Check Age(Config config, AgeRule rule, DateTime now)
    {
        var check = new Check { Kind = "age", Name = rule.Name, Tool = rule.Tool };
        var limit = $"limit {Check.Plural(rule.Days.ToString(CultureInfo.InvariantCulture), "day")}";
        var entries = rule.Files.SelectMany(p => Glob(p, recursive: true)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (entries.Count == 0)
        {
            check.Detail = $"nothing there ({limit})";
            return check;
        }
        var aged = new List<(string Shown, DateTime When)>();
        foreach (var entry in entries)
        {
            try
            {
                DateTime when;
                if (Directory.Exists(entry))
                {
                    var inside = Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Select(System.IO.File.GetLastWriteTime).ToList();
                    when = inside.Count > 0 ? inside.Max() : Directory.GetLastWriteTime(entry);
                }
                else
                    when = System.IO.File.GetLastWriteTime(entry);
                aged.Add((Shown(config, entry), when));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Gone or locked since it was listed: the next pass sees it.
            }
        }
        var old = aged.Where(a => a.When < now.AddDays(-rule.Days)).OrderBy(a => a.When).ToList();
        string Days(DateTime when) => $"{(int)(now - when).TotalDays}d";
        if (old.Count > 0)
        {
            check.Stale = true;
            check.Detail = $"{old.Count} of {aged.Count} older than {Check.Plural(rule.Days.ToString(CultureInfo.InvariantCulture), "day")}: " +
                           string.Join(", ", old.Take(5).Select(a => $"{a.Shown} ({Days(a.When)})")) + (old.Count > 5 ? ", ..." : "") +
                           (rule.Tool.Length > 0 ? $": is {rule.Tool} tidying up?" : "");
        }
        else
            check.Detail = $"{aged.Count} there, the oldest {(aged.Count > 0 ? Days(aged.Min(a => a.When)) : "0d")} ({limit})";
        return check;
    }

    /// <summary>"budget 200 lines, 20,000", "budget 20,000 characters", "budget 200 lines, 15,000 each".</summary>
    internal static string Budget(SizeRule rule)
    {
        var parts = new List<string>();
        if (rule.TotalLines is { } lines)
            parts.Add(Check.Plural(N(lines), "line"));
        if (rule.TotalChars is { } chars)
            parts.Add(parts.Count > 0 ? N(chars) : Check.Plural(N(chars), "character"));
        if (rule.EachChars is { } each)
            parts.Add(parts.Count > 0 ? $"{N(each)} each" : $"{Check.Plural(N(each), "character")} each");
        return "budget " + string.Join(", ", parts);
    }

    /// <summary>A text's lines (a last line without a newline counts; an empty text has none) and characters, with
    /// CRLF and CR as one, and without a BOM.</summary>
    internal static (long Lines, long Chars) Measure(string text)
    {
        if (text.StartsWith('﻿'))
            text = text[1..];
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);
        return (lines, text.Length);
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    // ---- glob -----------------------------------------------------------------------------------------------------

    /// <summary>Files matching a pattern, as Python's glob.glob: * and ? within one folder level, matching ignoring
    /// case; a wildcard skips names starting with "." unless it starts with one; folders in the middle of a pattern
    /// must be folders; the order is the file system's. The parts without wildcards are kept as written, so "..\x"
    /// stays in the result. With recursive (as recursive=True), a ** part is this folder and every folder below it,
    /// skipping hidden ones; without it, ** is the same as *.</summary>
    public static IEnumerable<string> Glob(string pattern, bool recursive = false)
    {
        var root = Path.GetPathRoot(pattern) ?? "";
        var parts = pattern[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (!parts.Any(HasMagic))
            return System.IO.File.Exists(pattern) || Directory.Exists(pattern) ? [pattern] : [];
        IEnumerable<string> found = [root.Length == 0 ? "" : root];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            if (recursive && part == "**")
            {
                found = found.SelectMany(folder => (IEnumerable<string>)[folder, .. Below(folder, last)]).ToList();
                continue;
            }
            if (!HasMagic(part))
            {
                found = found.Select(f => Join(f, part)).Where(p => last ? System.IO.File.Exists(p) || Directory.Exists(p) : Directory.Exists(p)).ToList();
                continue;
            }
            var match = new Regex("^" + Regex.Escape(part).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
            var hidden = part.StartsWith('.');
            found = found.SelectMany(folder =>
            {
                var at = folder.Length == 0 ? "." : folder;
                if (!Directory.Exists(at))
                    return [];
                try
                {
                    var entries = last ? Directory.EnumerateFileSystemEntries(at) : Directory.EnumerateDirectories(at);
                    return entries.Select(Path.GetFileName)
                        .Where(n => n is not null && (hidden || !n.StartsWith('.')) && match.IsMatch(n))
                        .Select(n => Join(folder, n!)).ToList();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            }).ToList();
        }
        return found;
    }

    /// <summary>Every folder below a folder (and with files, every file too), skipping hidden names, as ** finds them.</summary>
    private static List<string> Below(string folder, bool files)
    {
        var at = folder.Length == 0 ? "." : folder;
        var result = new List<string>();
        if (!Directory.Exists(at))
            return result;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(at))
            {
                var name = Path.GetFileName(entry);
                if (name.StartsWith('.'))
                    continue;
                var path = Join(folder, name);
                if (Directory.Exists(entry))
                {
                    result.Add(path);
                    // not into a junction or link: one pointing back up would never end
                    if (!System.IO.File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                        result.AddRange(Below(path, files));
                }
                else if (files)
                    result.Add(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return result;
    }

    private static bool HasMagic(string part) => part.IndexOfAny(['*', '?', '[']) >= 0;

    private static string Join(string folder, string name) =>
        folder.Length == 0 ? name : folder.EndsWith('\\') || folder.EndsWith('/') ? folder + name : folder + "\\" + name;

    // ---- logs -----------------------------------------------------------------------------------------------------

    /// <summary>The last timestamped line in the last 8 KB of a log; null if it has none or can't be read.</summary>
    public static DateTime? LastLogged(string path)
    {
        string[] tail;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 8192), SeekOrigin.Begin);
            var bytes = new byte[stream.Length - stream.Position];
            stream.ReadExactly(bytes);
            tail = Encoding.UTF8.GetString(bytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        for (var i = tail.Length - 1; i >= 0; i--)
            if (Stamp().Match(tail[i]) is { Success: true } m &&
                DateTime.TryParseExact(m.Groups[1].Value.Replace('/', '-').Replace(' ', 'T'), "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                return when;
        return null;
    }

    public static Check Log(Config config, LogRule rule, DateTime now)
    {
        var when = LastLogged(rule.File);
        var stale = when is null || (config.Window.Contains(now) && (now - when.Value).TotalHours > rule.Hours);
        return new Check
        {
            Kind = "log", Name = rule.Name, Tool = rule.Name, Stale = stale, HasNewest = true, Newest = when,
            Detail = when is { } w ? $"last logged {w.ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture)}" : "never logged",
        };
    }

    // ---- tasks ----------------------------------------------------------------------------------------------------

    /// <summary>Each task's state, last run, last result and time limit, in one PowerShell call through Task Scheduler's
    /// COM object (the ScheduledTasks module took 14 seconds for a dozen tasks; COM isn't available under Native AOT).
    /// Each name is looked for in this user's task folder and in the root (0.8.0).</summary>
    public static IReadOnlyDictionary<string, TaskInfo> TaskInfoFromWindows(IReadOnlyList<string> names) =>
        TaskInfoFromWindows(names, TaskFolder(Config.Environment));

    public static IReadOnlyDictionary<string, TaskInfo> TaskInfoFromWindows(IReadOnlyList<string> names, string folder)
    {
        var done = Shell.PowerShell(TaskScript(names, folder), 90);
        if (done.ExitCode != 0)
            throw new InvalidOperationException((done.StandardError.Length > 0 ? done.StandardError : done.StandardOutput).Trim() is var t && t.Length > 300 ? t[..300] : t);
        return ParseTaskInfo(done.StandardOutput);
    }

    /// <summary>The PowerShell that reads the tasks: for each name, { folder: {...}, root: {...} }, either left out
    /// when there's no such task there. A folder that doesn't exist yet has no tasks; one that is the root is read once.
    /// When a job (a time limit set) isn't Running or Queued and its result is 0x41306, the same call reads the System
    /// log's standby, sleep and start-up events from a minute before the earliest such run started (0.9.0), under
    /// ":power": { since, events: [{ at, provider, id }] }, or { error } when the log can't be read. A normal pass
    /// doesn't touch the log.</summary>
    internal static string TaskScript(IReadOnlyList<string> names, string folder)
    {
        static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";
        var quoted = string.Join(",", names.Select(Quote));
        var normal = WinBackground.TaskFolder.Normalise(folder);
        var path = normal == WinBackground.TaskFolder.Root ? "" : normal.Trim('\\');
        var lead = ((int)SleepLead.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        return $"$s = New-Object -ComObject Schedule.Service; $s.Connect(); $root = $s.GetFolder({Quote(WinBackground.TaskFolder.Root)}); $out = @{{}}; " +
               "$script:since = $null; " +
               "$states = @{ 0 = 'Unknown'; 1 = 'Disabled'; 2 = 'Queued'; 3 = 'Ready'; 4 = 'Running' }; " +
               "function Info($t) { $i = @{ state = $states[[int]$t.State]; " +
               "last = if ($t.LastRunTime.Year -gt 2000) { $t.LastRunTime.ToString('s') } else { $null }; " +
               "result = [int64]$t.LastTaskResult; description = $t.Definition.RegistrationInfo.Description; " +
               "limit = [string]$t.Definition.Settings.ExecutionTimeLimit }; " +
               // a stopped job: the System log is read once, from a minute before the earliest one's start
               $"if ($i.limit -and $i.limit -ne 'PT0S' -and ([int]$t.State -notin 2,4) -and ([int64]$t.LastTaskResult -eq 0x{Terminated:X}) -and ($t.LastRunTime.Year -gt 2000)) {{ " +
               $"$from = $t.LastRunTime.AddMinutes(-{lead}); if (-not $script:since -or $from -lt $script:since) {{ $script:since = $from }} }}; $i }}; " +
               (path.Length == 0 ? "$folder = $null; " : $"try {{ $folder = $s.GetFolder({Quote("\\" + path)}) }} catch {{ $folder = $null }}; ") +
               $"foreach ($n in @({quoted})) {{ $e = @{{}}; " +
               "if ($folder) { try { $e.folder = Info ($folder.GetTask($n)) } catch { } }; " +
               "try { $e.root = Info ($root.GetTask($n)) } catch { }; " +
               "if ($e.Count -gt 0) { $out[$n] = $e } }; " +
               "if ($script:since) { $p = @{ since = $script:since.ToString('s') }; " +
               $"try {{ $p.events = @(Get-WinEvent -ErrorAction Stop -FilterHashtable @{{ LogName = 'System'; ProviderName = {Quote(PowerEvent.KernelPower)},{Quote(PowerEvent.KernelGeneral)}; Id = 506,42,12; StartTime = $script:since }} | " +
               "ForEach-Object { @{ at = $_.TimeCreated.ToString('s'); provider = $_.ProviderName; id = $_.Id } }) } " +
               "catch { if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $p.events = @() } else { $p = @{ error = $_.Exception.Message } } }; " +
               $"$out[{Quote(PowerKey)}] = $p }}; " +
               "$out | ConvertTo-Json -Compress -Depth 4";
    }

    internal static IReadOnlyDictionary<string, TaskInfo> ParseTaskInfo(string json)
    {
        var result = new TaskReadout();
        if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject all)
            return result;
        if (all[PowerKey] is JsonObject power)
        {
            all.Remove(PowerKey);
            result = new TaskReadout { Power = PowerReader(power) };
        }
        static TaskInfo One(JsonObject task, TaskPlace place, TaskInfo? root = null)
        {
            DateTime? last = task["last"] is JsonValue lv && lv.TryGetValue<string>(out var text)
                && DateTime.TryParseExact(text, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
            var code = task["result"] is JsonValue rv && rv.TryGetValue<long>(out var r) ? r : 0;
            var description = task["description"] is JsonValue dv && dv.TryGetValue<string>(out var d) ? d : null;
            var limit = task["limit"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? Duration(m) : null;
            return new TaskInfo(task["state"]?.GetValue<string>() ?? "Unknown", last, code, description, limit, place, root);
        }
        foreach (var (name, node) in all)
        {
            if (node is not JsonObject entry)
                continue;
            if (entry.ContainsKey("state"))   // one task, as 0.7 and earlier read it
                result[name] = One(entry, TaskPlace.Folder);
            else if (entry["folder"] is JsonObject folder)
                result[name] = One(folder, TaskPlace.Folder, entry["root"] is JsonObject alsoRoot ? One(alsoRoot, TaskPlace.Root) : null);
            else if (entry["root"] is JsonObject root)
                result[name] = One(root, TaskPlace.Root);
        }
        return result;
    }

    /// <summary>The script's ":power" answer as a reader: the events from a time on; an error, or a time before the
    /// script's own start, throws.</summary>
    private static Func<DateTime, IReadOnlyList<PowerEvent>> PowerReader(JsonObject power)
    {
        static DateTime? Time(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text)
            && DateTime.TryParseExact(text, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        if (power["events"] is not JsonArray list || Time(power["since"]) is not { } read)
        {
            var error = power["error"] is JsonValue ev && ev.TryGetValue<string>(out var e) && e.Trim().Length > 0 ? e.Trim() : "no answer";
            return _ => throw new InvalidOperationException($"the System log couldn't be read: {error}");
        }
        var events = new List<PowerEvent>();
        foreach (var item in list.OfType<JsonObject>())
            if (Time(item["at"]) is { } at && item["provider"] is JsonValue pv && pv.TryGetValue<string>(out var provider)
                && item["id"] is JsonValue iv && iv.TryGetValue<int>(out var id))
                events.Add(new PowerEvent(at, provider, id));
        return since => since >= read
            ? events.Where(e => e.At >= since).ToList()
            : throw new InvalidOperationException($"the System log was read only from {read:s}");
    }

    private static readonly Func<DateTime, IReadOnlyList<PowerEvent>> NotRead =
        _ => throw new InvalidOperationException("the System log wasn't read");

    [GeneratedRegex(@"^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDuration();

    /// <summary>An execution time limit as Task Scheduler writes it (ISO 8601: "PT30M", "PT72H", "P3D"); null for none
    /// ("PT0S", empty) or one that can't be read.</summary>
    internal static TimeSpan? Duration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsoDuration().Match(text.Trim()) is not { Success: true } m || text.Trim() is "P" or "PT")
            return null;
        long Part(int i) => m.Groups[i].Success ? long.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        var span = TimeSpan.FromDays(Part(1)) + TimeSpan.FromHours(Part(2)) + TimeSpan.FromMinutes(Part(3)) + TimeSpan.FromSeconds(Part(4));
        return span > TimeSpan.Zero ? span : null;
    }

    /// <summary>"30-minute", "72-hour", "1h 30m": a time limit as the overdue line says it.</summary>
    internal static string LimitText(TimeSpan limit) =>
        limit.TotalMinutes < 60 && limit.TotalMinutes == Math.Floor(limit.TotalMinutes) ? $"{(int)limit.TotalMinutes}-minute"
        : limit.TotalHours == Math.Floor(limit.TotalHours) ? $"{(int)limit.TotalHours}-hour"
        : Check.Age(limit);

    /// <summary>A time as a task line says it: "08:47" today, "Tue 01 Dec 08:47" another day.</summary>
    private static string When(DateTime when, DateTime now) =>
        when.ToString(when.Date == now.Date ? "HH:mm" : "ddd dd MMM HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A task that's overdue (0.8.0): Running for longer than its time limit plus the grace (a watcher, with no
    /// limit, never is), or Queued when its last run started more than QueuedLimit ago. Null when it isn't.</summary>
    internal static string? Overdue(TaskInfo task, DateTime now, int graceMinutes)
    {
        if (task.State == "Running" && task.TimeLimit is { } limit && task.Last is { } started && now - started > limit + TimeSpan.FromMinutes(graceMinutes))
            return $"running since {When(started, now)}, past its {LimitText(limit)} limit";
        if (task.State == "Queued" && task.Last is { } last && now - last > QueuedLimit)
            return $"queued, and its last run started {When(last, now)}";
        return null;
    }

    /// <summary>A job (a time limit set) that Task Scheduler ended before it finished (0.9.0): not Running or Queued, and
    /// its last result 0x41306. A watcher (no limit) ended by a restart or logoff gets the same code and is fine.</summary>
    internal static bool IsStopped(TaskInfo task) =>
        task.TimeLimit is not null && task.State is not ("Running" or "Queued") && task.Last is not null &&
        (task.Result & 0xFFFFFFFF) == Terminated;

    /// <summary>What a stopped job is (0.9.0): a problem, or a note on its task line when it slept through.</summary>
    internal sealed record Stop(string? Problem, string? Note);

    /// <summary>Each stopped job's stop, judged by the sleep guard (0.9.0): a Kernel-Power 506 or 42 (standby or sleep)
    /// in the System log from a minute before the run started to its start plus its limit makes it a note, "stopped
    /// while the laptop slept"; a Kernel-General 12 (start-up) there, "stopped by a restart". Otherwise it's a problem.
    /// The log is asked once, and only when there's a stopped job; if it can't be read, the stop is raised anyway, saying
    /// so.</summary>
    internal static Dictionary<string, Stop> Stops(IEnumerable<string> names, IReadOnlyDictionary<string, TaskInfo> info,
        Func<DateTime, IReadOnlyList<PowerEvent>> power)
    {
        var result = new Dictionary<string, Stop>();
        var stopped = names.Distinct().Where(info.ContainsKey).Select(n => (Name: n, Task: info[n])).Where(t => IsStopped(t.Task)).ToList();
        if (stopped.Count == 0)
            return result;
        IReadOnlyList<PowerEvent>? events;
        try
        {
            events = power(stopped.Min(s => s.Task.Last!.Value) - SleepLead);
        }
        catch (Exception)
        {
            events = null;   // raised anyway, with the caveat
        }
        foreach (var (name, task) in stopped)
        {
            var (started, limit) = (task.Last!.Value, task.TimeLimit!.Value);
            var words = $"its run from {started.ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture)} was stopped before it finished " +
                        $"(its {LimitText(limit)} limit, or ended by hand)";
            if (events is null)
            {
                result[name] = new Stop(words + " (the System log couldn't be read, so a sleep isn't ruled out)", null);
                continue;
            }
            var near = events.Where(e => (e.IsSleep || e.IsStart) && e.At >= started - SleepLead && e.At <= started + limit).OrderBy(e => e.At).FirstOrDefault();
            result[name] = near is null ? new Stop(words, null)
                : new Stop(null, near.IsStart ? "stopped by a restart" : "stopped while the laptop slept");
        }
        return result;
    }

    /// <summary>The task checks, then a `stopped` check for each job stopped outside a sleep (0.9.0), so a stop is raised
    /// and cleared on its own, not hidden behind another problem on the same task. The System log, for the sleep guard,
    /// comes from power if given, else from the same read of Task Scheduler (a TaskReadout).</summary>
    public static List<Check> Tasks(TasksRule rule, DateTime now, Func<IReadOnlyList<string>, IReadOnlyDictionary<string, TaskInfo>> taskInfo,
        Func<DateTime, IReadOnlyList<PowerEvent>>? power = null)
    {
        IReadOnlyDictionary<string, TaskInfo> info;
        try
        {
            info = taskInfo(rule.Names);
        }
        catch (Exception error)
        {
            return [new Check { Kind = "task", Name = "scheduled tasks", Stale = true, Detail = $"couldn't read Task Scheduler: {error.GetType().Name}: {error.Message}" }];
        }
        var stops = Stops(rule.Names, info, power ?? (info as TaskReadout)?.Power ?? NotRead);
        var checks = new List<Check>();
        foreach (var name in rule.Names)
        {
            var check = new Check { Kind = "task", Name = name, Tool = name.Split(' ')[0] };
            if (!info.TryGetValue(name, out var task))
            {
                check.Stale = true;
                check.Detail = rule.RegisterHint is { } hint ? $"not registered ({hint})" : "not registered";
            }
            else if (task.State == "Disabled")
            {
                check.Stale = true;
                // In the folder but disabled, with the old one still in the root: a move to the folder that didn't finish.
                check.Detail = task.Root is not null
                    ? $"half moved: disabled in {rule.Folder}, the old one still in the root; register it again" +
                      (rule.RegisterHint is { } hint ? $" ({hint})" : "")
                    : "disabled";
            }
            else
            {
                var problems = new List<string>();
                if (task.Root is not null)
                    problems.Add($"registered twice, in {rule.Folder} and the root");
                var result = task.Result & 0xFFFFFFFF;
                if (!TaskResults.Contains(result))
                    problems.Add($"last run failed (0x{result:X})");
                if (task.Last is not { } last)
                    problems.Add("never run");
                else if (Math.Floor((now - last).TotalDays) > rule.Days)
                    problems.Add($"not run since {last.ToString("dd MMM", CultureInfo.InvariantCulture)}");
                if (Overdue(task, now, rule.OverdueGraceMinutes) is { } overdue)
                    problems.Add(overdue);
                var notes = new List<string>();
                if (task.Place == TaskPlace.Root)
                    notes.Add("in the root, the old place");
                if (stops.TryGetValue(name, out var stop) && stop.Note is { } slept)
                    notes.Add(slept);
                if (rule.Settings.TryGetValue(name, out var link))
                {
                    var (problem, note) = Drift(link, task, check.Tool);
                    if (problem is not null)
                        problems.Add(problem);
                    if (note is not null)
                        notes.Add(note);
                }
                check.Stale = problems.Count > 0;
                check.HasNewest = true;
                check.Newest = task.Last;
                check.Detail = (problems.Count > 0 ? string.Join("; ", problems)
                    : $"{task.State.ToLowerInvariant()}, last run {task.Last!.Value.ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture)}")
                    + (notes.Count == 0 ? "" : $" ({string.Join("; ", notes)})");
            }
            checks.Add(check);
        }
        foreach (var name in rule.Names.Distinct())
            if (stops.TryGetValue(name, out var stop) && stop.Problem is { } problem)
                checks.Add(new Check
                {
                    Kind = "stopped", Name = name, Tool = name.Split(' ')[0], Stale = true,
                    HasNewest = true, Newest = info[name].Last, Detail = problem,
                });
        return checks;
    }

    /// <summary>A task against its tool's [schedule] (0.7.0): a problem when the settings changed since it was registered;
    /// a note when it can't be compared (registered before schedules were recorded, or no [schedule] to compare with).
    /// The tool's settings should spell its [schedule] out in full: a key left to the tool's own default is read here as
    /// background-tools-lib's default.</summary>
    internal static (string? Problem, string? Note) Drift(TaskLink link, TaskInfo task, string tool)
    {
        ScheduleSettings settings;
        try
        {
            var text = PyStr.ReadText(link.File);
            if (text.StartsWith('﻿'))
                text = text[1..];
            if (!PyToml.Read(text, link.File).TryGetValue("schedule", out var s) || s is not TomlTable table)
                return (null, $"{Path.GetFileName(link.File)} has no [schedule], so its schedule isn't compared");
            settings = ScheduleSettings.Parse(table, new ScheduleSettings(), link.Kind, $"{link.File}: [schedule]");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or Tomlyn.TomlException)
        {
            return ($"couldn't read its [schedule]: {error.Message.TrimEnd()}", null);
        }
        var status = new Dictionary<string, string> { ["description"] = task.Description ?? "" };
        return ScheduleDrift.Check(status, settings.Fingerprint(link.Kind)) switch
        {
            DriftState.Changed => ($"settings changed since registration: run `{tool} autostart on`", null),
            DriftState.Unknown => (null, $"registered before its schedule was recorded: `{tool} autostart on` records it"),
            _ => (null, null),
        };
    }
}
