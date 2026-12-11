using System.Text.Json.Nodes;
using WinBackground;

namespace ToolWatchdog.Tests;

/// <summary>0.10.0: right-hand's pause. With pause_file set, the pause file is checked (a broken one holds every tool's
/// writes, so it's a problem); an [[output]] with writes = true reads "paused", never stale, while its tool is paused,
/// and after the pause its age counts from when the pause ended. Logs and tasks are watched as ever. Invented tools
/// and products, a fake clock and fake tasks.</summary>
public sealed class PauseTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("watchdog-pause");
    private readonly List<(string Title, List<string> Lines)> notified = [];
    private DateTime now = new(2026, 11, 20, 10, 0, 0);   // a Friday: the newest entry (Tue 17th) is 3 working days old
    private readonly Dictionary<string, TaskInfo> tasks = new() { ["rooms sync"] = new("Ready", new DateTime(2026, 11, 20, 9, 45, 0), 0) };

    private static string Settings(string writes = "writes = true", string top = "pause_file = \"data/pause.json\"") => $$"""
        state_file = "state.json"
        log_file = "watchdog.log"
        confirm_runs = 1
        {{top}}

        [[output]]
        name = "Rooms booked"
        tool = "room-booker"
        files = "data/rooms/20*.md"
        date = "name"
        working_days = 2
        {{writes}}

        [[log]]
        name = "room watcher"
        file = "data/watcher.log"

        [tasks]
        names = ["rooms sync"]

        [review]
        file = "data/review.json"
        source = "watchdog"
        """;

    public PauseTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "data", "rooms"));
        File.WriteAllText(Path.Combine(dir, "data", "rooms", "2026-11-17.md"), "");
        File.WriteAllText(Path.Combine(dir, "data", "watcher.log"), "2026-11-20 09:30:00  alive\n");
        Write(Settings());
    }

    public void Dispose() => TestTemp.Delete(dir);

    private string PausePath => Path.Combine(dir, "data", "pause.json");

    private void Write(string settings) => File.WriteAllText(Path.Combine(dir, "config.toml"), settings);

    private static DateTimeOffset At(int day, int hour) => new(new DateTime(2026, 11, day, hour, 0, 0));

    private CliHost Host(TextWriter output) => new()
    {
        Out = output, Err = output, Env = name => name == "LOCALAPPDATA" ? dir : null, Now = () => now, TaskInfo = _ => tasks,
        Notify = (title, lines) => notified.Add((title, lines.ToList())), ProgramDir = dir,
        Hold = (_, _, _) => false,
    };

    private (int Code, string Out) Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), .. args], Host(output));
        return (code, output.ToString());
    }

    private List<Check> Checks() => ToolWatchdog.Checks.Run(Config.Load(Path.Combine(dir, "config.toml")), now, _ => tasks);

    private Check One(string name) => Checks().Single(c => c.Name == name);

    private JsonArray Items() => File.Exists(Path.Combine(dir, "data", "review.json"))
        ? JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "data", "review.json")))!["items"]!.AsArray() : [];

    [Fact]
    public void A_write_reads_paused_never_stale_while_its_tool_is_paused()
    {
        PauseFile.Pause(PausePath, null, At(18, 17), reason: "a test");
        var rooms = One("Rooms booked");
        Assert.True(rooms.Paused);
        Assert.False(rooms.Stale);
        var (code, output) = Run("check");
        Assert.Equal(0, code);
        Assert.Contains("paused output Rooms booked: paused (all) since Wed 18 Nov 17:00, until resumed: a test; 3 working days old (expected within 2 working days)\n", output);
        Assert.Contains("ok    pause  Pause file: reads; paused (all) since Wed 18 Nov 17:00, until resumed: a test\n", output);
        Assert.Equal("all 4 checks fine (outputs, watchers' logs, tasks, the pause file); 1 output paused with its tool\n", Run("check", "--brief").Out);
        Assert.Equal(true, (bool?)JsonNode.Parse(Run("check", "--json").Out)!.AsArray().Single(c => (string?)c!["name"] == "Rooms booked")!["paused"]);

        Run("run");
        Assert.Empty(notified);                // not raised
        Assert.Empty(Items());
    }

    [Fact]
    public void Its_own_pause_counts_and_another_tools_doesnt()
    {
        PauseFile.Pause(PausePath, ["teams-post"], At(18, 17));
        Assert.True(One("Rooms booked").Stale);
        PauseFile.Pause(PausePath, ["room-booker"], At(18, 17));
        Assert.True(One("Rooms booked").Paused);
    }

    [Fact]
    public void An_output_that_isnt_a_write_is_stale_whatever_the_pause()
    {
        Write(Settings(writes: ""));
        PauseFile.Pause(PausePath, null, At(18, 17));
        var rooms = One("Rooms booked");
        Assert.True(rooms.Stale);
        Assert.False(rooms.Paused);
    }

    [Fact]
    public void Logs_and_tasks_are_watched_while_paused()
    {
        PauseFile.Pause(PausePath, null, At(18, 17));
        now = new DateTime(2026, 11, 20, 15, 0, 0);   // the watcher quiet for five and a half hours
        Assert.True(One("room watcher").Stale);
    }

    [Fact]
    public void After_a_pause_the_age_counts_from_when_it_ended()
    {
        PauseFile.Pause(PausePath, null, At(16, 17));
        PauseFile.Resume(PausePath, null, At(19, 9));   // resumed Thursday 09:00: the window goes into the history
        var rooms = One("Rooms booked");
        Assert.False(rooms.Stale);
        Assert.False(rooms.Paused);
        Assert.Equal("1 working day since the pause ended Thu 19 Nov 09:00 (expected within 2 working days)", rooms.Detail);
        Assert.Equal(new DateTime(2026, 11, 17), rooms.Newest);   // the product itself, as found

        now = new DateTime(2026, 11, 24, 10, 0, 0);   // three working days after the pause: stale again
        Assert.True(One("Rooms booked").Stale);
    }

    [Fact]
    public void A_pause_whose_until_has_passed_counts_as_ended()
    {
        PauseFile.Pause(PausePath, null, At(16, 17), until: At(19, 12));   // over at Thursday noon; nothing has written since
        var rooms = One("Rooms booked");
        Assert.False(rooms.Paused);
        Assert.False(rooms.Stale);
        Assert.Contains("since the pause ended Thu 19 Nov 12:00", rooms.Detail);
    }

    [Fact]
    public void A_pause_that_ended_before_the_product_changes_nothing()
    {
        PauseFile.Pause(PausePath, null, At(9, 9));
        PauseFile.Resume(PausePath, null, At(10, 9));
        var rooms = One("Rooms booked");
        Assert.True(rooms.Stale);
        Assert.Equal("3 working days old (expected within 2 working days)", rooms.Detail);
    }

    [Fact]
    public void A_pause_file_that_wont_read_is_raised_and_writes_read_paused()
    {
        File.WriteAllText(PausePath, "{ not a pause file");
        var checks = Checks();
        var file = checks.Single(c => c.Kind == "pause");
        Assert.True(file.Stale);
        Assert.Contains("every tool's writes are held until it reads; `right-hand resume` rewrites it", file.Detail);
        Assert.StartsWith("paused (the pause file can't be read); ", checks.Single(c => c.Name == "Rooms booked").Detail);

        Run("run");
        var item = Assert.Single(Items());
        Assert.Equal(("pause", "Pause file", "stale"), ((string?)item!["kind"], (string?)item["name"], (string?)item["type"]));
        Assert.Single(notified);
    }

    [Fact]
    public void No_pause_file_yet_reads_as_nothing_paused_and_no_setting_no_check()
    {
        Assert.Equal("reads; nothing paused", One("Pause file").Detail);
        Write(Settings(top: ""));
        Assert.DoesNotContain(Checks(), c => c.Kind == "pause");
        PauseFile.Pause(PausePath, null, At(18, 17));
        Assert.True(One("Rooms booked").Stale);   // no pause_file: the output can't know about it
    }

    [Theory]
    [InlineData("writes = \"yes\"", "writes should be true or false")]
    [InlineData("writes = true\ntool = \"\"", "tool should be text")]
    public void Settings_that_wont_do_are_exit_2(string writes, string said)
    {
        Write(Settings(writes: writes).Replace("tool = \"room-booker\"\n", writes.Contains("tool") ? "" : "tool = \"room-booker\"\n"));
        var (code, output) = Run("check");
        Assert.Equal(2, code);
        Assert.Contains(said, output);
    }

    [Fact]
    public void Writes_needs_the_tool_whose_pause_it_follows()
    {
        Write(Settings().Replace("tool = \"room-booker\"\n", ""));
        var (code, output) = Run("check");
        Assert.Equal(2, code);
        Assert.Contains("writes = true needs tool", output);
    }
}
