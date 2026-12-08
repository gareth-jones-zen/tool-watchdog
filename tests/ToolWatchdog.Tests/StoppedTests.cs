using WinBackground;

namespace ToolWatchdog.Tests;

/// <summary>0.9.0: a job Task Scheduler stopped before it finished (0x41306 with a time limit) is its own `stopped`
/// problem, unless the System log shows the laptop slept or restarted during that run (the sleep guard).</summary>
public sealed class StoppedTests
{
    private const string Folder = @"\right-hand\alex.morgan\";
    private const string Name = "claude-usage run";
    private static readonly DateTime Monday = new(2026, 12, 7, 0, 0, 0);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static TasksRule Rule(params string[] names) => new(names.Length > 0 ? names : [Name], 14, null) { Folder = Folder };

    private static PowerEvent Standby(DateTime at) => new(at, PowerEvent.KernelPower, 506);
    private static PowerEvent Sleep(DateTime at) => new(at, PowerEvent.KernelPower, 42);
    private static PowerEvent Wake(DateTime at) => new(at, PowerEvent.KernelPower, 507);
    private static PowerEvent Startup(DateTime at) => new(at, PowerEvent.KernelGeneral, 12);

    private static TaskInfo Job(DateTime started, TimeSpan? limit = null, string state = "Ready", long result = Checks.Terminated) =>
        new(state, started, result, TimeLimit: limit ?? FiveMinutes);

    /// <summary>The task checks for some tasks, with a power reader that counts its calls.</summary>
    private sealed class Pass(Dictionary<string, TaskInfo> tasks, Func<DateTime, IReadOnlyList<PowerEvent>> power)
    {
        public int Calls { get; private set; }
        public DateTime? Since { get; private set; }

        public List<Check> Run(DateTime now, TasksRule? rule = null) =>
            Checks.Tasks(rule ?? Rule([.. tasks.Keys]), now, _ => tasks, since =>
            {
                Calls++;
                Since = since;
                return power(since);
            });
    }

    private static Pass With(TaskInfo task, params PowerEvent[] events) => new(new() { [Name] = task }, since => events.Where(e => e.At >= since).ToList());

    // ---- what counts ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_stopped_job_is_its_own_stopped_problem_beside_a_fine_task_line()
    {
        var started = Monday.AddHours(21).AddMinutes(7).AddSeconds(34);
        var checks = With(Job(started)).Run(Monday.AddDays(1).AddHours(8).AddMinutes(25));
        Assert.Equal(2, checks.Count);
        Assert.Equal("ok    task   claude-usage run: ready, last run Mon 07 Dec 21:07", checks[0].Line());
        var stopped = checks[1];
        Assert.Equal(("stopped", "stopped|claude-usage run", "claude-usage", true), (stopped.Kind, stopped.Key, stopped.Tool, stopped.Stale));
        Assert.Equal("STALE stopped claude-usage run: its run from Mon 07 Dec 21:07 was stopped before it finished " +
                     "(its 5-minute limit, or ended by hand)", stopped.Line());
        Assert.Equal(started, stopped.Newest);
    }

    [Fact]
    public void A_watcher_ended_with_0x41306_is_still_fine_and_the_log_is_not_read()
    {
        var pass = With(new TaskInfo("Ready", Monday.AddHours(8), Checks.Terminated, TimeLimit: null));
        var check = Assert.Single(pass.Run(Monday.AddHours(15)));
        Assert.False(check.Stale);
        Assert.Equal(0, pass.Calls);
    }

    [Theory]
    [InlineData("Running", 0x41301L)]
    [InlineData("Running", Checks.Terminated)]
    [InlineData("Queued", Checks.Terminated)]
    [InlineData("Ready", 0L)]
    [InlineData("Ready", 0x41301L)]
    public void A_running_queued_or_finished_job_is_never_stopped(string state, long result)
    {
        var pass = With(Job(Monday.AddHours(9), state: state, result: result));
        Assert.DoesNotContain(pass.Run(Monday.AddHours(9).AddMinutes(3)), c => c.Kind == "stopped");
        Assert.Equal(0, pass.Calls);
    }

    [Fact]
    public void A_job_running_past_its_limit_is_still_overdue_not_stopped()
    {
        var pass = With(Job(Monday.AddHours(9), TimeSpan.FromMinutes(30), state: "Running", result: 0x41301));
        var check = Assert.Single(pass.Run(Monday.AddHours(9).AddMinutes(45)));
        Assert.Equal(("task", true, "running since 09:00, past its 30-minute limit"), (check.Kind, check.Stale, check.Detail));
    }

