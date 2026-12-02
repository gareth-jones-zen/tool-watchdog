using System.Text.Json.Nodes;
using WinBackground;

namespace ToolWatchdog.Tests;

/// <summary>0.8.0: [[frontmatter]], markdown headers that must read, on a temporary folder of notes.</summary>
public sealed class FrontmatterTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "tool-watchdog-frontmatter-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> notified = [];
    private readonly DateTime now = new(2026, 11, 18, 10, 0, 0);   // a Wednesday, inside the default hours

    private const string Settings = """
        root = "notes"
        state_file = "state/state.json"
        log_file = "state/watchdog.log"

        [[frontmatter]]
        name = "Frontmatter"
        files = "notes/**/*.md"
        exclude = ["notes/archive/**", "notes/scratch"]
        fix = "my-fixer --fix"

        [review]
        file = "state/review.json"
        source = "watchdog"
        """;

    public FrontmatterTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "notes", "projects"));
        Directory.CreateDirectory(Path.Combine(dir, "notes", "archive", "2025"));
        Directory.CreateDirectory(Path.Combine(dir, "notes", "scratch"));
        Directory.CreateDirectory(Path.Combine(dir, "notes", ".git"));
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings);
        Write("projects/a.md", "---\ntitle: A plan\nstatus: 'On the list: specs done'\ntags: [a, b]\n---\n\nBody: anything goes here.\n");
        Write("projects/b.md", "# No header at all\n\nkey: value: fine in a body\n");
        Write("readme.md", "\uFEFF---\r\ntitle: Notes\r\n---\r\n");
        Write("archive/2025/old.md", "---\nsource: x \"FW: y\", received z\n---\n");   // excluded
        Write("scratch/s.md", "---\nstatus: a: b\n---\n");                              // excluded
        Write(".git/x.md", "---\nstatus: a: b\n---\n");                                  // a hidden folder isn't searched
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(dir, "notes", name.Replace('/', '\\'));
        File.WriteAllText(path, text);
        return path;
    }

    private Config Config => ToolWatchdog.Config.Load(Path.Combine(dir, "config.toml"));

    private Check Check(FrontmatterCache? cache = null) => Assert.Single(Checks.Run(Config, now, _ => new Dictionary<string, TaskInfo>(), cache));

    private CliHost Host(TextWriter output) => new()
    {
        Out = output,
        Err = output,
        Env = name => name == "LOCALAPPDATA" ? dir : null,
        Now = () => now,
        TaskInfo = _ => new Dictionary<string, TaskInfo>(),
        Notify = (title, lines) => notified.Add(title + ": " + string.Join(" / ", lines)),
        Task = () => throw new InvalidOperationException("no task here"),
        ProgramDir = dir,
        Hold = (_, _, _) => false,
    };

    private (int Code, string Out) Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), .. args], Host(output));
        return (code, output.ToString());
    }

    [Fact]
    public void Headers_that_read_are_fine_and_excluded_and_hidden_folders_are_left_out()
    {
        var check = Check();
        Assert.False(check.Stale);
        Assert.Equal("3 files, 2 with a header, all read", check.Detail);
        Assert.Equal("ok    frontmatter Frontmatter: 3 files, 2 with a header, all read", check.Line());
        Assert.Equal("all 1 checks fine (outputs, watchers' logs, tasks, frontmatter)\n", Run("check", "--brief").Out);
    }

    [Fact]
    public void A_header_that_doesnt_read_names_the_file_the_line_and_the_fix()
    {
        Write("projects/c.md", "---\ntitle: C\nstatus: On the list at No.3: specs done\n---\n");
        var check = Check();
        Assert.True(check.Stale);
        Assert.Equal($"1 file doesn't read: {Path.Combine("projects", "c.md")} line 3 (': ' in an unquoted value). Fix: my-fixer --fix", check.Detail);
        var finding = Assert.Single(check.Findings!);
        Assert.Equal((Path.Combine("projects", "c.md"), 3, "status: 'On the list at No.3: specs done'"), (finding.File, finding.Line, finding.Fixed));
        var json = JsonNode.Parse(Run("check", "--json").Out)!.AsArray().Single()!;
        Assert.Equal((4, 3), (json["files"]!.GetValue<int>(), json["headers"]!.GetValue<int>()));
        Assert.Equal(3, json["broken"]![0]!["line"]!.GetValue<int>());
        Assert.Equal(1, Run("check").Code);
    }

    [Fact]
    public void At_most_five_files_are_named_and_a_file_s_further_problems_counted()
    {
        for (var i = 1; i <= 7; i++)
            Write($"projects/broken-{i}.md", "---\nstatus: a: b\nsource: [x] and more\n---\n");
        var check = Check();
        Assert.StartsWith("7 files don't read: ", check.Detail);
        Assert.Contains($"{Path.Combine("projects", "broken-1.md")} line 2 (': ' in an unquoted value, and 1 more); ", check.Detail);
        Assert.EndsWith("; and 2 more. Fix: my-fixer --fix", check.Detail);
        Assert.Equal(14, check.Findings!.Count);
    }

    [Fact]
    public void An_online_only_file_is_skipped_not_read()
    {
        var path = Write("projects/c.md", "---\nstatus: a: b\n---\n");
        File.SetAttributes(path, FileAttributes.Offline);
        if (!File.GetAttributes(path).HasFlag(FileAttributes.Offline))
            return;   // the file system won't mark it: nothing to test here
        var check = Check();
        Assert.False(check.Stale);
        Assert.Equal("3 files, 2 with a header, all read; 1 not read (online-only or in use)", check.Detail);
    }

    [Fact]
    public void Only_files_changed_since_the_last_run_are_read_again()
    {
        var cacheFile = Config.FrontmatterCacheFile;
        Assert.Equal(Path.Combine(dir, "state", "state-frontmatter.json"), cacheFile);
        Assert.Equal(0, Run("check").Code);
        Assert.False(File.Exists(cacheFile));   // check never writes it
        Assert.Equal(0, Run("run").Code);
        Assert.True(File.Exists(cacheFile));

        var cache = FrontmatterCache.Load(cacheFile);
        Assert.False(Check(cache).Stale);
        Assert.Equal(0, cache.Read);           // all three from the cache

        var b = Write("projects/b.md", "---\nstatus: a: b\n---\n");
        File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddMinutes(1));
        cache = FrontmatterCache.Load(cacheFile);
        Assert.True(Check(cache).Stale);
        Assert.Equal(1, cache.Read);

        File.WriteAllText(cacheFile, "not json");
        cache = FrontmatterCache.Load(cacheFile);
        Check(cache);
        Assert.Equal(3, cache.Read);           // a cache that can't be read is no cache
    }

    [Fact]
    public void Run_raises_it_once_confirmed_and_clears_it_when_fixed()
    {
        var c = Write("projects/c.md", "---\nstatus: a: b\n---\n");
        Run("run");
        Assert.Empty(notified);                // seen once: not yet confirmed
        Run("run");
        Assert.Single(notified);
        Assert.Contains("Frontmatter: 1 file doesn't read", notified[0]);
        Run("run");
        Assert.Single(notified);               // raised once
        File.WriteAllText(c, "---\nstatus: 'a: b'\n---\n");
        File.SetLastWriteTimeUtc(c, DateTime.UtcNow.AddMinutes(1));
        Run("run");
        var item = Assert.Single(Config.Review!.Open().Items("watchdog"));
        Assert.Equal("frontmatter", (string?)item["kind"]);
        Assert.NotNull(item["cleared"]);
    }

    [Fact]
    public void No_files_is_fine()
    {
        File.WriteAllText(Path.Combine(dir, "config.toml"), "[[frontmatter]]\nname = \"None\"\nfiles = \"nowhere/**/*.md\"\n");
        Assert.Equal(("no files", false), (Check().Detail, Check().Stale));
    }

    [Theory]
    [InlineData("name = 'x'", "needs files")]
    [InlineData("files = 'a'", "needs name")]
    [InlineData("name = 'x'|files = 'a'|exclude = 3", "exclude should be a pattern or a list of them")]
    [InlineData("name = 'x'|files = 'a'|fix = ''", "fix should be text, and not empty")]
    [InlineData("name = 'x'|files = 'a'|days = 3", "unknown setting 'days'")]
    public void Frontmatter_settings_are_read_strictly(string lines, string message)
    {
        File.WriteAllText(Path.Combine(dir, "config.toml"), string.Join("\n", ["[[frontmatter]]", .. lines.Split('|'), ""]));
        Assert.Contains(message, Assert.Throws<UsageException>(() => Config).Message);
    }

    [Theory]
    [InlineData(@"C:\n\archive\**", @"C:\n\archive\x.md", true)]
    [InlineData(@"C:\n\archive\**", @"C:\n\archive\2025\x.md", true)]
    [InlineData(@"C:\n\archive", @"C:\n\archive\2025\x.md", true)]
    [InlineData(@"C:\n\archive", @"C:\n\archived\x.md", false)]
    [InlineData(@"C:\n\**\draft-*.md", @"C:\n\a\b\draft-1.md", true)]
    [InlineData(@"C:\n\**\draft-*.md", @"C:\n\draft-1.md", true)]
    [InlineData(@"C:\n\*.md", @"C:\n\a\x.md", false)]
    [InlineData("C:/n/ARCHIVE/**", @"C:\n\archive\x.md", true)]
    public void Exclude_patterns_match_full_paths(string pattern, string path, bool excluded) =>
        Assert.Equal(excluded, Checks.ExcludePattern(pattern).IsMatch(path));

    [Fact]
    public void The_template_mentions_frontmatter_and_still_loads()
    {
        var path = ToolWatchdog.Config.CreateDefault(Path.Combine(dir, "fresh", "config.toml"));
        Assert.Contains("[[frontmatter]]", File.ReadAllText(path));
        Assert.Empty(ToolWatchdog.Config.Load(path).Frontmatters);
    }
}
