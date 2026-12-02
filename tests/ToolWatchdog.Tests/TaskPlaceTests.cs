namespace ToolWatchdog.Tests;

/// <summary>0.8.0: a refused, queued or running task isn't a failure but an overdue one is; each task found in this user's
/// task folder first, then the root.</summary>
public sealed class TaskPlaceTests
{
    private const string Folder = @"\right-hand\alex.morgan\";
    private static readonly DateTime Today = new(2026, 12, 2, 0, 0, 0);   // a Wednesday

    private static TasksRule Rule(params string[] names) => new(names, 14, "run `<tool> autostart on`") { Folder = Folder };

    private static Check One(TaskInfo task, DateTime now, TasksRule? rule = null) =>
        Assert.Single(Checks.Tasks(rule ?? Rule("my-tool run"), now, _ => new Dictionary<string, TaskInfo> { ["my-tool run"] = task }));

    private static DateTime At(int hour, int minute) => Today.AddHours(hour).AddMinutes(minute);

    [Theory]
    [InlineData(0x41325L)]      // queued
    [InlineData(0x800710E0L)]   // a trigger refused: an instance was running
    [InlineData(0x8004131FL)]   // already running
    [InlineData(0x41301L)]
    [InlineData(0x41306L)]
    public void Refused_queued_and_running_results_are_not_failures(long result)
    {
        var check = One(new TaskInfo("Ready", At(9, 0), result), At(9, 30));
        Assert.False(check.Stale);
        Assert.Equal("ready, last run Wed 02 Dec 09:00", check.Detail);
    }

    [Fact]
    public void A_real_failure_still_is_one() =>
        Assert.Equal("last run failed (0x80070002)", One(new TaskInfo("Ready", At(9, 0), 0x80070002), At(9, 30)).Detail);

    [Fact]
    public void A_job_running_past_its_limit_and_the_grace_is_overdue()
    {
        var job = new TaskInfo("Running", At(9, 0), 0x41301, TimeLimit: TimeSpan.FromMinutes(30));
        Assert.False(One(job, At(9, 35)).Stale);   // past the limit, within the grace
        var check = One(job, At(9, 45));
        Assert.True(check.Stale);
        Assert.Equal("running since 09:00, past its 30-minute limit", check.Detail);
        Assert.True(One(job, At(9, 35), new TasksRule(["my-tool run"], 14, null) { Folder = Folder, OverdueGraceMinutes = 0 }).Stale);
        var yesterday = One(job with { TimeLimit = TimeSpan.FromHours(2) }, At(9, 0).AddDays(1));
        Assert.Equal("running since Wed 02 Dec 09:00, past its 2-hour limit", yesterday.Detail);
    }

    [Fact]
    public void A_watcher_running_for_days_is_never_overdue()
    {
        var watcher = new TaskInfo("Running", At(8, 0).AddDays(-3), 0x41301, TimeLimit: null);
        Assert.False(One(watcher, At(17, 0)).Stale);
    }

    [Fact]
    public void Queued_long_after_the_last_run_started_is_a_problem()
    {
        Assert.False(One(new TaskInfo("Queued", At(9, 0), 0x41325), At(9, 20)).Stale);
        Assert.Equal("queued, and its last run started 09:00", One(new TaskInfo("Queued", At(9, 0), 0x41325), At(9, 40)).Detail);
    }

    [Fact]
    public void The_2_December_sequence_replayed()
    {
        // A 30-minute job runs 08:47 to 08:55; the 15-minute trigger at 08:54 is refused (0x800710E0) while it runs.
        var running = new TaskInfo("Running", At(8, 47), 0x800710E0, TimeLimit: TimeSpan.FromMinutes(30));
        Assert.False(One(running, At(8, 54)).Stale);
        Assert.False(One(new TaskInfo("Ready", At(8, 47), 0x800710E0, TimeLimit: TimeSpan.FromMinutes(30)), At(9, 9)).Stale);
        // Had it hung instead, it's caught once past 08:47 + 30 + 10.
        Assert.False(One(running, At(9, 27)).Stale);
        Assert.Equal("running since 08:47, past its 30-minute limit", One(running, At(9, 28)).Detail);
    }

    [Fact]
    public void A_task_only_in_the_root_is_a_note_not_a_problem()
    {
        var check = One(new TaskInfo("Ready", At(9, 0), 0, Place: TaskPlace.Root), At(9, 30));
        Assert.False(check.Stale);
        Assert.Equal($"ready, last run Wed 02 Dec 09:00 (in the root, the old place)", check.Detail);
    }

    [Fact]
    public void A_task_in_both_places_is_registered_twice()
    {
        var root = new TaskInfo("Ready", At(8, 0), 0, Place: TaskPlace.Root);
        var check = One(new TaskInfo("Ready", At(9, 0), 0, Root: root), At(9, 30));
        Assert.True(check.Stale);
        Assert.Equal($"registered twice, in {Folder} and the root", check.Detail);
    }

    [Fact]
    public void Disabled_in_the_folder_with_one_still_in_the_root_is_half_moved()
    {
        var root = new TaskInfo("Ready", At(8, 0), 0, Place: TaskPlace.Root);
        var check = One(new TaskInfo("Disabled", null, 0x41303, Root: root), At(9, 30));
        Assert.True(check.Stale);
        Assert.Equal($"half moved: disabled in {Folder}, the old one still in the root; register it again (run `<tool> autostart on`)", check.Detail);
        Assert.Equal("disabled", One(new TaskInfo("Disabled", null, 0), At(9, 30)).Detail);
    }