    [Fact]
    public void The_result_is_masked_as_the_task_check_masks_it()
    {
        var sign = Job(Monday.AddHours(9), result: unchecked((long)0xFFFFFFFF00041306));
        Assert.Contains(With(sign).Run(Monday.AddHours(10)), c => c.Kind == "stopped");
    }

    // ---- the sleep guard --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-61, true)]     // just before the window: the stop is raised
    [InlineData(-60, false)]    // a minute before the start: the window's first moment
    [InlineData(-7, false)]     // the 4 Dec blip's shape
    [InlineData(150, false)]    // inside the run
    [InlineData(300, false)]    // start plus the limit: the window's last moment
    [InlineData(301, true)]     // just after the window
    public void A_standby_from_a_minute_before_the_start_to_the_limit_makes_it_a_note(int secondsFromStart, bool raised)
    {
        var started = Monday.AddHours(14).AddMinutes(16).AddSeconds(15);
        var checks = With(Job(started), Standby(started.AddSeconds(secondsFromStart))).Run(Monday.AddHours(15).AddMinutes(30));
        Assert.Equal(raised, checks.Any(c => c.Kind == "stopped"));
        var task = checks.Single(c => c.Kind == "task");
        Assert.False(task.Stale);
        Assert.Equal(raised ? "ready, last run Mon 07 Dec 14:16" : "ready, last run Mon 07 Dec 14:16 (stopped while the laptop slept)", task.Detail);
    }

    [Fact]
    public void Sleep_and_start_up_count_but_a_wake_or_another_provider_s_id_does_not()
    {
        var started = Monday.AddHours(9);
        var later = Monday.AddHours(10);
        Assert.Contains("(stopped while the laptop slept)", With(Job(started), Sleep(started.AddMinutes(2))).Run(later)[0].Detail);
        var restarted = With(Job(started), Startup(started.AddMinutes(3))).Run(later);
        Assert.Equal("ready, last run Mon 07 Dec 09:00 (stopped by a restart)", Assert.Single(restarted).Detail);
        Assert.Contains(With(Job(started), Wake(started.AddMinutes(1))).Run(later), c => c.Kind == "stopped");
        Assert.Contains(With(Job(started), new PowerEvent(started.AddMinutes(1), PowerEvent.KernelPower, 12)).Run(later), c => c.Kind == "stopped");
        Assert.Contains(With(Job(started), new PowerEvent(started.AddMinutes(1), PowerEvent.KernelGeneral, 506)).Run(later), c => c.Kind == "stopped");
    }

    [Fact]
    public void A_longer_limit_is_a_longer_window()
    {
        var started = Monday.AddHours(9);
        var pass = With(Job(started, TimeSpan.FromMinutes(30)), Standby(started.AddMinutes(29)));
        Assert.Single(pass.Run(Monday.AddHours(10)));
        Assert.Contains(With(Job(started), Standby(started.AddMinutes(29))).Run(Monday.AddHours(10)), c => c.Kind == "stopped");
    }

    [Fact]
    public void A_log_that_cannot_be_read_still_raises_saying_a_sleep_is_not_ruled_out()
    {
        var pass = new Pass(new() { [Name] = Job(Monday.AddHours(21).AddMinutes(7)) }, _ => throw new UnauthorizedAccessException("Access is denied"));
        var stopped = pass.Run(Monday.AddDays(1).AddHours(8)).Single(c => c.Kind == "stopped");
        Assert.True(stopped.Stale);
        Assert.Equal("its run from Mon 07 Dec 21:07 was stopped before it finished (its 5-minute limit, or ended by hand) " +
                     "(the System log couldn't be read, so a sleep isn't ruled out)", stopped.Detail);
        Assert.Equal(1, pass.Calls);
    }

    [Fact]
    public void A_read_with_no_System_log_answer_raises_with_the_caveat()
    {
        // A plain dictionary (no TaskReadout) and no reader: as when the script didn't read the log.
        var tasks = new Dictionary<string, TaskInfo> { [Name] = Job(Monday.AddHours(9)) };
        var stopped = Checks.Tasks(Rule(), Monday.AddHours(10), _ => tasks).Single(c => c.Kind == "stopped");
        Assert.EndsWith("(the System log couldn't be read, so a sleep isn't ruled out)", stopped.Detail);
    }

