using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The red-first mutant trial. Its rows are the evidence behind the "pinned" claims in the mutation
/// journal, and its checks are what keep that evidence runnable rather than remembered.
/// </summary>
/// <remarks>
/// The trial itself lived in a temporary directory for two passes — 28 string and statement survivors,
/// then 22 boundaries, orderings and matching modes — and a harness that only exists on one machine is
/// a claim nobody can rerun when the evaluator moves. Moving a line by a few rows is all it takes for
/// a row to test a mutation it never applied, so the script resolves every row against the file before
/// it starts and refuses a run that produced fewer results than rows.
/// </remarks>
public sealed class MutationTrialTests
{
    [Theory]
    [InlineData("mutation/trials/policy-strings-and-statements.txt", 28)]
    [InlineData("mutation/trials/policy-boundaries-and-matching.txt", 16)]
    [InlineData("mutation/trials/operations-service.txt", 69)]
    [InlineData("mutation/trials/name-pass-model.txt", 4)]
    [InlineData("mutation/trials/scope-guard.txt", 15)]
    [InlineData("mutation/trials/scope-vocabulary.txt", 3)]
    public void The_committed_lists_hold_the_rows_the_journal_records(string list, int rows)
    {
        var path = Path.Combine(RepositoryRoot(), list.Replace('/', Path.DirectorySeparatorChar));
        var mutants = File.ReadAllLines(path)
            .Where(row => row.Length > 0 && !row.StartsWith('#') && row.Contains('@'))
            .ToList();

        // 28 and 16 are the two numbers the journal claims were killed red first; a list that quietly
        // lost a row would still pass every check below, because it would agree with itself. The
        // boundary list is 16: the 20 distinct mutants the 22-row pass ran (239 and 240 were listed
        // three times each), less the five that lived in `RmaPolicyEvaluator.IsInWarranty` when that
        // helper was deleted on 2026-12-03, plus the return-window boundary the separate hand trial
        // found on line 115.
        Assert.Equal(rows, mutants.Count);

        foreach (var mutant in mutants)
        {
            var fields = mutant.Split('@');

            // Four fields, because the replacement is often `||`: a pipe-separated row could not carry
            // the one mutant that turned the region gate into "escalate everything".
            Assert.Equal(4, fields.Length);
            Assert.True(int.TryParse(fields[0], out _), $"Not a line number: {mutant}");
            Assert.NotEmpty(fields[3]);
        }
    }

