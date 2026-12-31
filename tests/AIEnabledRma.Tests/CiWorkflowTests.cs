using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The workflow has to run on the branch that ships, and the two expensive jobs have to stay jobs.
/// </summary>
/// <remarks>
/// This repository spent a stretch with a CI file that triggered only on pull requests and manual
/// dispatches. Twenty commits were pushed to main and validated by nothing: the last recorded run was
/// a failure from days earlier. The trigger is a one-line property with a large consequence, so it is
/// asserted here rather than trusted to survive the next edit of the file's comment block. The two
/// job assertions guard the same kind of deletion: a job that stops existing leaves no run to go red.
/// </remarks>
public sealed class CiWorkflowTests
{
    private const string WorkflowPath = ".github/workflows/ci.yml";
    private const string SecretScanPath = ".github/workflows/secrets.yml";

    [Fact]
    public void Every_commit_is_scanned_for_credentials()
    {
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), SecretScanPath));

        // A separate workflow on purpose: ci.yml starts on a documentation-only change and skips its
        // steps, so nothing there reads the text - and a key pasted into a document is still a key.
        // No paths-ignore may appear in the trigger block.
        var triggers = Triggers(workflow);
        Assert.Contains("push:", triggers, StringComparison.Ordinal);
        Assert.Contains("pull_request:", triggers, StringComparison.Ordinal);
        Assert.DoesNotContain("paths-ignore", triggers, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", triggers, StringComparison.Ordinal);

        // Inspect the history, not the working tree: a deleted credential is still in the objects.
        Assert.Contains("fetch-depth: 0", workflow, StringComparison.Ordinal);
        Assert.Contains("--log-opts=--all", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("--no-git", workflow, StringComparison.Ordinal);

        // The scanner is the pinned digest that was measured, not a moving tag.
        Assert.Contains(
            "gitleaks@sha256:cdbb7c955abce02001a9f6c9f602fb195b7fadc1e812065883f695d1eeaba854",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("--config /repo/.gitleaks.toml", workflow, StringComparison.Ordinal);
        Assert.Contains("--redact", workflow, StringComparison.Ordinal);
        Assert.Contains("--exit-code 1", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Main_is_checked_on_push()
    {
        var triggers = Triggers(File.ReadAllText(WorkflowFile(RepositoryRoot())));

        Assert.Contains("push:", triggers, StringComparison.Ordinal);

        // The branches list is what makes the push trigger cover main; a push trigger with no filter
        // would also cover main, but this workflow pins it so a throwaway branch costs nothing.
        Assert.Matches(
            new Regex(@"push:\s*\r?\n(?:[ \t]+.*\r?\n)*?[ \t]+branches:\s*\[[^\]]*\bmain\b", RegexOptions.CultureInvariant),
            triggers);
    }

    [Fact]
    public void The_image_check_is_a_job_of_its_own()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.Contains("runtime-images:", workflow, StringComparison.Ordinal);
        Assert.Contains("run: ./scripts/verify-images.sh", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_auth_gate_is_a_job_of_its_own()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.Contains("auth-flows:", workflow, StringComparison.Ordinal);
        Assert.Contains("run: ./scripts/verify-auth.sh", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// The restore drill is a job, because it is the only check that speaks for the way back from a
    /// lost database: migrations are forward-only and <c>reset --force</c> drops the schema.
    /// </summary>
    /// <remarks>
    /// It is separate from build-and-test on purpose. It publishes its own tool and moves a dump
    /// between containers, needs neither the SDK nor the service database that job provisions, and
    /// a shared job would make its timeout the other job's.
    /// </remarks>
    [Fact]
    public void The_restore_drill_is_a_job_of_its_own()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.Contains("restore-drill:", workflow, StringComparison.Ordinal);

        // Through the script the docs give a machine without age: the runner image carries none, and
        // an apt step for it failed the job about the runner instead of about the backup.
        Assert.Contains("run: ./scripts/with-age.sh ./scripts/restore-drill.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 20", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// The solution is built by the SDK it declares, not by whichever one the runner happens to
    /// have installed.
    /// </summary>
    /// <remarks>
    /// Both failures on main before this were one cause: <c>setup-dotnet</c> installed 10.0.x, the
    /// runner image also shipped SDK 11.0.100, and the CLI selected 11 — whose StaticWebAssets
    /// targets fail the Web project with "scoped css bundles do not have matching endpoints".
    /// Installing a version and using it are different things, so the version is pinned where every
    /// dotnet command reads it: global.json. rollForward is latestFeature, which keeps the band at
    /// 10.0 and allows a later patch, rather than accepting the next major.
    /// </remarks>
    [Fact]
    public void The_sdk_is_pinned_to_the_version_the_solution_targets()
    {
        var root = RepositoryRoot();
        var global = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "global.json"))).RootElement.GetProperty("sdk");

        var version = global.GetProperty("version").GetString();

        Assert.NotNull(version);
        Assert.StartsWith("10.0.", version, StringComparison.Ordinal);
        Assert.Equal("latestFeature", global.GetProperty("rollForward").GetString());

        // A prerelease would roll forward past the band the lock files were restored against.
        Assert.False(global.GetProperty("allowPrerelease").GetBoolean());

        // The workflow asks for the same major, so setup-dotnet installs an SDK the pin accepts.
        var workflow = File.ReadAllText(WorkflowFile(root));

        Assert.Contains("dotnet-version: \"10.0.x\"", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// A failed build has to report itself. The first two runs on main both failed at that step and
    /// the API answered only "Process completed with exit code 1", because the compiler's message
    /// lives in a step log that needs a token to read. The step now tees its output, leaves a binlog,
    /// and re-emits the diagnostics as annotations, which are readable without one.
    /// </summary>
    [Fact]
    public void A_failed_build_reports_its_diagnostics_as_annotations()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.Contains("-bl:build.binlog", workflow, StringComparison.Ordinal);
        Assert.Contains("| tee build.log", workflow, StringComparison.Ordinal);

        // The replay is one sed, not a loop that prints each line: the annotation prefix and the cap
        // live in the same expression, and a line longer than the cap cannot swallow the next one.
        Assert.Contains("sed 's/^\\(.\\{0,400\\}\\).*/::error::\\1/'", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same requirement for the test run. A failed test is named in the step log, and the step log
    /// needs a token: the red Test step on main answered only "Process completed with exit code 1", so
    /// naming the one test it failed took two local runs of the suite. The step replays the failing
    /// lines as annotations now, and this pins it.
    /// </summary>
    [Fact]
    public void A_failed_test_reports_the_failing_names_as_annotations()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        // The step itself, so the build's own replay cannot satisfy these assertions.
        var start = workflow.IndexOf("      - name: Test", StringComparison.Ordinal);

        Assert.True(start >= 0, "ci.yml has no Test step.");

        var rest = workflow[start..];
        var next = rest.IndexOf("\n      - name: ", StringComparison.Ordinal);
        var step = next > 0 ? rest[..next] : rest;

        Assert.Contains("| tee test.log", step, StringComparison.Ordinal);
        Assert.Contains("grep -E '^  Failed ' test.log", step, StringComparison.Ordinal);
        Assert.Contains("::error::dotnet test failed with exit code $status", step, StringComparison.Ordinal);

        // And it fails the job with the test command's status, not with the status of the loop that
        // printed the annotations: a step that ended in 0 would report a red suite as green.
        Assert.Contains("status=${PIPESTATUS[0]}", step, StringComparison.Ordinal);
        Assert.Contains("exit \"$status\"", step, StringComparison.Ordinal);
    }

    /// <summary>
    /// Main's runs are not cancelled by the next push. A cancelled run reports nothing, so cancelling
    /// the only run of a commit on main recreates the state this file exists to prevent: a branch
    /// that ships with no green run to show for it. Pull requests still cancel their predecessor.
    /// </summary>
    [Fact]
    public void Main_runs_are_not_cancelled_by_a_later_push()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.DoesNotContain("cancel-in-progress: true", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "cancel-in-progress: ${{ github.event_name == 'pull_request' }}",
            workflow,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The image job shares the buildx cache, and the auth job builds the same tool server image on
    /// another machine. Without a cache each run compiles the SDK stage twice, which is the cost this
    /// workflow's own comment block says to keep down.
    /// </summary>
    [Fact]
    public void The_image_job_shares_the_layer_cache()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        Assert.Contains("RMA_IMAGE_CACHE: \"1\"", workflow, StringComparison.Ordinal);

        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "verify-images.sh"));

        Assert.Contains("--cache-from \"type=gha,scope=$name\"", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A documentation-only change has to satisfy the same seven required checks as any other, so the
    /// run must start and then skip the work. A `paths-ignore` filter was cheaper and left the check
    /// absent, which is why a docs-only push to main needed an admin bypass.
    /// </summary>
    [Fact]
    public void A_documentation_only_change_starts_every_job_and_skips_its_work()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));

        // The key, not the word: the file's own header explains what the filter used to be, and a
        // search for the word would read that sentence as a filter.
        var triggers = Triggers(workflow);
        Assert.DoesNotContain("paths-ignore:", triggers, StringComparison.Ordinal);
        Assert.DoesNotContain("paths:", triggers, StringComparison.Ordinal);

        var jobs = JobBlocks(workflow);

        Assert.Equal(
            ["auth-flows", "build-and-test", "dependency-audit", "image-scan", "restore-drill", "runtime-images", "test-shard"],
            jobs.Keys.Order(StringComparer.Ordinal));

        // The required check is now the aggregate wrapper. It runs no work of its own, so it has
        // nothing to skip: the shards and the audit are the jobs that ask the scope question and
        // skip their heavy steps. The wrapper still has to stay cheap.
        var wrapper = jobs["build-and-test"];

        Assert.DoesNotContain("actions/checkout", wrapper, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet restore", wrapper, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet build", wrapper, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet test", wrapper, StringComparison.Ordinal);
        Assert.Contains("needs: [test-shard, dependency-audit]", wrapper, StringComparison.Ordinal);
        Assert.Contains("if: ${{ always() }}", wrapper, StringComparison.Ordinal);

        foreach (var (name, block) in jobs.Where(job => job.Key != "build-and-test"))
        {
            Assert.True(
                block.Contains("bash ./scripts/docs-only.sh", StringComparison.Ordinal),
                $"{name} does not ask whether the change is documentation");
            Assert.True(
                block.Contains("if: steps.scope.outputs.documentation != 'true'", StringComparison.Ordinal),
                $"{name} has no step that waits for the scope answer");
            Assert.True(
                block.Contains("Documentation only - nothing to run", StringComparison.Ordinal),
                $"{name} does not say in a step of its own that it measured nothing");
        }
    }

    /// <summary>
    /// The required check context on main is exactly <c>build-and-test</c>. A matrix job reports
    /// as <c>test-shard (1)</c>, so the required check has to be the non-matrix aggregate job that
    /// depends on the shards and the audit, and it has to fail when either one did not pass.
    /// </summary>
    [Fact]
    public void The_required_check_is_the_aggregate_wrapper_over_the_shards_and_audit()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));
        var jobs = JobBlocks(workflow);

        var wrapper = jobs["build-and-test"];

        Assert.Contains("name: build-and-test", wrapper, StringComparison.Ordinal);
        Assert.Contains("needs: [test-shard, dependency-audit]", wrapper, StringComparison.Ordinal);
        Assert.Contains("needs['test-shard'].result", wrapper, StringComparison.Ordinal);
        Assert.Contains("needs['dependency-audit'].result", wrapper, StringComparison.Ordinal);
        Assert.Contains("if: ${{ always() }}", wrapper, StringComparison.Ordinal);
        Assert.Contains("exit \"$status\"", wrapper, StringComparison.Ordinal);

        // The shard job is the matrix; its check names carry a shard suffix, so it cannot be the
        // required check and must not reuse the required name.
        var shards = jobs["test-shard"];

        Assert.Contains("strategy:", shards, StringComparison.Ordinal);
        Assert.Contains("matrix:", shards, StringComparison.Ordinal);
        Assert.Contains("shard: [1, 2, 3, 4]", shards, StringComparison.Ordinal);
        Assert.Contains("fail-fast: false", shards, StringComparison.Ordinal);
        Assert.DoesNotContain("name: build-and-test", shards, StringComparison.Ordinal);
        Assert.Contains("/scripts/test-shard.sh", shards, StringComparison.Ordinal);
        Assert.Contains("strategy.job-total", shards, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sharding the tests must not drop any check the single build-and-test job did: restore, build
    /// with annotations, the EF model check, the Playwright browser, the test run with the scale
    /// exclusion, the skip and no-tests guards, and the dependency audit.
    /// </summary>
    [Fact]
    public void The_shards_and_audit_keep_every_check_the_single_job_ran()
    {
        var workflow = File.ReadAllText(WorkflowFile(RepositoryRoot()));
        var jobs = JobBlocks(workflow);
        var shards = jobs["test-shard"];
        var audit = jobs["dependency-audit"];

        foreach (var check in new[]
                 {
                     "pgvector/pgvector:pg16",
                     "RMA_TEST_CONNECTION",
                     "fetch-depth: 0",
                     "dotnet restore AIEnabledRma.slnx --locked-mode",
                     "-bl:build.binlog",
                     "dotnet tool restore",
                     "dotnet ef migrations has-pending-model-changes",
                     "matrix.shard == 1",
                     "RMA_BROWSER_PATH",
                     "dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build --list-tests",
                     "FullyQualifiedName!~HybridScaleTests",
                     "Fail when any test was skipped",
                     "Total tests:[[:space:]]+[1-9]",
                 })
        {
            Assert.Contains(check, shards, StringComparison.Ordinal);
        }

        foreach (var check in new[]
                 {
                     "fetch-depth: 0",
                     "dotnet restore AIEnabledRma.slnx --locked-mode",
                     "dotnet list AIEnabledRma.slnx package --vulnerable --include-transitive",
                     "has the following vulnerable packages",
                 })
        {
            Assert.Contains(check, audit, StringComparison.Ordinal);
        }

        Assert.Contains("if: steps.scope.outputs.documentation != 'true'", shards, StringComparison.Ordinal);
        Assert.Contains("if: steps.scope.outputs.documentation != 'true'", audit, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same rule in the other workflow whose job name is one of the seven: a skipped run leaves
    /// that check absent, so a docs-only change starts this job and skips the rehearsal.
    /// </summary>
    [Fact]
    public void The_release_rehearsal_starts_on_a_documentation_only_change_too()
    {
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "release-rehearsal.yml"));

        Assert.DoesNotContain("paths-ignore", workflow, StringComparison.Ordinal);
        Assert.Contains("bash ./scripts/docs-only.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("if: steps.scope.outputs.documentation != 'true'", workflow, StringComparison.Ordinal);
        Assert.Contains("run: ./scripts/release-rehearsal.sh", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// The decision itself, with no repository history: root-level markdown and docs/ are
    /// documentation, and knowledge-base/ is not, because its markdown is corpus data the suite reads.
    /// </summary>
    [Theory]
    [InlineData("README.md\ndocs/design.md\n", "documentation=true")]
    [InlineData("plan.md\nprogress.md\n", "documentation=true")]
    [InlineData("docs/design.md\ndocs/operations.md\n", "documentation=true")]
    [InlineData("knowledge-base/kb-0001.md\n", "documentation=false")]
    [InlineData("README.md\nsrc/AIEnabledRma.Web/Program.cs\n", "documentation=false")]
    [InlineData("docs/design.md\ntools/DbAdmin/Program.cs\n", "documentation=false")]
    [InlineData("LICENSE\n", "documentation=false")]
    public void The_scope_script_says_which_changes_are_documentation_only(string changed, string expected)
    {
        var (exit, output, error) = RunWithInput(changed, "bash", "scripts/docs-only.sh", "--paths");

        Assert.Equal(0, exit);
        Assert.Contains(expected, output, StringComparison.Ordinal);

        // The decision is on stdout, where a caller reads it; a diagnostic on that stream would be
        // read as the answer.
        Assert.DoesNotContain("documentation=", error, StringComparison.Ordinal);
    }

    /// <summary>
    /// The text between the top-level <c>on:</c> key and the next top-level key, so a <c>branches:</c>
    /// under some future step cannot satisfy the assertion.
    /// </summary>
    private static string Triggers(string workflow)
    {
        var start = workflow.IndexOf("\non:", StringComparison.Ordinal);

        Assert.True(start >= 0, "the workflow has no on: block");

        var end = workflow.IndexOf("\npermissions:", start, StringComparison.Ordinal);

        Assert.True(end > start, "the on: block has no end");

        return workflow[start..end];
    }

    /// <summary>
    /// The jobs of a workflow, keyed by name. Read from the <c>jobs:</c> key onwards, because the
    /// workflow-level <c>concurrency:</c> block also carries two-space keys.
    /// </summary>
    private static Dictionary<string, string> JobBlocks(string workflow)
    {
        var start = workflow.IndexOf("\njobs:", StringComparison.Ordinal);

        Assert.True(start >= 0, "the workflow has no jobs: block");

        workflow = workflow[start..];

        var headers = Regex.Matches(workflow, @"(?m)^  (?<name>[a-z][a-z0-9-]*):");
        var jobs = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index < headers.Count; index++)
        {
            var header = headers[index];
            var end = index + 1 < headers.Count ? headers[index + 1].Index : workflow.Length;

            jobs[header.Groups["name"].Value] = workflow[header.Index..end];
        }

        return jobs;
    }

    private static (int ExitCode, string Output, string Error) RunWithInput(
        string input, string file, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException($"{file} could not be started.");

        process.StandardInput.Write(input);
        process.StandardInput.Close();

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

    private static string WorkflowFile(string root) => Path.Combine(root, ".github", "workflows", "ci.yml");

    /// <summary>
    /// Walks up from the test binary to the solution directory. The RAG project copies the corpus next
    /// to the binary, so stopping at the first directory with a knowledge-base would find a build
    /// artifact instead of the checkout.
    /// </summary>
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }
}
