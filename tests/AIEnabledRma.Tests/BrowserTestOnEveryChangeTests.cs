namespace AIEnabledRma.Tests;

/// <summary>
/// The browser test is a test of every change, not of a weekly reminder.
/// </summary>
/// <remarks>
/// <c>BrowserChatTests</c> skips when the machine has no Chromium-based browser. <c>ci.yml</c>'s test
/// step runs the whole solution, and the step after it fails the job when any test was skipped, so a
/// run without a browser is red rather than quietly short of a measurement. The two facts together
/// are what makes the browser test part of every push and pull request, instead of only of the weekly
/// job: the class is not filtered out, and a skip cannot pass. Both are pinned here, because either
/// one removed leaves the scheduled run as the only place the pages are driven.
/// </remarks>
public sealed class BrowserTestOnEveryChangeTests
{
    [Fact]
    public void The_browser_test_is_not_filtered_out_of_the_path_every_pull_request_takes()
    {
        var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "ci.yml"));

        var test = workflow.IndexOf("dotnet test AIEnabledRma.slnx", StringComparison.Ordinal);

        Assert.True(test >= 0, "ci.yml no longer runs the test suite at all.");

        var line = workflow[test..workflow.IndexOf('\n', test)];

        // The only exclusion is the scale shard, which needs a corpus far larger than the service's.
        Assert.Contains("FullyQualifiedName!~HybridScaleTests", line, StringComparison.Ordinal);
        Assert.DoesNotContain("BrowserChatTests", line, StringComparison.Ordinal);

        // The skip guard runs after it, so a run that could not drive the pages fails instead of
        // reporting a suite that only looks complete.
        var guard = workflow.IndexOf("Fail when any test was skipped", StringComparison.Ordinal);
        Assert.True(guard > test, "ci.yml has no skip guard after the test step, so a skipped browser test would pass.");
        Assert.Contains("Skipped:[[:space:]]+[1-9]", workflow[guard..], StringComparison.Ordinal);

        // The runner image is not trusted to have a browser, so the job names one before the suite
        // runs: the same install the scheduled job does, from the pin the project already carries.
        var browser = workflow.IndexOf("RMA_BROWSER_PATH", StringComparison.Ordinal);

        Assert.True(
            browser > 0 && browser < test,
            "ci.yml sets no browser before the test step, so the browser test can only skip on the runner.");
    }

    /// <summary>
    /// A skip is the honest answer on a machine with no browser, and a pass is not. The class says
    /// why it skipped, so a run that measured nothing is not read as a run that measured the pages.
    /// </summary>
    [Fact]
    public void A_runner_without_a_browser_reports_a_skip_rather_than_a_pass()
    {
        var test = File.ReadAllText(
            Path.Combine(Root(), "tests", "AIEnabledRma.Tests", "BrowserChatTests.cs"));

        Assert.Contains("Assert.Skip(", test, StringComparison.Ordinal);
        Assert.Contains("No Chromium-based browser is installed", test, StringComparison.Ordinal);
    }

    /// <summary>
    /// The scheduled run stays: the hosted runner's browser is an assumption about an image, and the
    /// weekly job is the check that the pages still work when that assumption is the only one made.
    /// </summary>
    [Fact]
    public void The_scheduled_run_still_exists_and_fails_on_a_skip()
    {
        var path = Path.Combine(Root(), ".github", "workflows", "browser-test-scheduled.yml");

        Assert.True(File.Exists(path), "the scheduled browser run was removed, so nothing catches a rotted page.");

        var workflow = File.ReadAllText(path);

        Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
        Assert.Contains("RMA_TEST_CONNECTION", workflow, StringComparison.Ordinal);
        Assert.Contains("No browser test passed", workflow, StringComparison.Ordinal);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }
}
