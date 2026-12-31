using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The code scanning workflow is the one check that reads the source for flaws the build and the
/// tests do not see. It is advisory, so nothing fails when it is deleted except its own absence;
/// these assertions keep it present, scoped to the repository's languages and pinned the same way
/// every other workflow pins its actions.
/// </summary>
public sealed class CodeqlWorkflowTests
{
    private const string WorkflowPath = ".github/workflows/codeql.yml";

    [Fact]
    public void The_workflow_runs_on_changes_to_main_and_pull_requests()
    {
        var workflow = Workflow();

        Assert.Contains("pull_request:", workflow, StringComparison.Ordinal);
        Assert.Contains("push:", workflow, StringComparison.Ordinal);
        Assert.Contains("branches: [main]", workflow, StringComparison.Ordinal);
        Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);

        // pull_request_target runs in the base repository's context with its token, which turns a
        // fork's pull request into a write path. Nothing here needs it.
        Assert.DoesNotContain("pull_request_target", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_workflow_has_the_least_permission_code_scanning_needs()
    {
        var workflow = Workflow();

        Assert.Contains("contents: read", workflow, StringComparison.Ordinal);
        Assert.Contains("actions: read", workflow, StringComparison.Ordinal);
        Assert.Contains("security-events: write", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("write-all", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_shipped_languages_are_analyzed()
    {
        var workflow = Workflow();

        Assert.Contains("language: [csharp, javascript-typescript]", workflow, StringComparison.Ordinal);
        Assert.Contains("languages: csharp", workflow, StringComparison.Ordinal);
        Assert.Contains("languages: javascript-typescript", workflow, StringComparison.Ordinal);
        Assert.Contains("build-mode: manual", workflow, StringComparison.Ordinal);
        Assert.Contains("dotnet restore AIEnabledRma.slnx --locked-mode", workflow, StringComparison.Ordinal);
        Assert.Contains("category: \"/language:${{ matrix.language }}\"", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_action_is_pinned_to_a_commit_sha()
    {
        var workflow = Workflow();

        var uses = Regex.Matches(workflow, @"uses:\s*(\S+)")
            .Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .ToArray();

        Assert.NotEmpty(uses);
        Assert.Contains(uses, use => use.StartsWith("github/codeql-action/init@", StringComparison.Ordinal));
        Assert.Contains(uses, use => use.StartsWith("github/codeql-action/analyze@", StringComparison.Ordinal));

        foreach (var use in uses)
        {
            var pinned = Regex.Match(use, @"^[^@]+@(?<sha>[0-9a-f]{40})$", RegexOptions.CultureInvariant);
            Assert.True(pinned.Success, $"action {use} is not pinned to a 40-character commit sha.");

            var line = workflow
                .Split('\n')
                .First(candidate => candidate.Contains("uses:", StringComparison.Ordinal)
                    && candidate.Contains(use, StringComparison.Ordinal));
            Assert.Matches(@"# v[0-9]+\.[0-9]+\.[0-9]+$", line.TrimEnd());
        }
    }

    [Fact]
    public void The_codeql_actions_share_one_release()
    {
        var workflow = Workflow();

        var codeql = Regex.Matches(workflow, @"github/codeql-action/\w+@([0-9a-f]{40}) # (v[0-9.]+)")
            .Cast<Match>()
            .Select(match => (Sha: match.Groups[1].Value, Version: match.Groups[2].Value))
            .ToArray();

        Assert.True(codeql.Length >= 2, "the workflow does not initialize and analyze with CodeQL.");
        Assert.Single(codeql.Select(entry => entry.Sha).Distinct());
        Assert.Single(codeql.Select(entry => entry.Version).Distinct());
    }

    private static string Workflow() =>
        TestRepo.RepositoryText(".github", "workflows", "codeql.yml").ReplaceLineEndings("\n");
}
