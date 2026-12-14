using RepoCommit;

namespace ToolWatchdog;

public static partial class Checks
{
    /// <summary>A [[git]] (0.12.0): background-tools-lib's SyncRollback on the repository, strong signals only (no
    /// untracked-file listing). A strong signal is stale, with the reasons and the repair; a repository the check can't
    /// read (not a repository, git missing) is skipped, with why. Read-only, as every check is: git is run without its
    /// optional locks.</summary>
    public static Check Git(GitRule rule)
    {
        var check = new Check { Kind = "git", Name = rule.Name, ConfirmRuns = rule.ConfirmRuns };
        var report = SyncRollback.Check(rule.Repo, weak: false);
        if (report.Blocks)
        {
            check.Stale = true;
            check.Detail = $"{report.Summary}: nothing will commit until it's repaired (right-hand repair-git, a preview first; never git push --force)";
        }
        else if (report.Error is { } error)
        {
            check.Skipped = true;
            check.Detail = $"couldn't check {rule.Repo}: {error}";
        }
        else
            check.Detail = "no sign of a sync client's rollback";
        return check;
    }
}