    [Fact]
    public void The_log_is_asked_once_from_a_minute_before_the_earliest_stopped_run()
    {
        var tasks = new Dictionary<string, TaskInfo>
        {
            ["a run"] = Job(Monday.AddHours(9)),
            ["b run"] = Job(Monday.AddHours(8).AddMinutes(30), TimeSpan.FromMinutes(10)),
            ["c run"] = new("Ready", Monday.AddHours(7), 0, TimeLimit: FiveMinutes),
            ["d watch"] = new("Running", Monday.AddHours(6), 0x41301),
        };
        var pass = new Pass(tasks, _ => []);
        var checks = pass.Run(Monday.AddHours(10));
        Assert.Equal(1, pass.Calls);
        Assert.Equal(Monday.AddHours(8).AddMinutes(29), pass.Since);
        Assert.Equal(["a run", "b run"], checks.Where(c => c.Kind == "stopped").Select(c => c.Name));
        Assert.Equal(4, checks.Count(c => c.Kind == "task"));
    }

    // ---- the four real stops (8 Dec 2026's design) ------------------------------------------------------------------

    private static readonly DateTime Dec4 = new(2026, 12, 4, 0, 0, 0);

    [Fact]
    public void The_4_December_blip_is_seven_notes()
    {
        var standby = Standby(Dec4.AddHours(14).AddMinutes(16).AddSeconds(13));
        var (wake, blip) = (Wake(Dec4.AddHours(14).AddMinutes(16).AddSeconds(13)), Dec4.AddHours(14).AddMinutes(16));
        var tasks = new Dictionary<string, TaskInfo>
        {
            ["tool-watchdog run"] = Job(blip.AddSeconds(15)),
            ["calendar-work-location run"] = Job(blip.AddSeconds(16)),
            ["calendar-out-of-office run"] = Job(blip.AddSeconds(16)),
            ["right-hand-backup run"] = Job(blip.AddSeconds(17), TimeSpan.FromMinutes(10)),
            ["calendar-room-booking run"] = Job(blip.AddSeconds(18), TimeSpan.FromMinutes(10)),
            ["calendar-team-leave-sync run"] = Job(blip.AddSeconds(19), TimeSpan.FromMinutes(20)),
            ["calendar-ev-charger-booking run"] = Job(blip.AddSeconds(20), TimeSpan.FromMinutes(30)),
        };
        var checks = new Pass(tasks, since => new[] { wake, standby }.Where(e => e.At >= since).ToList()).Run(Dec4.AddHours(15).AddMinutes(10));
        Assert.Equal(7, checks.Count);
        Assert.All(checks, c => Assert.Equal(("task", false), (c.Kind, c.Stale)));
        Assert.All(checks, c => Assert.EndsWith("(stopped while the laptop slept)", c.Detail));
    }

    [Fact]
    public void Claude_usage_s_three_stops_are_raised()
    {
        // 4 Dec: a wake rush; the wake (507) at 07:58:09, no standby in the window.
        Assert.Contains(With(Job(Dec4.AddHours(7).AddMinutes(58).AddSeconds(39)), Wake(Dec4.AddHours(7).AddMinutes(58).AddSeconds(9)))
            .Run(Dec4.AddHours(8).AddMinutes(25)), c => c.Kind == "stopped");
        // 6 Dec: the last standby was 12:48:40, nearly five minutes before the 12:53:32 start.
        var dec6 = new DateTime(2026, 12, 6, 0, 0, 0);
        Assert.Contains(With(Job(dec6.AddHours(12).AddMinutes(53).AddSeconds(32)), Standby(dec6.AddHours(12).AddMinutes(48).AddSeconds(40)))
            .Run(dec6.AddHours(13).AddMinutes(30)), c => c.Kind == "stopped");
        // 7 Dec: awake since 20:52:53.
        var dec7 = Monday;
        Assert.Contains(With(Job(dec7.AddHours(21).AddMinutes(7).AddSeconds(34)), Wake(dec7.AddHours(20).AddMinutes(52).AddSeconds(53)))
            .Run(dec7.AddDays(1).AddHours(8).AddMinutes(10)), c => c.Kind == "stopped");
    }

    // ---- the script and its answer ----------------------------------------------------------------------------------