    [Fact]
    public void Task_Scheduler_s_answer_is_read_from_both_places()
    {
        var info = Checks.ParseTaskInfo("""
            {"both": {"folder": {"state": "Running", "last": "2026-12-02T08:47:00", "result": 267009, "description": "d", "limit": "PT30M"},
                      "root": {"state": "Ready", "last": "2026-12-01T08:47:00", "result": 0, "description": null, "limit": "PT72H"}},
             "moved": {"folder": {"state": "Running", "last": "2026-12-02T08:00:00", "result": 267009, "limit": "PT0S"}},
             "old": {"root": {"state": "Ready", "last": null, "result": 267011, "limit": ""}},
             "flat": {"state": "Ready", "last": "2026-12-02T08:00:00", "result": 0}}
            """);
        Assert.Equal(("Running", TimeSpan.FromMinutes(30), TaskPlace.Folder, "d"), (info["both"].State, info["both"].TimeLimit, info["both"].Place, info["both"].Description));
        Assert.Equal((TaskPlace.Root, TimeSpan.FromHours(72), (DateTime?)new DateTime(2026, 12, 1, 8, 47, 0)),
            (info["both"].Root!.Place, info["both"].Root!.TimeLimit, info["both"].Root!.Last));
        Assert.Equal((TaskPlace.Folder, (TimeSpan?)null, (TaskInfo?)null), (info["moved"].Place, info["moved"].TimeLimit, info["moved"].Root));
        Assert.Equal((TaskPlace.Root, (DateTime?)null, 0x41303L), (info["old"].Place, info["old"].Last, info["old"].Result));
        Assert.Equal(TaskPlace.Folder, info["flat"].Place);
        Assert.Empty(Checks.ParseTaskInfo(""));
    }

    [Theory]
    [InlineData("PT30M", 30)]
    [InlineData("PT72H", 72 * 60)]
    [InlineData("P3D", 3 * 24 * 60)]
    [InlineData("PT1H30M", 90)]
    [InlineData("P1DT2H", 26 * 60)]
    [InlineData("PT90S", 1.5)]
    public void Time_limits_are_read_from_ISO_durations(string text, double minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), Checks.Duration(text));

    [Theory]
    [InlineData("PT0S")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("P")]
    [InlineData("PT")]
    [InlineData("30 minutes")]
    public void No_limit_or_an_unreadable_one_is_none(string? text) => Assert.Null(Checks.Duration(text));

    [Theory]
    [InlineData(30, "30-minute")]
    [InlineData(120, "2-hour")]
    [InlineData(90, "1h 30m")]
    public void Limits_are_said_plainly(int minutes, string text) => Assert.Equal(text, Checks.LimitText(TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData(null, "alex.morgan", @"\right-hand\alex.morgan\")]
    [InlineData(@"\right-hand-test\abc\", "alex.morgan", @"\right-hand-test\abc\")]
    [InlineData("right-hand-test/abc", "alex.morgan", @"\right-hand-test\abc\")]
    [InlineData("  ", "Sam Rivers", @"\right-hand\Sam Rivers\")]
    public void The_task_folder_is_the_user_s_unless_overridden(string? given, string user, string expected)
    {
        Assert.Equal(expected, Checks.TaskFolder(name => name == "RIGHT_HAND_TASK_FOLDER" ? given : null, user));
        Assert.Equal(WinBackground.TaskFolder.For(given, user), Checks.TaskFolder(name => name == "RIGHT_HAND_TASK_FOLDER" ? given : null, user));
    }

    [Fact]
    public void With_no_override_the_folder_is_the_one_the_tools_register_in() =>
        Assert.Equal(WinBackground.TaskFolder.For(null, Environment.UserName), Checks.TaskFolder(_ => null));

    [Fact]
    public void The_script_looks_in_the_folder_then_the_root()
    {
        var script = Checks.TaskScript(["it's run", "b sync"], Folder);
        Assert.Contains(@"$folder = $s.GetFolder('\right-hand\alex.morgan')", script);
        Assert.Contains("'it''s run','b sync'", script);
        Assert.Contains("ExecutionTimeLimit", script);
        Assert.Contains("ConvertTo-Json -Compress -Depth 4", script);
        Assert.Contains("$folder = $null", Checks.TaskScript(["x"], "\\"));   // a folder that is the root is read once
    }

    [Fact]
    public void Bare_names_in_the_settings_are_looked_up_in_the_folder_from_the_environment()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tool-watchdog-places-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.toml");
            File.WriteAllText(path, "[tasks]\nnames = [\"my-tool run\"]\noverdue_grace_minutes = 5\n");
            var config = Config.Load(path, name => name == "RIGHT_HAND_TASK_FOLDER" ? @"\elsewhere\" : Config.Environment(name));
            Assert.Equal((@"\elsewhere\", 5, "my-tool run"), (config.Tasks!.Folder, config.Tasks.OverdueGraceMinutes, Assert.Single(config.Tasks.Names)));
            File.WriteAllText(path, "[tasks]\nnames = [\"my-tool run\"]\noverdue_grace_minutes = 1.5\n");
            Assert.Contains("overdue_grace_minutes should be a whole number", Assert.Throws<UsageException>(() => Config.Load(path, Config.Environment)).Message);
            File.WriteAllText(path, "[tasks]\nnames = [\"my-tool run\"]\n");
            Assert.Equal(10, Config.Load(path, Config.Environment).Tasks!.OverdueGraceMinutes);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
