using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The weekly job that runs the browser test.
/// </summary>
/// <remarks>
/// `BrowserChatTests` skips without a browser, and every push has none, so the test proved a page only
/// on whichever workstation happened to have Edge. This file pins the job that gives it the three
/// things it skips without - a database, the built host and a named browser - and pins the one step
/// that makes the job mean something: a skip is a failure there.
/// </remarks>
public sealed class BrowserWorkflowTests
{
    private const string WorkflowPath = ".github/workflows/browser-test-scheduled.yml";

    [Fact]
    public void The_browser_test_runs_on_a_weekly_clock_and_by_hand()
    {
        var workflow = Workflow();

        // Monday 06:17 UTC: a weekday, so a red run has someone to read it, and off the hour because
        // GitHub's scheduler is busiest at :00.
        Assert.Contains("cron: \"17 6 * * 1\"", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void A_skipped_browser_test_fails_the_job()
    {
        var workflow = Workflow();

        // The filter is the test, and the two checks together say a run that passed something and a
        // run that skipped nothing. Without the second, a green run could be the one that proved
        // nothing.
        Assert.Contains("FullyQualifiedName~BrowserChatTests", workflow, StringComparison.Ordinal);
        Assert.Contains("if ! grep -Eq \"Passed:", workflow, StringComparison.Ordinal);
        Assert.Contains("A skip is not a measurement.", workflow, StringComparison.Ordinal);
        Assert.Contains("grep -q '\\[SKIP\\]'", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_job_supplies_the_database_and_the_browser_the_test_skips_without()
    {
        var workflow = Workflow();

        Assert.Contains("RMA_TEST_CONNECTION:", workflow, StringComparison.Ordinal);

        // The browser is the one the pinned package ships a driver for, and its path reaches the test
        // by name. Nothing new is added to the solution to make this job possible.
        Assert.Contains("RMA_BROWSER_PATH=", workflow, StringComparison.Ordinal);
        Assert.Contains("Directory.Packages.props", workflow, StringComparison.Ordinal);

        var version = Regex.Match(
            RepositoryFile("Directory.Packages.props"),
            "Include=\"Microsoft.Playwright\" Version=\"([^\"]+)\"");

        Assert.True(version.Success, "Microsoft.Playwright is not pinned, so the job cannot install it.");
        Assert.Contains("microsoft.playwright/$version", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_job_asks_for_no_write_and_pins_every_action()
    {
        var workflow = Workflow();

        Assert.Contains("permissions:", workflow, StringComparison.Ordinal);
        Assert.Contains("contents: read", workflow, StringComparison.Ordinal);

        // A floating tag is an action that can change under the job. Every `uses:` names a commit.
        foreach (Match action in Regex.Matches(workflow, @"uses: (?<name>\S+)@(?<ref>\S+)"))
        {
            Assert.Matches(@"^[0-9a-f]{40}$", action.Groups["ref"].Value);
        }

        // The same database image every other job uses, so a store that works here works there.
        Assert.Contains("pgvector/pgvector:pg16", workflow, StringComparison.Ordinal);
        Assert.Contains("pgvector/pgvector:pg16", RepositoryFile(".github/workflows/ci.yml"), StringComparison.Ordinal);
    }

    private static string Workflow() => RepositoryFile(WorkflowPath);

    private static string RepositoryFile(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath)).ReplaceLineEndings("\n");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }
}