    [Theory]
    [InlineData("mutation/trials/policy-strings-and-statements.txt", "src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs", "src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj")]
    [InlineData("mutation/trials/policy-boundaries-and-matching.txt", "src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs", "src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj")]
    [InlineData("mutation/trials/operations-service.txt", "src/AIEnabledRma.Domain/Operations/Operations.cs", "src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj")]
    [InlineData("mutation/trials/name-pass-model.txt", "src/AIEnabledRma.Ai/ModelNameRecognizer.cs", "src/AIEnabledRma.Ai/AIEnabledRma.Ai.csproj")]
    [InlineData("mutation/trials/scope-guard.txt", "src/AIEnabledRma.Domain/Triage/ScopeGuard.cs", "src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj")]
    [InlineData("mutation/trials/scope-vocabulary.txt", "src/AIEnabledRma.Domain/Triage/ScopeGuardVocabulary.cs", "src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj")]
    public void Every_committed_row_still_resolves_against_its_file(string list, string file, string project)
    {
        var (exit, output, error) = Bash(
            "scripts/mutation-trial.sh", "--check", "--file", file, "--project", project, list);

        Assert.Equal(0, exit);
        Assert.Contains("resolved", output, StringComparison.Ordinal);
        Assert.DoesNotContain("does not contain", error, StringComparison.Ordinal);
        Assert.DoesNotContain("has no line", error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every list is run, not only the six with an expectation written beside them here: the driver
    /// reads the directory, and each list names the file it mutates, the project that file builds in
    /// and the class that controls it, so a list is run by being committed.
    /// </summary>
    /// <remarks>
    /// The header is what the schedule runs a list with, so a list that names nothing would be run
    /// against the policy evaluator's defaults - an hour of moulding a file it does not mention, with
    /// rows that do not resolve as the only sign. The driver refuses that list; this asserts no
    /// committed one is in that state.
    /// </remarks>
    [Fact]
    public void Every_committed_list_is_run_by_the_driver_from_its_own_header()
    {
        var (exit, output, error) = Bash("scripts/mutation-trials.sh", "--check");

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);

        // Every list in the directory, not a list of them: a new one is covered the day it is added.
        var lists = Directory.GetFiles(Path.Combine(RepositoryRoot(), "mutation", "trials"), "*.txt");

        Assert.Contains($"{lists.Length} list(s)", output, StringComparison.Ordinal);

        foreach (var list in lists)
        {
            var lines = File.ReadAllLines(list);

            foreach (var field in new[] { "file", "project", "control" })
            {
                Assert.Single(
                    lines,
                    line => line.StartsWith($"# trial: {field} ", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void A_row_that_no_longer_matches_its_line_fails_the_check()
    {
        var list = Path.Combine(Path.GetTempPath(), $"mutation-trial-{Guid.NewGuid():N}.txt");
        File.WriteAllText(list, "31@text the evaluator does not have on that line@x@SomeTests\n");

        try
        {
            var (exit, _, error) = Bash("scripts/mutation-trial.sh", "--check", list);

            // This is the failure the check exists for: without it, a moved line turns into a row that
            // applies nothing, runs a green test and reports the mutant as survived - or worse, is
            // recorded as killed by a test that never saw it.
            Assert.NotEqual(0, exit);
            Assert.Contains("does not contain", error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(list);
        }
    }

    /// <summary>
    /// A row whose mutant hangs its test host has to fail that row in bounded time. Unbounded, one
    /// hanging row holds the job until the 300-minute ceiling and every list after it never runs - the
    /// loss the driver's "keep going" exists to prevent, arriving through the row instead of the list.
    /// </summary>
    /// <remarks>
    /// Both runs are bounded, the mutated class and the unmutated control, and the bound is the same
    /// for each: a test host that never answers is a fault of that host, not of how long the rest of
    /// the list takes. Ten minutes is twenty times the slowest row measured here (about 29 s on this
    /// machine), so the bound only fires on a hang.
    /// </remarks>
    [Fact]
    public void A_row_that_hangs_fails_in_bounded_time_instead_of_taking_the_job()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // The budget, and it can be overridden - which is how the bound itself is proved with a
        // second rather than ten minutes.
        Assert.Contains("TRIAL_TIMEOUT=${TRIAL_TIMEOUT:-600}", script, StringComparison.Ordinal);

        // One mutant's host, and the control class once at the end: both are wrapped, or the last
        // thing a run does is the one thing that can hang it.
        Assert.Equal(2, Regex.Matches(script, "timeout \"\\$TRIAL_TIMEOUT\" docker run").Count);

        // A killed run is a verdict of its own rather than an empty result that reads like a build
        // that printed nothing: 124 is what `timeout` returns, and both call sites have to read it.
        Assert.Equal(2, Regex.Matches(script, "\\$\\{PIPESTATUS\\[0\\]\\}\" = 124 \\]").Count);
        Assert.Contains("verdict=TIMEOUT", script, StringComparison.Ordinal);

        // And a machine without `timeout` refuses the run instead of quietly going unbounded.
        Assert.Contains("timeout is required", script, StringComparison.Ordinal);

        // A timeout kills the client, not the container, and the container can still write the file
        // the row mutated after a restore: measured 2026-12-07, one row killed after a second left
        // `ScopeGuardVocabulary.cs` with its null guard deleted and the next run could not resolve a
        // row against it. So the timeout path stops the container by name and restores until the bytes
        // match what the run started with.
        Assert.Contains("docker rm -f \"$CONTAINER\"", script, StringComparison.Ordinal);
        Assert.Contains("cmp -s \"$PRISTINE\" \"$FILE\"", script, StringComparison.Ordinal);
        Assert.Contains("--name \"$CONTAINER\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void A_partial_run_is_a_failure_and_the_file_is_always_restored()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // Fewer results than rows has to fail the run, not shorten the log: the first 22-mutant pass
        // wrote 21 rows and looked complete until the list was counted.
        Assert.Contains("\"$number\" -ne \"$ROW_COUNT\"", script, StringComparison.Ordinal);
        Assert.Contains("a short log is not a complete run", script, StringComparison.Ordinal);

        // A survivor is the whole point of the file, and so is a row that produced no verdict at all.
        Assert.Contains("SURVIVED", script, StringComparison.Ordinal);
        Assert.Contains("\"$survived\" -ne 0", script, StringComparison.Ordinal);

        // The evaluator is restored after every mutant and by an EXIT trap: a trial that leaves the
        // file mutated is worse than no trial, because the next build compiles it.
        Assert.Contains("cp \"$PRISTINE\" \"$FILE\"", script, StringComparison.Ordinal);
        // The exit path still puts the file back, whatever runs before it.
        Assert.Contains("restore; rm -f \"$PRISTINE\"' EXIT", script, StringComparison.Ordinal);

        // The unmutated file has to pass the same test class, or the pass measured a broken tree.
        Assert.Contains("the unmutated $FILE does not pass $CONTROL", script, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Output, string Error) Bash(params string[] arguments)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("bash could not be started.");

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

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
