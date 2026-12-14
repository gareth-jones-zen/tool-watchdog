using System.Text.Json.Nodes;

namespace ToolWatchdog.Tests;

/// <summary>0.11.0: an output nothing has produced yet reads "not started", not stale, until its own limit has passed
/// since the watchdog first checked it; one found once and then gone is stale at once. The record is kept beside the state
/// file and shared by `check` and `run`. Invented products, a fake clock and fake tasks.</summary>
public sealed class NotStartedTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("watchdog-not-started");
    private readonly List<(string Title, List<string> Lines)> notified = [];
    private DateTime now = new(2026, 12, 14, 10, 0, 0);   // a Monday, inside the default hours

    private const string Settings = """
        state_file = "state.json"
        log_file = "watchdog.log"
        confirm_runs = 1

        [[output]]
        name = "Sam's digest"
        tool = "digester"
        files = "reports/digest/20*.md"
        date = "name"
        days = 3

        [[output]]
        name = "Weekly notes"
        files = "reports/notes/*.md"
        working_days = 2

        [[output]]
        name = "Inbox sorted"
        files = "data/sorted.json"
        date = "json:when"
        hours = 1

        [[output]]
        name = "Later"
        files = "reports/later/*.md"
        days = 5
        from = "2026-12-16"

        [review]
        file = "data/review.json"
        source = "watchdog"
        """;

    public NotStartedTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "reports", "digest"));
        Directory.CreateDirectory(Path.Combine(dir, "reports", "notes"));
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        Write(Settings);
    }

    public void Dispose() => TestTemp.Delete(dir);

    private void Write(string settings) => File.WriteAllText(Path.Combine(dir, "config.toml"), settings);

    private string RecordPath => Path.Combine(dir, "state-outputs.json");

    private CliHost Host(TextWriter output) => new()
    {
        Out = output, Err = output, Env = name => name == "LOCALAPPDATA" ? dir : null, Now = () => now,
        TaskInfo = _ => new Dictionary<string, TaskInfo>(), Notify = (title, lines) => notified.Add((title, lines.ToList())),
        ProgramDir = dir, Hold = (_, _, _) => false,
    };

    private (int Code, string Out) Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), .. args], Host(output));
        return (code, output.ToString());
    }

    /// <summary>One output's line from a full `check` (which reads and writes the record, as the briefing's does).</summary>
    private string Line(string name) => Run("check").Out.Split('\n').Single(l => l.Contains($"output {name}:"));

    private JsonArray Items() => File.Exists(Path.Combine(dir, "data", "review.json"))
        ? JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "data", "review.json")))!["items"]!.AsArray() : [];

    private void Digest(string day) => File.WriteAllText(Path.Combine(dir, "reports", "digest", $"{day}.md"), "");

    [Fact]
    public void Nothing_yet_is_not_started_for_the_entrys_days_then_stale()
    {
        Assert.Equal("-     output Sam's digest: not started yet (first checked Mon 14 Dec; a problem after 3 days)", Line("Sam's digest"));
        now = new DateTime(2026, 12, 17, 18, 0, 0);   // day 3: still within
        Assert.StartsWith("-     output Sam's digest: not started yet (first checked Mon 14 Dec;", Line("Sam's digest"));
        now = new DateTime(2026, 12, 18, 8, 0, 0);    // day 4
        Assert.Equal("STALE output Sam's digest: nothing found since first checked Mon 14 Dec (expected within 3 days)  [digester]",
            Line("Sam's digest"));
    }

    [Fact]
    public void Working_days_skip_the_weekend_and_hours_count_from_the_first_checks_time()
    {
        now = new DateTime(2026, 12, 18, 9, 0, 0);    // Friday
        Assert.Equal("-     output Weekly notes: not started yet (first checked Fri 18 Dec; a problem after 2 working days)", Line("Weekly notes"));
        now = new DateTime(2026, 12, 22, 9, 0, 0);    // Tuesday: 2 working days on
        Assert.StartsWith("-     output Weekly notes: not started yet", Line("Weekly notes"));
        now = new DateTime(2026, 12, 23, 9, 0, 0);    // Wednesday: 3
        Assert.Equal("STALE output Weekly notes: nothing found since first checked Fri 18 Dec (expected within 2 working days)", Line("Weekly notes"));

        // "Inbox sorted" was first checked at 09:00 on the Friday too, so it's long past its hour by now
        Assert.StartsWith("STALE output Inbox sorted: nothing found since first checked Fri 18 Dec 09:00 (expected within 1 hour)", Line("Inbox sorted"));
        File.Delete(RecordPath);
        now = new DateTime(2026, 12, 23, 10, 0, 0);
        Assert.Equal("-     output Inbox sorted: not started yet (first checked 10:00; a problem after 1 hour)", Line("Inbox sorted"));
        now = now.AddMinutes(60);
        Assert.StartsWith("-     output Inbox sorted: not started yet", Line("Inbox sorted"));
        now = now.AddMinutes(1);
        Assert.Equal("STALE output Inbox sorted: nothing found since first checked 10:00 (expected within 1 hour)", Line("Inbox sorted"));
    }

    [Fact]
    public void Found_once_then_gone_is_stale_at_once_and_found_again_is_fresh()
    {
        Digest("2026-12-14");
        Assert.Equal("ok    output Sam's digest: 0 days old (expected within 3 days)", Line("Sam's digest"));
        File.Delete(Path.Combine(dir, "reports", "digest", "2026-12-14.md"));
        now = now.AddMinutes(15);
        Assert.Equal("STALE output Sam's digest: nothing found  [digester]", Line("Sam's digest"));
        Digest("2026-12-14");
        Assert.StartsWith("ok    output Sam's digest:", Line("Sam's digest"));
        var record = JsonNode.Parse(File.ReadAllText(RecordPath))!;
        Assert.Equal(("2026-12-14T10:00:00", true), ((string?)record["Sam's digest"]!["first_checked"], (bool)record["Sam's digest"]!["started"]!));
    }

    [Fact]
    public void A_from_in_the_future_is_skipped_and_its_grace_starts_on_the_from_day()
    {
        Assert.Equal("-     output Later: not checked now (from 2026-12-16 until -)", Line("Later"));
        Assert.Null(JsonNode.Parse(File.ReadAllText(RecordPath))!["Later"]);   // not checked, so not first checked
        now = new DateTime(2026, 12, 16, 8, 0, 0);
        Assert.Equal("-     output Later: not started yet (first checked Wed 16 Dec; a problem after 5 days)", Line("Later"));
        now = new DateTime(2026, 12, 22, 8, 0, 0);
        Assert.StartsWith("STALE output Later: nothing found since first checked Wed 16 Dec", Line("Later"));
    }

    [Fact]
    public void Check_and_run_share_the_record()
    {
        Run("check");                                   // Monday's briefing
        now = new DateTime(2026, 12, 15, 10, 0, 0);
        var outcome = Runner.Run(Config.Load(Path.Combine(dir, "config.toml")), Host(TextWriter.Null), _ => { });
        Assert.Equal("not started yet (first checked Mon 14 Dec; a problem after 3 days)", outcome.Checks.Single(c => c.Name == "Sam's digest").Detail);
        now = new DateTime(2026, 12, 18, 10, 0, 0);
        Run("run");
        Assert.Contains(Items(), i => (string?)i!["name"] == "Sam's digest");   // counted from Monday's check, not Tuesday's run
    }

    [Fact]
    public void A_renamed_entry_starts_again_and_one_gone_is_dropped()
    {
        Run("check");
        now = new DateTime(2026, 12, 18, 10, 0, 0);
        Write(Settings.Replace("Sam's digest", "Sam's summary"));
        Assert.Equal("-     output Sam's summary: not started yet (first checked Fri 18 Dec; a problem after 3 days)", Line("Sam's summary"));
        var record = JsonNode.Parse(File.ReadAllText(RecordPath))!.AsObject();
        Assert.Equal(["Inbox sorted", "Later", "Sam's summary", "Weekly notes"], record.Select(kv => kv.Key));   // Sam's digest gone
    }

    [Fact]
    public void A_record_that_cant_be_saved_falls_back_to_stale_and_says_so()
    {
        Directory.CreateDirectory(RecordPath + ".tmp");   // the temporary file can't be made
        var (code, output) = Run("check");
        Assert.Equal(1, code);
        Assert.Contains("STALE output Sam's digest: nothing found (the record of when outputs were first checked couldn't be saved, " +
                        "so it isn't given time to start)  [digester]\n", output);
        Assert.False(File.Exists(RecordPath));
    }

    [Fact]
    public void A_broken_record_reads_as_empty()
    {
        File.WriteAllText(RecordPath, "{ not json");
        Assert.Equal("-     output Sam's digest: not started yet (first checked Mon 14 Dec; a problem after 3 days)", Line("Sam's digest"));
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(RecordPath))!["Sam's digest"]);
    }

    [Fact]
    public void Not_started_is_silent_in_the_brief_skipped_in_json_and_never_raised()
    {
        var (code, brief) = Run("check", "--brief");
        Assert.Equal((0, "all 0 checks fine (outputs, watchers' logs, tasks)\n"), (code, brief));
        var json = JsonNode.Parse(Run("check", "--json").Out)!.AsArray().Single(c => (string?)c!["name"] == "Sam's digest")!;
        Assert.Equal(["kind", "name", "tool", "stale", "skipped", "started", "detail"], json.AsObject().Select(kv => kv.Key));
        Assert.Equal((false, true, false), ((bool)json["stale"]!, (bool)json["skipped"]!, (bool)json["started"]!));
        Assert.Equal(0, Run("run").Code);
        Assert.Empty(notified);
        Assert.Empty(Items());
        Assert.Equal("Everything is producing.\n", Run("check", "--problems").Out);
    }

    [Fact]
    public void Without_a_record_nothing_found_is_stale_as_before()
    {
        var check = Checks.Run(Config.Load(Path.Combine(dir, "config.toml")), now, _ => new Dictionary<string, TaskInfo>())
            .Single(c => c.Name == "Sam's digest");
        Assert.Equal(("nothing found", true, false, (bool?)null), (check.Detail, check.Stale, check.Skipped, check.Started));
    }
}
