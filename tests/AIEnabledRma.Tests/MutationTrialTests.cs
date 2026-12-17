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

        // 28 and 16 are the policy numbers the journal claims were killed red first; a list that
        // quietly lost a row would still pass every check below, because it would agree with itself.
        // The boundary list is 16: the 20 distinct mutants the 22-row pass ran (239 and 240 were
        // listed three times each), less the five that lived in `RmaPolicyEvaluator.IsInWarranty`
        // when that helper was deleted on 2026-12-03, plus the return-window boundary the separate
        // hand trial found on line 115.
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
    /// The EXIT trap is the last chance to put the tree back, and a trap that prints FAIL does not by
    /// itself change the status the run ends with. A list whose rows all passed could then report green
    /// over a mutated assembly, with the sentence beside it the only sign.
    /// </summary>
    [Fact]
    public void A_cleanup_that_cannot_put_the_tree_back_fails_the_run()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // The status that triggered the exit is kept, turned into 1 when the settle fails, and used as
        // the run's own status instead of leaving the caller's last command to say the run passed.
        Assert.Contains("local status=$?", script, StringComparison.Ordinal);
        Assert.Contains(
            "may still hold a mutant\\n' \"$FILE\" >&2\n            status=1",
            script,
            StringComparison.Ordinal);

        var failure = script.IndexOf("may still hold a mutant", StringComparison.Ordinal);
        var exit = script.IndexOf("exit \"$status\"", StringComparison.Ordinal);
        Assert.True(failure > 0, "the cleanup no longer says the tree may still hold a mutant");
        Assert.True(
            exit > failure,
            "the cleanup's failure has to be the status the run exits with, after the message and the temporary files");
    }

    /// <summary>
    /// A row whose mutant hangs its test host has to fail that row in bounded time. Unbounded, one
    /// hanging row holds the job until the 300-minute ceiling and every list after it never runs - the
    /// loss the driver's "keep going" exists to prevent, arriving through the row instead of the list.
    /// </summary>
    /// <remarks>
    /// Both runs are bounded, the mutated class and the unmutated control: a test host that never answers
    /// is a fault of that host, not of how long the rest of the list takes. Ten minutes is ten times the
    /// slowest row measured here - 60 s, the first row of a list, against 23-26 s for the rows after it - so
    /// the bound only fires on a hang. The row's bound is the smaller of that and what is left of the stall
    /// interval, which is the guard the test below pins.
    /// </remarks>
    [Fact]
    public void A_row_that_hangs_fails_in_bounded_time_instead_of_taking_the_job()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // The budget, and it can be overridden - which is how the bound itself is proved with a
        // second rather than ten minutes.
        Assert.Contains("TRIAL_TIMEOUT=${TRIAL_TIMEOUT:-600}", script, StringComparison.Ordinal);

        // The one-time build before the first row and the control class at the end keep the full bound;
        // the row is wrapped by its own, which is the smaller of this and the stall interval. Bounding the
        // rows alone left the step in front of them unbounded, so a restore or a compiler that never
        // answered was still the whole job.
        Assert.Equal(2, Regex.Matches(script, "timeout \"\\$TRIAL_TIMEOUT\" docker run").Count);
        Assert.Contains("timeout \"$row_budget\" docker run", script, StringComparison.Ordinal);

        // The build is a container like a row's, and a killed client leaves it building into the tree:
        // it is named so it can be stopped, and removed on the way out.
        Assert.Contains("--name \"$BUILD_CONTAINER\"", script, StringComparison.Ordinal);
        Assert.Contains("docker rm -f \"$BUILD_CONTAINER\"", script, StringComparison.Ordinal);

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

    /// <summary>
    /// A row writes build output as well as the source, and a row killed mid-build can leave either file
    /// half-written. Only the source was put back, so the next row's `--no-build` test host could load a
    /// truncated copy of the assembly and report a verdict about bytes no test ever built.
    /// </summary>
    /// <remarks>
    /// Two files, because two is the footprint a verdict passes through: the mutated project's own
    /// assembly, and the copy the row puts in the test host's bin before it runs the filtered test. What
    /// the build writes besides them is regenerated by the next row's build, and a half-written
    /// intermediate there shows up as a failed build - visible - rather than as a green test that ran
    /// against the wrong assembly.
    /// </remarks>
    [Fact]
    public void A_timed_out_row_puts_back_the_build_output_it_may_have_half_written()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // Kept beside the source file, from the one build the run starts with.
        Assert.Contains("cp \"$PROJECT_ASSEMBLY\" \"$BUILD_PRISTINE/project.dll\"", script, StringComparison.Ordinal);
        Assert.Contains("cp \"$TESTS_BIN/$ASSEMBLY\" \"$BUILD_PRISTINE/tests.dll\"", script, StringComparison.Ordinal);

        // Put back with the source, by the same function the trap calls.
        Assert.Contains("cp \"$BUILD_PRISTINE/project.dll\" \"$PROJECT_ASSEMBLY\"", script, StringComparison.Ordinal);
        Assert.Contains("cp \"$BUILD_PRISTINE/tests.dll\" \"$TESTS_BIN/$ASSEMBLY\"", script, StringComparison.Ordinal);

        // And checked, not assumed: the container can keep writing after `timeout` kills the client, so
        // settling means all three files match the bytes the run started with, not that a copy ran.
        Assert.Contains("cmp -s \"$BUILD_PRISTINE/project.dll\" \"$PROJECT_ASSEMBLY\"", script, StringComparison.Ordinal);
        Assert.Contains("cmp -s \"$BUILD_PRISTINE/tests.dll\" \"$TESTS_BIN/$ASSEMBLY\"", script, StringComparison.Ordinal);

        // A build that times out has no pristine assembly to restore, and a truncated one would read as
        // up to date to the next incremental build, so its output is removed instead - for every project
        // it wrote, not only the test project. The mutated project is in that closure, and its assembly is
        // the one the row copies into the test host: cleaning the test project alone would leave the
        // truncated file the next build trusts and copies, which is the same poisoned tree the row restore
        // exists to prevent, one level up.
        Assert.Contains("for project in src/*/*.csproj tests/*/*.csproj; do", script, StringComparison.Ordinal);
        Assert.Contains(
            "rm -rf \"$(dirname \"$project\")/bin/Debug\" \"$(dirname \"$project\")/obj/Debug\"",
            script,
            StringComparison.Ordinal);
        Assert.Contains("the test project did not build within", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A trial killed from outside - a cancelled job, an operator's Ctrl-C, or a `timeout` around the
    /// script - has to leave the tree the way it found it, the way its own help says it does.
    /// </summary>
    /// <remarks>
    /// Bash runs an EXIT trap on a signal only when it has a handler for that signal. Measured
    /// 2026-12-07, before this: `timeout 90` over a row that hangs left the mutation in
    /// `ScopeGuardVocabulary.cs`, both assemblies built from it (`1130328970` against the pristine
    /// `2835658288`) and the row's container still running (`rma-trial-19785`, up 59 s). The signals are
    /// trapped into an exit so that kill reaches the same cleanup a normal exit does.
    /// </remarks>
    [Fact]
    public void A_trial_stopped_from_outside_puts_the_tree_back_and_stops_its_containers()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // The three ways it is stopped: Ctrl-C, a cancellation, a hangup. Each exits rather than letting
        // the signal kill the shell, which is what makes the EXIT trap run at all, and each says so, because
        // a run stopped before its build finished leaves something different from a run stopped mid-row.
        Assert.Contains("trap 'STOPPED=1; exit 130' INT", script, StringComparison.Ordinal);
        Assert.Contains("trap 'STOPPED=1; exit 143' TERM HUP", script, StringComparison.Ordinal);

        // One cleanup, installed before the first container is started, so a kill during the build is
        // covered as well as one during a row.
        Assert.Contains("trap cleanup EXIT", script, StringComparison.Ordinal);
        Assert.Contains("docker rm -f \"$CONTAINER\" \"$BUILD_CONTAINER\"", script, StringComparison.Ordinal);

        // Put back the verified way, not with one `cp`: the container can still be writing when the
        // signal arrives, so the exit path settles the source file and both assemblies to the bytes the
        // run started with, exactly as the row timeout does.
        Assert.Contains("if [ -n \"$SNAPSHOTS\" ]; then", script, StringComparison.Ordinal);
        Assert.Contains("if ! settle; then", script, StringComparison.Ordinal);
        Assert.Contains(
            "killed before the tree could be put back",
            script,
            StringComparison.Ordinal);

        // Stopped before the build produced anything to snapshot, there is no pristine output to restore
        // to - and a half-built assembly is what an incremental build would trust - so the same sweep the
        // timed-out build runs removes it.
        Assert.Contains("elif [ -n \"$STOPPED\" ]; then", script, StringComparison.Ordinal);
        Assert.Contains("drop_debug_output", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A bound on a row is not a bound on the list: 159 rows at the ten minutes a hanging row may take is
    /// more than a day, and the job would be killed with the lists after the bad one never run at all.
    /// </summary>
    /// <remarks>
    /// The ceiling is three times what the list cost in the log committed beside it, plus ten minutes: a
    /// slower runner stretches each list's own history with it instead of tripping a hand-set seconds-per-row
    /// the earlier shapes used. A list that has never run falls back to 240 seconds a row plus five minutes,
    /// about twice the slowest row measured here (224 s, 2026-12-07). It is an allowance rather than a share
    /// of the job: the driver caps it by what the night has left after the later lists are reserved. A stopped
    /// list fails like a survivor does, and the driver goes on to the lists after it;
    /// `The_list_ceiling_leaves_the_later_lists_the_time_their_own_logs_measured` holds the job-wide cap that
    /// keeps one list from spending the night.
    /// </remarks>
    [Fact]
    public void A_list_that_hangs_is_stopped_so_the_lists_after_it_still_run()
    {
        var driver = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trials.sh"));

        // Per list: three times its committed log's total plus ten minutes, or the row-count default for a
        // list that has never run, with the same override a probe needs. It is then capped by what the job
        // has left once the lists after it are reserved theirs.
        Assert.Contains("allowance=$((measured * 3 + 600))", driver, StringComparison.Ordinal);
        Assert.Contains("allowance=$((count * 240 + 300))", driver, StringComparison.Ordinal);
        Assert.Contains("budget=${MUTATION_TRIALS_LIST_TIMEOUT:-$allowance}", driver, StringComparison.Ordinal);
        Assert.Contains("timeout \"$budget\" bash ./scripts/mutation-trial.sh", driver, StringComparison.Ordinal);

        // A stopped list is its own sentence in the report: "a survivor" and "never finished" are
        // different failures to chase, and only one of them has a row to look at.
        Assert.Contains("did not finish within %ss and was stopped", driver, StringComparison.Ordinal);

        // The number, not a literal placeholder: the first draft had the sentence in single quotes and the
        // report read "did not finish within ${budget}s", which no reader can act on.
        Assert.Contains("\"$list\" \"$budget\" >&2", driver, StringComparison.Ordinal);

        // And a machine without `timeout` refuses the run instead of quietly going unbounded.
        Assert.Contains("timeout is required to stop a list", driver, StringComparison.Ordinal);
    }

    /// <summary>
    /// A list's ceiling bounds its total; a hang that produces no verdict is not a row's ten-minute TIMEOUT.
    /// The list is stopped after `STALL_TIMEOUT` without a row verdict, and a row started near the end of
    /// the interval gets the smaller bound, so the wait is the interval rather than the row's bound or the
    /// list's ceiling.
    /// </summary>
    [Fact]
    public void A_list_that_stops_producing_verdicts_is_stopped_by_the_stall_guard()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        Assert.Contains("STALL_TIMEOUT=${MUTATION_TRIALS_STALL_TIMEOUT:-900}", script, StringComparison.Ordinal);
        Assert.Contains("last_verdict=$SECONDS", script, StringComparison.Ordinal);
        Assert.Contains(
            "stall_left=$((STALL_TIMEOUT - (SECONDS - last_verdict)))",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "[ \"$stall_left\" -lt \"$row_budget\" ] && row_budget=$stall_left",
            script,
            StringComparison.Ordinal);
        Assert.Contains("run_mutant \"$row_budget\"", script, StringComparison.Ordinal);
        Assert.Contains("timeout \"$row_budget\" docker run", script, StringComparison.Ordinal);
        Assert.Contains("no row verdict in ${STALL_TIMEOUT}s", script, StringComparison.Ordinal);

        // The cleanup is the other place a hang produces no verdict: a wedged docker remove is bounded too.
        Assert.Contains("timeout 30 docker rm -f", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The allowance bounds one list; the job's clock bounds the night. Before a list gets its allowance,
    /// every later list's measured time, a build-and-control margin and a deferral are held back, so a list
    /// whose rows each hang cannot spend the time the later ones need, and a stop that overruns by the row
    /// still in flight does not eat it either.
    /// </summary>
    [Fact]
    public void The_list_ceiling_leaves_the_later_lists_the_time_their_own_logs_measured()
    {
        var driver = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trials.sh"));
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "mutation-trials-scheduled.yml"));

        // The driver's own clock is the workflow's job less ten minutes for checkout and the upload.
        var jobMinutes = Regex.Match(driver, @"MUTATION_TRIALS_JOB_TIMEOUT:-\$\(\((\d+) \* 60\)\)");
        Assert.True(jobMinutes.Success, "mutation-trials.sh no longer states a job allowance in minutes");

        var workflowMinutes = Regex.Match(workflow, @"timeout-minutes: (\d+)");
        Assert.True(workflowMinutes.Success, "the trials workflow no longer states its timeout");
        Assert.True(
            int.Parse(workflowMinutes.Groups[1].Value) - int.Parse(jobMinutes.Groups[1].Value) >= 10,
            "the driver's job allowance has to leave the workflow time for checkout and the upload");

        // Measured from each later list's committed log; a list with none is reserved its five minutes,
        // and a list with no time left is not started at all.
        Assert.Contains("measured_seconds()", driver, StringComparison.Ordinal);
        Assert.Contains("without a verdict in", driver, StringComparison.Ordinal);
        Assert.Contains(
            "reserve=$((reserve + $(measured_seconds \"${LISTS[$j]}\") + 300 + DEFERRAL))",
            driver,
            StringComparison.Ordinal);
        Assert.Contains(
            "remaining=$((JOB_TIMEOUT - (SECONDS - RUN_START) - DEFERRAL - reserve))",
            driver,
            StringComparison.Ordinal);
        Assert.Contains("DEFERRAL=${MUTATION_TRIALS_DEFERRAL:-660}", driver, StringComparison.Ordinal);
        Assert.Contains("budget=$remaining", driver, StringComparison.Ordinal);
        Assert.Contains("has no time left in the job and was not started", driver, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every run says what its build and its rows cost. The bounds here and in the driver are multiples of a
    /// row measured by hand once - about 29 s, on one machine, on 2026-12-07 - and a multiple of a hand
    /// measurement cannot be re-read when the machine, the project or the tests change.
    /// </summary>
    /// <remarks>
    /// The numbers go where the evidence already goes: each row's seconds beside its verdict on the console
    /// and in the log, the build's seconds after it, and the slowest row in the summary. So the nightly log
    /// carries the figure the next reading of the bounds needs, instead of the figure the day they were set.
    /// </remarks>
    [Fact]
    public void Every_run_reports_what_its_build_and_its_rows_cost()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        Assert.Contains("RUN_START=$SECONDS", script, StringComparison.Ordinal);
        Assert.Contains("BUILD_SECONDS=$((SECONDS - RUN_START))", script, StringComparison.Ordinal);
        Assert.Contains("row_seconds=$((SECONDS - row_start))", script, StringComparison.Ordinal);

        // Beside the verdict, where a reader of the log already is, and in the row's own line.
        Assert.Contains("| %s | %ss", script, StringComparison.Ordinal);

        // And in the summary, where the whole list's cost is decided: the total, the build, the slowest row.
        Assert.Contains("in %ss", script, StringComparison.Ordinal);
        Assert.Contains("build %ss, slowest row %ss: %s", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A verdict says a test ran against the mutant, which is only true if the build actually recompiled
    /// the mutated source. A build whose up-to-date check skips it leaves the pristine assembly in the
    /// test host, and the passing test then reads as an unpinned mutant - a survivor about bytes no
    /// compiler wrote. The row compares the assembly it built with the one the run started from and
    /// reports UNCHANGED instead, which fails the list like a survivor does.
    /// </summary>
    [Fact]
    public void A_build_that_does_not_recompile_the_mutant_is_not_a_verdict_about_it()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        // What the test host loaded, against the copy the run started from: the row's own build output
        // is the file it copied there, and an identical one is a build that skipped the mutation.
        Assert.Contains(
            "cmp -s \"$TESTS_BIN/$ASSEMBLY\" \"$BUILD_PRISTINE/tests.dll\"",
            script,
            StringComparison.Ordinal);
        Assert.Contains("verdict=UNCHANGED", script, StringComparison.Ordinal);
        Assert.Contains("did not recompile the mutated source", script, StringComparison.Ordinal);

        // Its own count, so the summary does not call a row with a verdict one without, and the list
        // still fails.
        Assert.Contains("UNCHANGED) unchanged=$((unchanged + 1))", script, StringComparison.Ordinal);
        Assert.Contains("\"$unchanged\" -ne 0", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The trials failed on 2026-12-13, 2026-12-14 and 2026-12-15 before a mutant ran: the containers
    /// ran as root, so the host-side restore could not overwrite the root-owned build output. On Linux
    /// the containers now run as the checkout's user and the NuGet cache is mounted where that user
    /// can write it.
    /// </summary>
    [Fact]
    public void The_containers_write_build_output_as_the_checkout_user_on_linux()
    {
        var script = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "scripts", "mutation-trial.sh"));

        Assert.Contains("HOST_UID=$(id -u)", script, StringComparison.Ordinal);
        Assert.Contains("RUN_AS=(--user \"$HOST_UID:$HOST_GID\")", script, StringComparison.Ordinal);
        Assert.Contains("NUGET_MOUNT=(-v \"$NUGET_VOLUME:/nuget\" -e NUGET_PACKAGES=/nuget -e HOME=/tmp)", script, StringComparison.Ordinal);
        Assert.Contains("chown -R $HOST_UID:$HOST_GID /nuget", script, StringComparison.Ordinal);
        Assert.Contains("${RUN_AS[@]+\"${RUN_AS[@]}\"}", script, StringComparison.Ordinal);

        // All three container starts (the one-time build, a mutant, the control) carry the user.
        Assert.Equal(3, Regex.Matches(script, "\\$\\{RUN_AS\\[@\\]\\+\"\\$\\{RUN_AS\\[@\\]\\}\"\\}").Count);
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
        Assert.Contains("trap cleanup EXIT", script, StringComparison.Ordinal);
        Assert.Contains("rm -rf \"$PRISTINE\" \"$BUILD_PRISTINE\"", script, StringComparison.Ordinal);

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