    [Fact]
    public void The_script_reads_the_System_log_only_when_it_finds_a_stopped_job()
    {
        var script = Checks.TaskScript(["a run"], Folder);
        Assert.Contains("[int64]$t.LastTaskResult -eq 0x41306", script);
        Assert.Contains("$i.limit -ne 'PT0S'", script);
        Assert.Contains("([int]$t.State -notin 2,4)", script);
        Assert.Contains("$t.LastRunTime.AddMinutes(-1)", script);
        var guarded = script.IndexOf("if ($script:since) {", StringComparison.Ordinal);
        var query = script.IndexOf("Get-WinEvent", StringComparison.Ordinal);
        Assert.True(guarded > 0 && query > guarded, "the query sits inside the stopped-job guard");
        Assert.Equal(1, script.Split("Get-WinEvent").Length - 1);
        Assert.Contains("ProviderName = 'Microsoft-Windows-Kernel-Power','Microsoft-Windows-Kernel-General'; Id = 506,42,12", script);
        Assert.Contains("NoMatchingEventsFound", script);
        Assert.Contains("$out[':power'] = $p", script);
    }

    [Fact]
    public void The_answer_s_events_are_read_and_given_from_a_time_on()
    {
        var info = Checks.ParseTaskInfo("""
            {"a run": {"folder": {"state": "Ready", "last": "2026-12-07T21:07:34", "result": 267014, "limit": "PT5M"}},
             ":power": {"since": "2026-12-07T21:06:34", "events": [
                {"at": "2026-12-07T21:06:40", "provider": "Microsoft-Windows-Kernel-Power", "id": 506},
                {"at": "2026-12-07T21:30:00", "provider": "Microsoft-Windows-Kernel-General", "id": 12},
                {"at": "bad", "provider": "x", "id": 1}]}}
            """);
        var readout = Assert.IsType<TaskReadout>(info);
        Assert.Equal(["a run"], readout.Keys);
        Assert.Equal(Checks.Terminated, readout["a run"].Result);
        Assert.Equal([new PowerEvent(new DateTime(2026, 12, 7, 21, 6, 40), PowerEvent.KernelPower, 506), new PowerEvent(new DateTime(2026, 12, 7, 21, 30, 0), PowerEvent.KernelGeneral, 12)],
            readout.Power!(new DateTime(2026, 12, 7, 21, 6, 34)));
        Assert.Single(readout.Power!(new DateTime(2026, 12, 7, 21, 10, 0)));
        Assert.Throws<InvalidOperationException>(() => readout.Power!(new DateTime(2026, 12, 7, 21, 0, 0)));   // not read that far back
        // and through the task check: the standby at 21:06:40 is in the window
        var check = Assert.Single(Checks.Tasks(Rule("a run"), new DateTime(2026, 12, 8, 8, 10, 0), _ => info));
        Assert.EndsWith("(stopped while the laptop slept)", check.Detail);
    }

    [Fact]
    public void An_empty_answer_is_no_events_and_an_error_is_the_caveat()
    {
        var none = Checks.ParseTaskInfo("""
            {"a run": {"folder": {"state": "Ready", "last": "2026-12-07T21:07:34", "result": 267014, "limit": "PT5M"}},
             ":power": {"since": "2026-12-07T21:06:34", "events": []}}
            """);
        Assert.Contains(Checks.Tasks(Rule("a run"), new DateTime(2026, 12, 8, 8, 10, 0), _ => none),
            c => c.Kind == "stopped" && !c.Detail.Contains("System log", StringComparison.Ordinal));
        var denied = Checks.ParseTaskInfo("""
            {"a run": {"folder": {"state": "Ready", "last": "2026-12-07T21:07:34", "result": 267014, "limit": "PT5M"}},
             ":power": {"error": "Attempted to perform an unauthorized operation."}}
            """);
        var error = Assert.Throws<InvalidOperationException>(() => ((TaskReadout)denied).Power!(DateTime.MinValue));
        Assert.Contains("unauthorized operation", error.Message);
        Assert.EndsWith("(the System log couldn't be read, so a sleep isn't ruled out)",
            Checks.Tasks(Rule("a run"), new DateTime(2026, 12, 8, 8, 10, 0), _ => denied).Single(c => c.Kind == "stopped").Detail);
        Assert.Null(((TaskReadout)Checks.ParseTaskInfo("""{"a run": {"state": "Ready", "result": 0}}""")).Power);
    }
}

