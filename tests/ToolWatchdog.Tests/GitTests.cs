using System.Diagnostics;
using WinBackground;

namespace ToolWatchdog.Tests;

/// <summary>0.12.0: [[git]], a repository a sync client could roll back, on a temporary git repository rolled back the
/// way OneDrive does it (a conflict copy of the branch ref left in .git).</summary>
public sealed class GitTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("git");
    private readonly List<string> notified = [];
    private readonly DateTime now = new(2026, 11, 18, 10, 0, 0);   // a Wednesday, inside the default hours

    private const string Settings = """
        state_file = "state/state.json"
        log_file = "state/watchdog.log"
        confirm_runs = 2

        [[git]]
        name = "Notes repo"
        repo = "notes"

        [review]
        file = "state/review.json"
        source = "watchdog"
        """;

    public GitTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "notes"));
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings);
        foreach (var args in new[] { "init -q -b main", "config user.name Alex Morgan", "config user.email alex@example.com", "config commit.gpgsign false" })
            Git(args.Split(' ', 3) is [var a, var b, var c] && a == "config" ? ["config", b, c] : args.Split(' '));
        File.WriteAllText(Path.Combine(dir, "notes", "a.md"), "a\n");
        Git("add", "a.md");
        Git("commit", "-q", "--no-verify", "-m", "First");
    }

    public void Dispose() => TestTemp.Delete(dir);

    private void Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = Path.Combine(dir, "notes"), RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private void RollBack() =>
        File.Copy(Path.Combine(dir, "notes", ".git", "refs", "heads", "main"), Path.Combine(dir, "notes", ".git", "refs", "heads", $"main-{Environment.GetEnvironmentVariable("COMPUTERNAME")}"));

    private Config Config => ToolWatchdog.Config.Load(Path.Combine(dir, "config.toml"));

    private Check Check() => Assert.Single(Checks.Run(Config, now, _ => new Dictionary<string, TaskInfo>()));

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
    public void The_settings_read_with_confirm_runs_1_by_default()
    {
        var rule = Assert.Single(Config.Gits);
        Assert.Equal(("Notes repo", Path.Combine(dir, "notes"), 1), (rule.Name, rule.Repo, rule.ConfirmRuns));
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings.Replace("repo = \"notes\"", "repo = \"notes\"\nconfirm_runs = 3", StringComparison.Ordinal));
        Assert.Equal(3, Assert.Single(Config.Gits).ConfirmRuns);
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings.Replace("repo = \"notes\"", "repo = \"notes\"\npush = true", StringComparison.Ordinal));
        Assert.Contains("unknown setting 'push'", Assert.Throws<UsageException>(() => Config).Message, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings.Replace("repo = \"notes\"", "", StringComparison.Ordinal));
        Assert.Contains("repo", Assert.Throws<UsageException>(() => Config).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_clean_repository_is_fine()
    {
        var check = Check();
        Assert.False(check.Stale);
        Assert.Equal("ok    git    Notes repo: no sign of a sync client's rollback", check.Line());
        Assert.Equal("all 1 checks fine (outputs, watchers' logs, tasks, git)\n", Run("check", "--brief").Out);
    }

    [Fact]
    public void A_rolled_back_repository_is_raised_on_the_first_pass_whatever_the_settings_confirm_runs()
    {
        RollBack();
        var check = Check();
        Assert.True(check.Stale);
        Assert.StartsWith("this folder's git state looks rolled back by a sync client: refs/heads/main-", check.Detail, StringComparison.Ordinal);
        Assert.EndsWith("nothing will commit until it's repaired (right-hand repair-git, a preview first; never git push --force)", check.Detail, StringComparison.Ordinal);
        Assert.Equal(1, Run("check").Code);

        Run("run");                             // confirm_runs = 2 at the top, 1 for [[git]]: raised now
        Assert.Single(notified);
        Assert.Contains("Notes repo", File.ReadAllText(Path.Combine(dir, "state", "review.json")), StringComparison.Ordinal);
        Run("run");
        Assert.Single(notified);                // and not again while it lasts
    }

    [Fact]
    public void A_folder_that_isnt_a_repository_is_skipped_with_why()
    {
        TestTemp.Delete(Path.Combine(dir, "notes"));
        Directory.CreateDirectory(Path.Combine(dir, "notes"));
        var check = Check();
        Assert.True(check.Skipped);
        Assert.False(check.Stale);
        Assert.StartsWith("couldn't check ", check.Detail, StringComparison.Ordinal);
    }
}
