namespace AIEnabledRma.Tests;

/// <summary>
/// A scheduled job that fails with nobody watching is a silent failure. The alert workflow names
/// every scheduled workflow, reports a failed run as an issue, and uses only the repository token.
/// </summary>
public sealed class NightlyAlertWorkflowTests
{
    private static readonly string[] ScheduledWorkflows =
    [
        "mutation",
        "mutation-trials-scheduled",
        "browser-test-scheduled",
        "dependency-audit-scheduled",
        "hybrid-scale-scheduled",
        "restore-drill-scheduled",
    ];

    [Fact]
    public void A_failed_scheduled_run_opens_an_issue_for_every_scheduled_workflow()
    {
        var alert = RepositoryText(".github", "workflows", "nightly-alert.yml");

        Assert.Contains("workflow_run:", alert, StringComparison.Ordinal);
        Assert.Contains("types: [completed]", alert, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.conclusion == 'failure'", alert, StringComparison.Ordinal);

        // A named workflow also runs on pull requests, where a red run is already visible on the PR.
        // The alert is for the scheduled run that nobody watched, so it must require that event.
        Assert.Contains("github.event.workflow_run.event == 'schedule'", alert, StringComparison.Ordinal);

        // The repository token, not a personal access token: a secret nobody rotates is the way this
        // check stops working without anyone noticing.
        Assert.Contains("github.token", alert, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.", alert, StringComparison.Ordinal);

        Assert.Contains("contents: read", alert, StringComparison.Ordinal);
        Assert.Contains("issues: write", alert, StringComparison.Ordinal);

        foreach (var name in ScheduledWorkflows)
        {
            Assert.Contains($"      - {name}", alert, StringComparison.Ordinal);

            var workflow = RepositoryText(".github", "workflows", $"{name}.yml");
            Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
            Assert.Contains("cron:", workflow, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_workflow_adds_no_unpinned_action()
    {
        var alert = RepositoryText(".github", "workflows", "nightly-alert.yml");

        Assert.DoesNotContain("uses:", alert, StringComparison.Ordinal);
    }

    private static string RepositoryText(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");

        return File.ReadAllText(Path.Combine([root, .. parts]));
    }
}