/// <summary>0.9.0: a stopped job through the scheduled pass: confirmed, raised once as a `stopped` item, cleared when the
/// job next runs cleanly, and independent of another problem on the same task.</summary>
public sealed class StoppedRunTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("stopped");
    private readonly List<(string Title, List<string> Lines)> notified = [];
    private DateTime now = new(2026, 12, 8, 8, 10, 0);   // a Tuesday, the first pass of the day
    private TaskInfo usage = new("Ready", new DateTime(2026, 12, 7, 21, 7, 34), Checks.Terminated,
        ScheduleDrift.WithFingerprint("Claude usage.", "v1 job every=15 daily=- logon=yes unlock=0"), TimeSpan.FromMinutes(5));

    public StoppedRunTests()
    {
        File.WriteAllText(Path.Combine(dir, "config.toml"), """
            state_file = "state.json"
            log_file = "watchdog.log"

            [tasks]
            names = ["claude-usage run"]
            days = 14

            [tasks.settings]
            "claude-usage run" = "claude-usage.toml"

            [review]
            file = "review.json"
            source = "watchdog"
            """);
        Schedule(15);
    }

    public void Dispose() => TestTemp.Delete(dir);

    private void Schedule(int everyMinutes) =>
        File.WriteAllText(Path.Combine(dir, "claude-usage.toml"), $"[schedule]\nevery_minutes = {everyMinutes}\nat_logon = true\nafter_unlock_minutes = 0\n");

    private void Run()
    {
        var host = new CliHost
        {
            Out = TextWriter.Null, Err = TextWriter.Null, Env = _ => null, Now = () => now,
            TaskInfo = _ => new TaskReadout(new Dictionary<string, TaskInfo> { ["claude-usage run"] = usage }) { Power = _ => [] },
            Notify = (title, lines) => notified.Add((title, lines.ToList())), Task = () => throw new InvalidOperationException(),
            ProgramDir = dir, Hold = (_, _, _) => false,
        };
        Assert.Equal(0, Cli.Run(["--config", Path.Combine(dir, "config.toml"), "run"], host));
    }

    private IReadOnlyList<System.Text.Json.Nodes.JsonObject> Items() =>
        Config.Load(Path.Combine(dir, "config.toml"), _ => null).Review!.Open().Items("watchdog");

    [Fact]
    public void A_stop_is_raised_once_confirmed_as_a_stopped_item_and_cleared_by_a_clean_run()
    {
        Run();
        Assert.Empty(notified);   // seen once: not yet
        now = now.AddMinutes(15);
        Run();
        var (title, lines) = Assert.Single(notified);
        Assert.Equal("tool-watchdog: 1 new problem", title);
        Assert.Equal(["claude-usage run: its run from Mon 07 Dec 21:07 was stopped before it finished (its 5-minute limit, or ended by hand)"], lines);
        var item = Assert.Single(Items());
        Assert.Equal(("stopped", "stopped", "claude-usage run", "claude-usage"),
            ((string?)item["type"], (string?)item["kind"], (string?)item["name"], (string?)item["tool"]));
        Assert.Equal("claude-usage run: its run from Mon 07 Dec 21:07 was stopped before it finished (its 5-minute limit, or ended by hand)",
            (string?)item["title"]);

        now = now.AddMinutes(15);
        Run();
        Assert.Single(notified);   // still stopped: not raised again
        Assert.Single(Items());

        usage = usage with { Last = new DateTime(2026, 12, 8, 12, 30, 0), Result = 0 };   // the next run worked
        now = new DateTime(2026, 12, 8, 12, 45, 0);
        Run();
        Assert.Equal("2026-12-08T12:45:00", (string?)Assert.Single(Items())["cleared"]);
        Assert.Contains("cleared: claude-usage run", File.ReadAllText(Path.Combine(dir, "watchdog.log")));
    }

    [Fact]
    public void A_stop_and_a_drift_on_the_same_task_are_raised_and_cleared_apart()
    {
        Schedule(60);   // the task was registered every 15: a drift
        Run();
        now = now.AddMinutes(15);
        Run();
        Assert.Equal("tool-watchdog: 2 new problems", Assert.Single(notified).Title);
        var items = Items();
        Assert.Equal(["stale", "stopped"], items.Select(i => (string?)i["type"]).Order());
        Assert.Equal(["stopped", "task"], items.Select(i => (string?)i["kind"]).Order());

        usage = usage with { Last = new DateTime(2026, 12, 8, 12, 30, 0), Result = 0 };   // the stop clears, the drift stays
        now = new DateTime(2026, 12, 8, 12, 45, 0);
        Run();
        var after = Items();
        Assert.NotNull(after.Single(i => (string?)i["kind"] == "stopped")["cleared"]);
        Assert.Null(after.Single(i => (string?)i["kind"] == "task")["cleared"]);
    }
}
