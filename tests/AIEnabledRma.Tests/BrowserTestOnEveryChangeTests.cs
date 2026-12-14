namespace AIEnabledRma.Tests;

/// <summary>
/// The browser test is a test of every change, not of a weekly reminder.
/// </summary>
/// <remarks>
/// <c>BrowserChatTests</c> skips when the machine has no Chromium-based browser, so on a runner without
/// one the class skips and the step after the suite fails the job: a skip cannot read as a pass. What
/// makes the pages part of every push and pull request is therefore two facts in <c>ci.yml</c> — a
/// browser named before the suite runs, and a red run when any test was skipped. Both are pinned here,
/// because removing either leaves the weekly job as the only place the pages are driven.
/// </remarks>
public sealed class BrowserTestOnEveryChangeTests
{
    [Fact]
    public void A_browser_is_named_before_the_suite_and_a_skip_fails_the_run()
    {
        var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "ci.yml"));

        var test = workflow.IndexOf("dotnet test AIEnabledRma.slnx", StringComparison.Ordinal);

        Assert.True(test >= 0, "ci.yml no longer runs the test suite at all.");

        var line = workflow[test..workflow.IndexOf('\n', test)];

        // The only exclusion is the scale shard, which needs a corpus far larger than the service's.
        Assert.Contains("FullyQualifiedName!~HybridScaleTests", line, StringComparison.Ordinal);
        Assert.DoesNotContain("BrowserChatTests", line, StringComparison.Ordinal);

        // The runner image is not trusted to have a browser, so the job names one before the suite.
        var browser = workflow.IndexOf("RMA_BROWSER_PATH", StringComparison.Ordinal);

        Assert.True(
            browser > 0 && browser < test,
            "ci.yml sets no browser before the test step, so the browser test can only skip on the runner.");

        // And a run that could not drive the pages fails instead of reporting a suite that only looks
        // complete.
        var guard = workflow.IndexOf("Fail when any test was skipped", StringComparison.Ordinal);

        Assert.True(
            guard > test,
            "ci.yml has no skip guard after the test step, so a skipped browser test would pass.");

        Assert.Contains("Skipped:[[:space:]]+[1-9]", workflow[guard..], StringComparison.Ordinal);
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
