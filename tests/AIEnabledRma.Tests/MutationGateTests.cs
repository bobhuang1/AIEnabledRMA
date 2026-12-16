using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The nightly mutation gate. Its properties are files and shell text, and each assertion here is a
/// decision that would otherwise live only in a comment: which types are mutated, that the run is
/// scheduled rather than remembered, and that the number it produces has a budget it cannot exceed.
/// </summary>
/// <remarks>
/// The reason this exists at all: mutation checking was a hand step, and a hand step is what gets
/// skipped when a change is rushed. A gate that silently stopped running — a removed schedule, a
/// config pointing at files that no longer exist — would leave that regression invisible, which is
/// worse than never having had it.
/// </remarks>
public sealed class MutationGateTests
{
    [Fact]
    public void The_gate_runs_nightly_and_runs_the_script()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
        Assert.Contains("cron:", workflow, StringComparison.Ordinal);
        // Through bash, deliberately: the committed file mode is not something a checkout
        // guarantees, and the 2026-12-03 dispatch failed with exit 126 before any mutant ran.
        Assert.Contains("run: bash ./scripts/mutation.sh", workflow, StringComparison.Ordinal);

        // A nightly job that nobody can also start by hand is a job whose first failure is met at
        // three in the morning, a day later.
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);

        var runbook = RepositoryText(".github", "workflows", "ci.yml");

        // Per-push CI stays what it is: mutation testing is thousands of mutants, and putting it on
        // every push would trade the suite's minutes for a number nobody reads daily.
        Assert.DoesNotContain("./scripts/mutation.sh", runbook, StringComparison.Ordinal);
    }

    // The globs are prefixed with **/ because Stryker resolves them from the test project it is run
    // in, not from the project under test: a bare "Rules/RmaPolicyEvaluator.cs" matched nothing and
    // silently mutated the whole Domain project instead, which is a nightly run of hours rather than
    // minutes and a budget nobody can attribute to a file.
    [Theory]
    [InlineData("mutation/stryker-domain-policy.json", "AIEnabledRma.Domain.csproj", "**/Rules/RmaPolicyEvaluator.cs")]
    [InlineData("mutation/stryker-domain-policy.json", "AIEnabledRma.Domain.csproj", "**/Rules/RmaDecisionReason.cs")]
    [InlineData("mutation/stryker-domain-operations.json", "AIEnabledRma.Domain.csproj", "**/Operations/Operations.cs")]
    [InlineData("mutation/stryker-domain-payment.json", "AIEnabledRma.Domain.csproj", "**/Operations/PaymentReconciler.cs")]
    [InlineData("mutation/stryker-domain-retention.json", "AIEnabledRma.Domain.csproj", "**/Operations/Retention.cs")]
    [InlineData("mutation/stryker-domain-webhooks.json", "AIEnabledRma.Data.csproj", "**/EfWebhookEventLedger.cs")]
    [InlineData("mutation/stryker-privacy.json", "AIEnabledRma.Privacy.csproj", "**/PiiRedactor.cs")]
    [InlineData("mutation/stryker-namepass.json", "AIEnabledRma.Ai.csproj", "**/ModelNameRecognizer.cs")]
    [InlineData("mutation/stryker-domain-scope.json", "AIEnabledRma.Domain.csproj", "**/Triage/ScopeGuard.cs")]
    [InlineData("mutation/stryker-rag-retrieval.json", "AIEnabledRma.Rag.csproj", "**/KnowledgeIndex.cs")]
    public void The_configs_mutate_the_types_the_gate_promises(string config, string project, string file)
    {
        var root = JsonDocument.Parse(RepositoryText(config)).RootElement.GetProperty("stryker-config");

        Assert.Equal(project, root.GetProperty("project").GetString());

        var mutated = root.GetProperty("mutate").EnumerateArray()
            .Select(entry => entry.GetString())
            .ToList();

        Assert.Contains(file, mutated);

        // A report is what the budget is counted from.
        Assert.Contains("json", root.GetProperty("reporters").EnumerateArray().Select(r => r.GetString()));

        // Coverage-based test selection is off, and a test filter does that job instead: an xUnit v3
        // session runs in its own process, so Stryker's coverage capture cannot see it (the runner
        // fact below says what does work), and the filter is what keeps a nightly run to minutes. A
        // filter that stops matching a renamed test class is a survivor count that rises, which the
        // budget catches.
        //
        // Measured again on 2026-12-03 under the VSTest runner, which does find and run the filtered
        // tests: with `coverage-analysis: perTest` Stryker captured nothing, logged "It looks like
        // the test coverage capture failed. Disable coverage based optimisation", fell back to
        // running every test, and tested its mutants that way. So `off` is measured rather than
        // assumed, and nothing available here runs only the tests that cover a mutant.
        Assert.Equal("off", root.GetProperty("coverage-analysis").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("test-case-filter").GetString()));

        // Stryker's own threshold must not fail the run before the budget is compared: the budget is
        // the number in the repository, and two thresholds disagreeing is how a gate reports two
        // different answers for one run.
        Assert.Equal(0, root.GetProperty("thresholds").GetProperty("break").GetInt32());
    }

    /// <summary>
    /// The mutation runner has to be MTP. With the default VsTest runner every mutant survives this
    /// project: xUnit v3 runs each test session in its own process, so the in-proc collector that
    /// carries the active mutant never correlates a test case, the run is told no test covers the
    /// mutant, and the tests execute the pristine code — 158 of 158 survived on 2026-12-01, and a
    /// hand-applied `"EMAIL"` edit failed five tests, so the suite could kill them and the harness
    /// could not. The same mutation of the same file through the MTP runner killed 33 of 56 mutants.
    /// </summary>
    /// <remarks>
    /// Concurrency stays at one: Stryker 5.x misattributes kills when several MTP sessions run at
    /// once, turning killed mutants into survivors on unchanged code, and a budget counted from that
    /// is a number that moves without a change.
    /// </remarks>
    [Theory]
    [InlineData("mutation/stryker-domain-policy.json")]
    [InlineData("mutation/stryker-domain-operations.json")]
    [InlineData("mutation/stryker-domain-payment.json")]
    [InlineData("mutation/stryker-domain-retention.json")]
    [InlineData("mutation/stryker-domain-webhooks.json")]
    [InlineData("mutation/stryker-privacy.json")]
    [InlineData("mutation/stryker-namepass.json")]
    [InlineData("mutation/stryker-domain-scope.json")]
    [InlineData("mutation/stryker-rag-retrieval.json")]
    public void The_runner_that_can_activate_a_mutant_is_the_one_configured(string config)
    {
        var root = JsonDocument.Parse(RepositoryText(config)).RootElement.GetProperty("stryker-config");

        Assert.Equal("mtp", root.GetProperty("test-runner").GetString());
        Assert.Equal(1, root.GetProperty("concurrency").GetInt32());
    }

    /// <summary>
    /// A budget measures a configuration, so the configuration has to be the one the script runs. The
    /// privacy numbers were taken at concurrency 1, where every kill is attributed to the mutant that
    /// was activated. The committed config carries 2, where Stryker 5.x misattributes kills
    /// (stryker-net #3832) and the failing run here was 79 killed and 67 surviving against 158 killed
    /// at 1. A budget compared against a run at 2 would fail when the harness changed, not the code.
    /// </summary>
    [Fact]
    public void A_measured_project_runs_with_the_configuration_its_budget_was_taken_from()
    {
        var baseline = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement;

        foreach (var project in baseline.GetProperty("projects").EnumerateObject())
        {
            var config = JsonDocument.Parse(RepositoryText("mutation", $"stryker-{project.Name}.json"))
                .RootElement.GetProperty("stryker-config");

            Assert.Equal("mtp", config.GetProperty("test-runner").GetString());
            Assert.Equal(1, config.GetProperty("concurrency").GetInt32());
        }
    }

    [Fact]
    public void The_budget_is_a_number_the_script_compares_against()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        Assert.Contains("mutation/baseline.json", script, StringComparison.Ordinal);
        Assert.Contains("if [ \"$survived\" -gt \"$budget_survived\" ]", script, StringComparison.Ordinal);
        Assert.Contains("if [ \"$no_coverage\" -gt \"$budget_uncovored\" ]", script, StringComparison.Ordinal);

        // The count comes from the report, not from a summary line: a log is one formatting change
        // away from reporting a number nobody verified. The reading is a committed file rather than a
        // heredoc, so the rules it applies can be run against a report instead of read.
        var reporter = RepositoryText("scripts", "mutation-report.pl");

        Assert.Contains("'Survived'", reporter, StringComparison.Ordinal);
        Assert.Contains("'NoCoverage'", reporter, StringComparison.Ordinal);
        Assert.Contains("mutation-report.pl count \"$TREE\" $GATED", script, StringComparison.Ordinal);

        // No report means the run proved nothing, and a gate that treats a missing report as zero
        // survivors is the exact failure this file exists to prevent.
        Assert.Contains("no JSON report for", reporter, StringComparison.Ordinal);
        Assert.Contains("covered no files, so nothing was mutated", reporter, StringComparison.Ordinal);

        var baseline = JsonDocument.Parse(RepositoryText("mutation/baseline.json")).RootElement;
        var projects = baseline.GetProperty("projects");

        // Per project, because one pair of numbers could not say which project produced it. An entry
        // that exists has to carry a total and two whole-number budgets; no entry means no measurement,
        // and the date is empty with it, because a date beside an empty table is a date nobody can check.
        Assert.Equal(JsonValueKind.Object, projects.ValueKind);

        foreach (var project in projects.EnumerateObject())
        {
            Assert.True(project.Value.GetProperty("mutants").GetInt32() > 0);
            Assert.True(project.Value.GetProperty("survivors").GetInt32() >= 0);
            Assert.True(project.Value.GetProperty("noCoverage").GetInt32() >= 0);
        }

        var measured = baseline.GetProperty("measured").GetString();

        Assert.Equal(projects.EnumerateObject().Any(), !string.IsNullOrWhiteSpace(measured));

        // Budgets arrive one shard at a time, so a single date for the whole file would claim a
        // measurement of every entry on the day the newest one was taken. Each entry carries the day
        // its own numbers came from, in the same format, and none of them can be later than the file.
        var newest = DateOnly.ParseExact(measured!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        foreach (var project in projects.EnumerateObject())
        {
            var own = project.Value.GetProperty("measured").GetString();

            Assert.False(
                string.IsNullOrWhiteSpace(own),
                $"baseline.json has no measurement date for '{project.Name}': a budget nobody dated is nobody's measurement");

            var ownDate = DateOnly.ParseExact(own!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

            Assert.True(
                ownDate <= newest,
                $"'{project.Name}' is dated after the file's newest measurement, so one of the two dates is wrong");
        }
    }

    /// <summary>
    /// A budget may allow a survivor; what it must not do is allow one quietly. Each entry under
    /// `reasons` is the argument for exactly one key in `survivingMutants`, and the two are the same
    /// set — so an allowance cannot be written without the sentence that justifies it, and a reason
    /// cannot outlive the mutant it describes.
    /// </summary>
    /// <remarks>
    /// The reason is where the argument can be disagreed with: "equivalent" on its own is a claim
    /// about every possible test, and the three shards that carried one until 2026-12-07 said nothing
    /// about why — `end &lt; start` against `end &lt;= start`, an explicit rollback under `await using`, and
    /// an `out` parameter whose value the false path discards. Each of those is now a sentence beside
    /// the key, and the budget's own count is held to the list as well, so a survivor added to one and
    /// not the other fails here rather than in a review nobody reads.
    /// </remarks>
    [Fact]
    public void Every_allowed_survivor_carries_the_reason_it_is_allowed()
    {
        var projects = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement
            .GetProperty("projects");

        foreach (var project in projects.EnumerateObject())
        {
            var allowed = project.Value.GetProperty("survivingMutants").EnumerateArray()
                .Select(key => key.GetString()!)
                .Order(StringComparer.Ordinal)
                .ToList();

            var reasons = project.Value.GetProperty("reasons").EnumerateObject()
                .ToDictionary(reason => reason.Name, reason => reason.Value.GetString()!);

            Assert.Equal(project.Value.GetProperty("survivors").GetInt32(), allowed.Count);

            Assert.Equal(allowed, reasons.Keys.Order(StringComparer.Ordinal).ToList());

            foreach (var reason in reasons)
            {
                // Long enough to be an argument with a subject and a consequence, not the word
                // "equivalent" and not a restatement of the mutator's name.
                Assert.True(
                    reason.Value.Length >= 80,
                    $"{project.Name} allows '{reason.Key}' on {reason.Value.Length} characters of reason, which is a label rather than an argument");
            }
        }
    }

    /// <summary>
    /// The budget is a gate only if it can fail. This file used to hold 9999 for both numbers — larger
    /// than every mutant either project can produce — so the script compared a real count against a
    /// value nothing could exceed and the nightly job reported a pass with no measurement behind it.
    /// </summary>
    /// <remarks>
    /// The rule is "no budget larger than the mutant total the file records", not "not 9999": the
    /// sentinel was the symptom, and any constant above the run would fail the same way. The committed
    /// numbers are checked by the script at run time rather than here — a suite fact on the file would
    /// turn every change red until a run of hours completes, which is how the sentinel got there. What
    /// this pins is that the refusals exist and, more importantly, that they come before the comparison
    /// they are meant to guard: a check after it cannot stop a pass.
    /// </remarks>
    [Fact]
    public void A_budget_that_was_never_measured_is_refused_before_it_is_compared()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        var refusesDate = script.IndexOf("records no measurement date", StringComparison.Ordinal);
        var refusesTotal = script.IndexOf("has no measured mutant total", StringComparison.Ordinal);
        var refusesTooLarge = script.IndexOf("is larger than the", StringComparison.Ordinal);
        var comparesSurvivors = script.IndexOf("if [ \"$survived\" -gt \"$budget_survived\" ]", StringComparison.Ordinal);
        var comparesUncovered = script.IndexOf("if [ \"$no_coverage\" -gt \"$budget_uncovored\" ]", StringComparison.Ordinal);

        Assert.True(refusesDate > 0, "the script does not refuse a file with no measurement date");
        Assert.True(refusesTotal > 0, "the script does not refuse a file with no mutant total");
        Assert.True(refusesTooLarge > 0, "the script does not refuse a budget larger than the run");
        Assert.True(comparesSurvivors > 0 && comparesUncovered > 0);

        Assert.True(
            refusesDate < comparesSurvivors && refusesTotal < comparesSurvivors && refusesTooLarge < comparesSurvivors,
            "the budget refusals have to run before the comparison they guard, or a sentinel still passes");

        // The total comes from the report's own mutant entries, not from a constant in the file, and
        // each project is counted separately so it can be compared with its own budget.
        var reporter = RepositoryText("scripts", "mutation-report.pl");

        Assert.Contains("$mutants = $count{detected} + $count{survived} + $count{never}", reporter, StringComparison.Ordinal);
        Assert.Contains("\"%s|%d|%d|%d|%d|%d|%d\\n\"", reporter, StringComparison.Ordinal);
        Assert.Contains("budget_for", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// Only the mutants a run put through the tests are mutants. A report holds a row for every mutant
    /// Stryker created, and the ones outside the mutate filter or that did not compile are rows about
    /// the build, not about the code: the webhooks shard's first report held 1066 rows for the 18
    /// mutants it tested, so counting rows priced a shard at 59 times its size and made every survivor
    /// look like a fraction of it.
    /// </summary>
    /// <remarks>
    /// A timeout is detected. The run was killed because the mutant changed what the code does, which
    /// is the evidence a failing assertion is, and it used to be counted as neither a kill nor a
    /// survivor: a shard whose mutants hang reported no mutants and no holes at all.
    /// </remarks>
    [Fact]
    public void Only_the_mutants_the_run_tested_are_counted_and_a_timeout_is_detected()
    {
        var tree = ReportTree(
            "webhooks",
            Enumerable.Repeat("Killed", 16)
                .Concat(Enumerable.Repeat("Timeout", 2))
                .Concat(new[] { "Survived", "NoCoverage" })
                .Concat(Enumerable.Repeat("Ignored", 1030))
                .Concat(Enumerable.Repeat("CompileError", 6)));

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "count", tree, "webhooks");

            Assert.True(exit == 0, $"the reader refused a report it has a rule for: {error}");

            // project|survived|detected|timedout|never|mutants|excluded. The old counting printed
            // 1056 mutants and 16 detected for this report, with the two timeouts in neither figure.
            Assert.Equal(
                "webhooks|1|18|2|1|20|1036",
                output.Split('\n')
                    .Select(line => line.Trim())
                    .First(line => line.StartsWith("webhooks|", StringComparison.Ordinal)));

            Assert.Contains("TOTAL|0|0|0|0|20|0", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    /// <summary>
    /// A budget is written from two reports that agree, and what they have to agree on is what happened
    /// to each mutant, not how the harness found out. A mutant killed on one run and timed out on the
    /// next was detected both times: the difference is the time its test host was allowed, not the
    /// answer the code gave.
    /// </summary>
    /// <remarks>
    /// The privacy shard's own `Negate expression` on `PiiRedactor.cs:295` does exactly that, which is
    /// why a comparison of statuses could never be satisfied: two honest runs disagreed there, and a rule
    /// two runs cannot meet is a rule that gets waived rather than followed. So the comparison is by
    /// class - detected, surviving, never executed - and a timeout is a detection on both sides.
    /// </remarks>
    [Fact]
    public void Two_reports_agree_when_a_mutant_is_detected_in_both_even_if_one_run_timed_out()
    {
        var first = LineTree("first", "Killed", "Survived", "Timeout");
        var second = LineTree("second", "Timeout", "Survived", "Killed");

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "compare", first, second, "privacy");

            Assert.True(exit == 0, $"two reports that agree on every class were refused: {output}{error}");
            Assert.Contains("3 mutants", output, StringComparison.Ordinal);
            Assert.Contains("2 detected", output, StringComparison.Ordinal);
            Assert.Contains("agree:", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(first, recursive: true);
            Directory.Delete(second, recursive: true);
        }
    }

    [Fact]
    public void A_mutant_detected_on_one_run_and_surviving_on_the_next_is_not_an_agreement()
    {
        var first = LineTree("first", "Killed", "Survived");
        var second = LineTree("second", "Killed", "Killed");

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "compare", first, second, "privacy");

            Assert.True(exit != 0, "a survivor on one run and a kill on the next was accepted as a measurement");
            Assert.Contains("disagrees:", output, StringComparison.Ordinal);
            Assert.Contains("Survived", output, StringComparison.Ordinal);
            Assert.DoesNotContain("agree:", output, StringComparison.Ordinal);
            Assert.Equal(string.Empty, error);
        }
        finally
        {
            Directory.Delete(first, recursive: true);
            Directory.Delete(second, recursive: true);
        }
    }

    [Fact]
    public void A_mutant_one_report_holds_and_the_other_does_not_is_not_an_agreement()
    {
        var first = LineTree("first", "Killed", "Killed");
        var second = LineTree("second", "Killed");

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "compare", first, second, "privacy");

            Assert.True(exit != 0, "a mutant one run never created was accepted as a measurement");
            Assert.Contains("only in", output, StringComparison.Ordinal);
            Assert.Contains("1 difference", output, StringComparison.Ordinal);
            Assert.Equal(string.Empty, error);
        }
        finally
        {
            Directory.Delete(first, recursive: true);
            Directory.Delete(second, recursive: true);
        }
    }

    /// <summary>
    /// A status nobody has decided about stops the run. The alternative is a mutant counted by
    /// whichever branch a reader happened to write, which is how a timeout came to be neither a kill
    /// nor a survivor and how 1056 rows came to be "the mutants in the webhooks shard".
    /// </summary>
    [Fact]
    public void A_status_the_counting_has_not_classified_stops_the_run()
    {
        var tree = ReportTree("webhooks", new[] { "Killed", "Exploded" });

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "count", tree, "webhooks");

            Assert.NotEqual(0, exit);
            Assert.Contains("status 'Exploded'", error, StringComparison.Ordinal);

            // No row at all: a count printed before the refusal is a number a caller could compare
            // with a budget, and it would be missing a mutant.
            Assert.DoesNotContain("webhooks|", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    /// <summary>
    /// A budget names the tool version its numbers came from, so a tool bump cannot silently change
    /// the number a gate compares.
    /// </summary>
    /// <remarks>
    /// The manifest pin is what a run uses; the budget is what the last run measured. They are two
    /// facts, and the version belongs to the shard rather than to the file: all eight older shards were
    /// measured under 5.1.0, and the retrieval shard under 5.2.0, because the pin moved between their
    /// runs through Dependabot. A file-level version would have had to claim one of the two for the
    /// other, which is the drift this field exists to prevent. The run prints the pin and the versions
    /// the budgets were taken with before it starts, and the commit that re-measures a shard moves its
    /// own `stryker` with its numbers.
    /// </remarks>
    [Fact]
    public void Every_budget_names_the_stryker_version_it_was_measured_with()
    {
        var baseline = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement;

        // No version at the top of the file: one value there cannot describe shards measured under
        // different tools, and the next shard to be re-measured would either be described wrongly or
        // force eight false edits.
        Assert.False(
            baseline.TryGetProperty("stryker", out _),
            "mutation/baseline.json names a version for the whole file; a version belongs to the shard that was measured");

        foreach (var project in baseline.GetProperty("projects").EnumerateObject())
        {
            var own = project.Value.GetProperty("stryker").GetString();

            Assert.Matches(@"^\d+\.\d+\.\d+$", own!);
        }

        // The pin and the recorded versions are printed in the run's own log rather than only in this
        // file's comments, so a harness change is visible before any mutant runs.
        var script = RepositoryText("scripts", "mutation.sh");

        Assert.Contains("budgets measured with", script, StringComparison.Ordinal);
        Assert.Contains("PINNED_STRYKER", script, StringComparison.Ordinal);
        Assert.Contains("BUDGET_STRYKER", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tool_version_is_pinned_where_every_other_tool_is()
    {
        var manifest = JsonDocument.Parse(RepositoryText(".config", "dotnet-tools.json")).RootElement;

        var stryker = manifest.GetProperty("tools").GetProperty("dotnet-stryker");

        // A floating mutation tool changes the number this gate compares, which would make a red
        // nightly indistinguishable from a tool upgrade.
        Assert.Matches(@"^\d+\.\d+\.\d+$", stryker.GetProperty("version").GetString()!);
        Assert.False(stryker.GetProperty("rollForward").GetBoolean());
    }

    /// <summary>
    /// The live operation suites have to run for their mutants to be killed; without a database the
    /// gate would count every operation mutation as a survivor and the budget would lose its meaning.
    /// </summary>
    [Fact]
    public void The_run_starts_the_database_its_live_suites_need()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        Assert.Contains("pgvector/pgvector:pg16", script, StringComparison.Ordinal);
        Assert.Contains("RMA_TEST_CONNECTION=", script, StringComparison.Ordinal);
        Assert.Contains("pg_isready", script, StringComparison.Ordinal);

        // And tidies up without letting that decide the result — the failure mode the restore drill
        // already met once, with a green run reported as red.
        Assert.Contains("trap cleanup EXIT", script, StringComparison.Ordinal);
        Assert.Contains("find /work -mindepth 1 -delete", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The job used to allow two hours, on the stated assumption that a longer run had hung. The
    /// 2026-12-02 measurement retired that assumption: the domain project put 301 mutants through the
    /// filtered suite, and a run of it is hours of work and not a stall. Two hours would have
    /// cancelled it part way through, and the report of every project that had run would have gone
    /// with the temporary directory the script deletes. What a mutant pays is its shard's filter -
    /// retention measured about 13 s each, the policy shard about 52 s each - not the 190.6 s rebuild
    /// this comment used to price in, which was a whole `--no-incremental` build of the test project
    /// (plan §9, corrected 2026-12-03).
    /// </summary>
    /// <remarks>
    /// 360 is the ceiling GitHub enforces on a hosted job, so a larger number here would describe a
    /// limit the runner does not have, and a smaller one turns a working run into a cancelled one.
    /// </remarks>
    [Fact]
    public void The_job_allows_a_run_of_hours_because_that_is_what_a_run_takes()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        Assert.Contains("timeout-minutes: 360", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("timeout-minutes: 120", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// One job per shard, because the ceiling belongs to a job and the six shards are the sum of
    /// their filters.
    /// </summary>
    /// <remarks>
    /// Costed from this runner's own measurement — 121.6 minutes for the policy shard's 139 mutants,
    /// which is 0.407 s of wall per filter-second — the five domain shards are about 312 minutes and
    /// the privacy shard roughly 156 more: about 7.8 hours in one job against the 360 minutes GitHub
    /// allows. A cancelled Stryker writes no JSON and the report lives in a tree the script deletes,
    /// so the upload would find nothing and the night would leave no report to compare. Split, the
    /// wall clock is the slowest shard instead of the total, and a shard that hangs costs its own
    /// report rather than the other five.
    /// </remarks>
    /// <remarks>
    /// The matrix is also the list of shards that are gated at all, so it is asserted to be exactly
    /// the set of configs in <c>mutation/</c>: a config no job runs is a budget nothing compares,
    /// which is the state this file exists to keep out of the tree.
    /// </remarks>
    [Fact]
    public void The_nightly_is_one_job_per_shard_so_a_cancelled_shard_costs_one_report()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        // The default would cancel every sibling the moment one shard goes red.
        Assert.Contains("fail-fast: false", workflow, StringComparison.Ordinal);

        var matrix = MatrixProjects(workflow);

        // Each job runs the shard it is named for, and says which one it is in its artifact name: two
        // shards uploading to one name would take each other's report.
        Assert.Contains("MUTATION_PROJECTS: ${{ matrix.project }}", workflow, StringComparison.Ordinal);
        Assert.Contains("name: mutation-reports-${{ matrix.project }}-", workflow, StringComparison.Ordinal);

        // And the nightly has to run them. The selection lives on the step, not on the job: GitHub
        // evaluates `jobs.<job_id>.if` before the matrix expands, so a job-level condition naming
        // `matrix` does not skip a shard, it makes the workflow invalid - "Unrecognized named-value:
        // 'matrix'" - and the gate stops running altogether.
        Assert.DoesNotMatch(
            new Regex(@"(?m)^    if:.*\bmatrix\b", RegexOptions.CultureInvariant),
            workflow);
                // The whole condition is asserted by A_job_is_named_after_its_shard..., which builds it from the
        // membership expression rather than restating it; the question here is only whether the pull
        // request's answer is part of the condition at all.
        Assert.Contains(
            "if: ${{ (github.event_name != 'pull_request' || steps.touched.outputs.run == '1')"
            + " && (!github.event.inputs.projects || contains(format(",
            workflow,
            StringComparison.Ordinal);

        // One source for the shard list: the matrix. A second copy - a fallback list in the condition,
        // a default in the dispatch input - is the copy somebody forgets, and the shard that is in
        // the matrix and not in the copy is skipped every night while reporting nothing, which reads
        // as a quiet night rather than a broken one. Comments may name shards; code may not.
        var code = string.Join(
            "\n",
            workflow.Split('\n').Where(line => !line.TrimStart().StartsWith("#", StringComparison.Ordinal)));

        foreach (var shard in matrix)
        {
            var occurrences = Regex.Matches(code, Regex.Escape(shard)).Count;

            Assert.True(
                occurrences == 1,
                $"'{shard}' appears {occurrences} times in the workflow outside its comments; the matrix is the only list it may appear in");
        }

        // A run with no projects named is every shard, and the dispatch input's default has to be
        // that empty value for it to be true of a dispatch nobody edited.
        Assert.Contains("default: \"\"", workflow, StringComparison.Ordinal);

        var configured = Directory
            .GetFiles(Path.Combine(RepositoryRoot().FullName, "mutation"), "stryker-*.json")
            .Select(path => Path.GetFileNameWithoutExtension(path)["stryker-".Length..])
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(configured, matrix.OrderBy(name => name, StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// One concurrency group for the whole workflow let a dispatch for one shard displace another
    /// shard's pending run, which is how a measurement was lost on 2026-12-05.
    /// </summary>
    /// <remarks>
    /// A group is what decides which pending run survives: when a newer run joins a group that
    /// already holds a waiting one, GitHub cancels the waiting run. The domain-policy dispatch of
    /// 04:34:53Z joined `mutation-mutation` two seconds after the second domain-operations
    /// measurement had queued behind the running one, and that run was cancelled before a job
    /// started - a shard's report lost to a dispatch for a different shard, with
    /// `cancel-in-progress: false` set, because that flag protects a running job and not a pending
    /// one. The group names the shard now, so the only run a dispatch can displace is another
    /// dispatch for the same shard, which is the one it means to replace.
    /// <para>
    /// Since 2026-12-13 the flag is an expression, not `false`: a pull request cancels its own
    /// predecessor on the shard. A predecessor that is still *running* is never cancelled by the
    /// group, so the newer shard waited on pull request #11 for 35 minutes behind the older push's
    /// domain-operations job and the check list showed it as queued with no runner. A measurement of
    /// a replaced commit has no reader; a review's shard about the newest commit has one.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_concurrency_group_is_per_shard_so_one_dispatch_cannot_displace_another()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        // A workflow-level block cannot see `matrix`, so a group that names the shard has to sit on
        // the job - and one left at the top would keep serialising the shards on its own.
        Assert.DoesNotMatch(
            new Regex(@"(?m)^concurrency:", RegexOptions.CultureInvariant),
            workflow);

        var jobGroup = Regex.Match(
            workflow,
            @"(?m)^    concurrency:\r?\n      group: (?<group>[^\r\n]+)\r?\n      cancel-in-progress: (?<cancel>[^\r\n]+)",
            RegexOptions.CultureInvariant);

        Assert.True(jobGroup.Success, "the mutation job declares no concurrency group");

        // Without the shard in the name every shard shares one group again, which is the bug.
        Assert.Contains("matrix.project", jobGroup.Groups["group"].Value, StringComparison.Ordinal);
        // A pull request cancels its predecessor on the same shard, and a measurement does not: a
        // review's shard about a replaced commit is work with no reader, while a nightly or a
        // dispatch is the number itself. The expression is written out, so a bare `true` - which
        // would cancel a running measurement - fails here.
        Assert.Equal(
            "${{ github.event_name == 'pull_request' }}",
            jobGroup.Groups["cancel"].Value);
    }

    /// <summary>
    /// A shard a dispatch did not name waits in a group of its own, so its stub cannot take, or
    /// give up, the group of the shard that is being measured.
    /// </summary>
    /// <remarks>
    /// A matrix job takes its group before its steps run, so the stub a dispatch starts for every
    /// shard it did not name holds that shard's group while it waits to skip its step. Measured
    /// 2026-12-05: the domain-operations dispatch of 06:07:51Z started a `domain-policy - not named
    /// by this dispatch` job that joined `mutation-mutation-domain-policy` and cancelled the pending
    /// domain-policy run `47484022318` two seconds later - the run that was to be the second half of
    /// the policy budget. The group therefore has to say which side of the dispatch a job is on: the
    /// named shard keeps its group, and a stub gets one that only another stub can join.
    /// </remarks>
    [Fact]
    public void A_shard_this_dispatch_did_not_name_waits_in_its_own_group()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        var jobGroup = Regex.Match(
            workflow,
            @"(?m)^    concurrency:\r?\n      group: (?<group>[^\r\n]+)\r?\n      cancel-in-progress: (?<cancel>[^\r\n]+)",
            RegexOptions.CultureInvariant);

        Assert.True(jobGroup.Success, "the mutation job declares no concurrency group");

        var group = jobGroup.Groups["group"].Value;

        // The shard is still in the name, or every shard shares one group again.
        Assert.Contains("matrix.project", group, StringComparison.Ordinal);

        // And the membership test the job's name already uses decides the group too, so the two
        // cannot disagree about which shard this job is.
        Assert.Contains("contains(format(' {0} ', github.event.inputs.projects)", group, StringComparison.Ordinal);

        // A shard this dispatch did not name has to land somewhere else.
        Assert.Contains("not-named", group, StringComparison.Ordinal);

        // A pull request is not a measurement and has no business in the group a nightly or a dispatch
        // is waiting in: as a pending run it could be cancelled by the next nightly - the loss this
        // group exists to prevent - and as a running one it would hold a review for hours behind a
        // measurement nobody asked it to wait for. So only a pull request gets that suffix: a dispatch
        // and the nightly still share one group per shard.
        Assert.Contains("github.event_name == 'pull_request'", group, StringComparison.Ordinal);

        // Keyed on the pull request, not on the run. With the run id in the group no two
        // pull-request runs ever meet, so three pushes to one branch queue three full sets of shards
        // behind each other - hours of runner time for commits the newest has already replaced. With
        // the pull request in the group a newer push joins the group its predecessor is waiting in,
        // and GitHub cancels that waiting run.
        Assert.Contains("github.event.pull_request.number", group, StringComparison.Ordinal);
        Assert.DoesNotContain("github.run_id", group, StringComparison.Ordinal);

        // A newer push cancels the waiting run by joining its group, and that was the only case the
        // flag had to allow for until 2026-12-13: two pushes to pull request #11 ran domain-operations
        // in one group, the older held it for 50 minutes, and the newer job sat queued with no runner
        // until the older finished. So a pull request cancels its own predecessor on the shard, and a
        // measurement - nightly or dispatch - still never is killed. Two pull requests have different
        // numbers, so one review cannot cancel another review's shard.
        // A pull request cancels its predecessor on the same shard, and a measurement does not: a
        // review's shard about a replaced commit is work with no reader, while a nightly or a
        // dispatch is the number itself. The expression is written out, so a bare `true` - which
        // would cancel a running measurement - fails here.
        Assert.Equal(
            "${{ github.event_name == 'pull_request' }}",
            jobGroup.Groups["cancel"].Value);

        // The whole expression, not its pieces: a fallback that returned the shard's own group, or a
        // branch that put `not-named-` where it does not name the stub's group, would still contain
        // every substring above. Written out, the failing shape is one edit away and this fails on it.
        const string membership =
            "contains(format(' {0} ', github.event.inputs.projects), format(' {0} ', matrix.project))";

        Assert.Equal(
            "mutation-${{ github.workflow }}-${{ (!github.event.inputs.projects || " + membership
            + ") && matrix.project || format('not-named-{0}', matrix.project) }}"
            + "-${{ github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || 'shared' }}",
            group);
    }

    /// <summary>
    /// The wizard fixture gets its clock from the anchor and from nowhere else, so an expired-draft
    /// rule cannot be tested against one instant and judged against another.
    /// </summary>
    /// <remarks>
    /// This is the defect that made run 15 disagree with run 14. `SeedAnchor` is read from the wall
    /// clock once, and the host is frozen at its midnight; the expiry test then backdated a draft
    /// with `DateTimeOffset.UtcNow`, which is 31 days minus however much of the anchor day has run,
    /// so the draft stopped being expired at 00:00 UTC. One MTP test host serves a whole Stryker run,
    /// so every session after midnight failed that test: 30 mutants of the policy shard carried it as
    /// an extra killer, and `RmaPolicyEvaluator.cs:305:18` - which ran in that tail - was reported
    /// killed in run 15 and surviving in run 14. The fixture may read the wall clock once, in the
    /// anchor both the host and the seed data are pinned to; a second read is the bug.
    /// </remarks>
    [Fact]
    public void The_wizard_fixture_reads_the_wall_clock_only_where_it_pins_the_host()
    {
        var text = RepositoryText("tests", "AIEnabledRma.Tests", "WebWizardTests.cs");

        // An instant, unlike a date, is compared against the frozen host; nothing in a test body
        // may take one from the wall clock.
        Assert.DoesNotContain("DateTimeOffset.UtcNow", text, StringComparison.Ordinal);

        // One read of the wall clock, and it is the anchor the host is frozen at. `Assert.Single`
        // rather than counting and comparing: the count form is xUnit2013, which `-warnaserror` - the
        // build CI runs - turns into an error, and the local `dotnet test` that first ran this guard
        // does not.
        Assert.Single(Regex.Matches(text, @"DateTime\.UtcNow"));
        Assert.Contains(
            "SeedAnchor = DateOnly.FromDateTime(DateTime.UtcNow)",
            text,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The trial lists are the red-first evidence behind every pinned claim in the mutation journal,
    /// and nothing ran them once they were written. A schedule is what keeps a pin from rotting
    /// quietly: a moved line, a renamed test and an assertion weakened until the row stops failing
    /// all leave a green suite and a survivor list nobody re-proved.
    /// </summary>
    /// <remarks>
    /// It is also the only check that can kill the shard runner's blind spot. The function-word list's
    /// literals are static-initializer mutants, initialised once by the runner's in-process execution,
    /// so a shard reports all 59 as surviving however good the tests are; a trial builds every row
    /// fresh, which is why the two live words are rows there.
    /// </remarks>
    [Fact]
    public void The_trial_lists_run_on_a_schedule_and_each_names_the_control_that_has_to_stay_green()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation-trials-scheduled.yml");
        var driver = RepositoryText("scripts", "mutation-trials.sh");

        Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
        Assert.Contains("cron:", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);

        // Through bash, for the reason the shard gate gives: the committed file mode is not something
        // a checkout guarantees.
        Assert.Contains("run: bash ./scripts/mutation-trials.sh", workflow, StringComparison.Ordinal);

        // The list of lists is the directory. A second copy in the workflow is the copy somebody
        // forgets, and the list that is in mutation/trials/ and not in it never runs while the job
        // still reports green - the silent skip this repository already paid for with the shard
        // matrix.
        Assert.Contains("mutation/trials/*.txt", driver, StringComparison.Ordinal);

        var code = string.Join(
            "\n",
            workflow.Split('\n').Where(line => !line.TrimStart().StartsWith("#", StringComparison.Ordinal)));

        Assert.DoesNotContain(".txt", code, StringComparison.Ordinal);

        // A survivor has to fail the run, and the driver has to keep going through the lists after
        // one: a broken list must not hide the verdict of the ones after it.
        Assert.Contains("failed=$((failed + 1))", driver, StringComparison.Ordinal);
        Assert.Contains("\"$failed\" -ne 0", driver, StringComparison.Ordinal);

        // Queued, never cancelled: a trial stopped halfway proves nothing about the rows it had not
        // reached, and it leaves a source file mutated in its container.
        Assert.Contains("cancel-in-progress: false", workflow, StringComparison.Ordinal);

        // Per-push CI stays a build and a test run: a row-by-row rebuild is minutes per list, and its
        // answer changes over days.
        Assert.DoesNotContain(
            "mutation-trials.sh",
            RepositoryText(".github", "workflows", "ci.yml"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// One cost model, in every file that states one: a mutant pays the filter its shard runs.
    /// </summary>
    /// <remarks>
    /// The other model - a 190.6 s rebuild per mutant plus the filter - was measured, contradicted by
    /// the runs, and corrected in plan §9 on 2026-12-03, but it stayed in the timeout's justification,
    /// the shard comment and the README's run time, where a reader deciding whether a run fits would
    /// meet it first. Those three sentences are the reason this test exists rather than a note: a
    /// figure that is corrected in the plan and left in the script is a figure nobody corrects.
    /// </remarks>
    [Theory]
    [InlineData(".github/workflows/mutation.yml")]
    [InlineData("scripts/mutation.sh")]
    [InlineData("README.md")]
    public void No_document_prices_a_mutant_at_a_rebuild(string file)
    {
        var text = RepositoryText(file);

        Assert.DoesNotContain("private rebuild", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2.8 minutes", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("about half an hour", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The ceilings the driver applies are checked against the pass their lists last ran, and the job's own
    /// timeout against that pass's total: both numbers come from the evidence committed beside the lists.
    /// </summary>
    /// <remarks>
    /// The first shape of this test required the ten caps to add up to less than the job's timeout, and the
    /// full pass took that apart. The committed logs now total 6,111 s - 102 minutes, a third of the job - but
    /// it was spent unevenly: name-pass used 867 s of its 930 s cap because two of its rows are 220 s, while a
    /// per-row allowance small enough to keep the caps under 300 minutes stops it. A sum of worst cases was
    /// never the night's cost. Each committed log now carries its list's own total, so this reads the pass
    /// instead: every list under its ceiling, the pass under the job, and that figure in the files that state
    /// it - which fails when a list is added or a run gets slower, not only when the arithmetic changes.
    /// A stopped list is not instant either: the row in flight returns from its own ten-minute bound before
    /// the stop lands, so the test also walks the lists in the driver's order, holds back every later list's
    /// measured time, five minutes and a deferral, and checks that the ceilings plus their deferrals fit.
    /// </remarks>
    [Fact]
    public void The_ceilings_clear_the_pass_their_lists_ran_and_the_job_timeout_covers_it()
    {
        var driver = RepositoryText("scripts", "mutation-trials.sh");

        // Read from the one place each ceiling is applied, so this cannot agree with a copy of the numbers:
        // three times a listed log's total plus ten minutes, or the row-count default for a list with none.
        var measuredCeiling = Regex.Match(driver, @"measured \* (\d+) \+ (\d+)");
        Assert.True(
            measuredCeiling.Success,
            "mutation-trials.sh no longer states a measured ceiling as measured * <factor> + <seconds>");
        var measuredFactor = int.Parse(measuredCeiling.Groups[1].Value, CultureInfo.InvariantCulture);
        var measuredFloor = int.Parse(measuredCeiling.Groups[2].Value, CultureInfo.InvariantCulture);

        var ceiling = Regex.Match(driver, @"count \* (\d+) \+ (\d+)");
        Assert.True(ceiling.Success, "mutation-trials.sh no longer states a fallback ceiling as count * <per row> + <per list>");
        var perRow = int.Parse(ceiling.Groups[1].Value, CultureInfo.InvariantCulture);
        var perList = int.Parse(ceiling.Groups[2].Value, CultureInfo.InvariantCulture);

        // The two terms that bound the night: the driver's own job allowance, and the deferral a stopped
        // list may overrun by while the row in flight returns from its own ten-minute bound. A ceiling is
        // only a bound on the job together with the deferral behind it.
        var jobAllowance = int.Parse(
            Regex.Match(driver, @"MUTATION_TRIALS_JOB_TIMEOUT:-\$\(\((\d+) \* 60\)\)").Groups[1].Value,
            CultureInfo.InvariantCulture) * 60;
        var deferral = int.Parse(
            Regex.Match(driver, @"MUTATION_TRIALS_DEFERRAL:-(\d+)").Groups[1].Value,
            CultureInfo.InvariantCulture);
        Assert.True(
            deferral >= 600,
            $"the deferral is {deferral} s: a stopped list waits for the row in flight, whose own bound is ten minutes");

        var lists = Directory.GetFiles(
                Path.Combine(RepositoryRoot().FullName, "mutation", "trials"), "*.txt")
            .OrderBy(file => Path.GetFileName(file), StringComparer.Ordinal)
            .Select(file => (
                Name: Path.GetFileName(file),
                Rows: File.ReadAllLines(file)
                    .Count(row => row.Length > 0 && !row.StartsWith('#') && row.Contains('@')),
                Log: file[..^4] + ".log"))
            .ToArray();

        var measured = new int[lists.Length];
        for (var i = 0; i < lists.Length; i++)
        {
            // The log's own summary, which every run writes there as well as to the console.
            var total = Regex.Match(File.ReadAllText(lists[i].Log), @"without a verdict in (\d+)s");
            Assert.True(
                total.Success,
                $"{lists[i].Name}'s log carries no measured total: every run writes its summary into the log");
            measured[i] = int.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture);

            var limit = measured[i] > 0
                ? (measured[i] * measuredFactor) + measuredFloor
                : (lists[i].Rows * perRow) + perList;
            Assert.True(
                measured[i] < limit,
                $"{lists[i].Name} took {measured[i]} s against its {limit} s ceiling: the ceiling is no longer an allowance over the pass it last ran");
        }

        var pass = measured.Sum();
        Assert.True(
            pass < jobAllowance,
            $"the pass in the committed logs adds up to {pass} s against the job's {jobAllowance}: raise timeout-minutes, or run fewer lists a night");

        // The worst case the driver admits: every list takes its ceiling and then defers for one row before
        // the stop lands. In the order the driver runs them, each ceiling is what the job has left once the
        // lists after it are reserved their measured time, five minutes and a deferral - the driver's own
        // expression - so the ceilings and their deferrals fit the job.
        var available = jobAllowance;
        for (var i = 0; i < lists.Length; i++)
        {
            var reserve = 0;
            for (var j = i + 1; j < lists.Length; j++)
            {
                reserve += measured[j] + 300 + deferral;
            }

            var allowance = measured[i] > 0
                ? (measured[i] * measuredFactor) + measuredFloor
                : (lists[i].Rows * perRow) + perList;
            var budget = Math.Min(allowance, available - deferral - reserve);
            Assert.True(
                budget > 0,
                $"{lists[i].Name} has no time left: {available} s available, {reserve} s reserved and a {deferral} s deferral");
            available -= budget + deferral;
        }

        Assert.True(
            available >= 0,
            $"the ceilings and their deferrals overrun the job by {-available} s");

        // The pass's own figure in the files a reader meets first, so nobody prices the night from a sum of
        // allowances or from a run that had fewer lists.
        foreach (var text in new[] { driver, RepositoryText("README.md"), RepositoryText("plan.md") })
        {
            Assert.Contains(
                $"{pass.ToString("N0", CultureInfo.InvariantCulture)} s",
                text,
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The pass total the gate test reads is the sum of the totals in the trial logs, and three files
    /// state it. A re-run of one list moves that figure in all three at once; the first pull-request
    /// run failed because they still stated the previous one. This script prints the sum and names the
    /// file that disagrees, so the next run edits them once.
    /// </summary>
    [Fact]
    public void The_totals_script_prints_the_pass_and_names_a_file_that_does_not_state_it()
    {
        var (exit, output, error) = Run("bash", "scripts/mutation-totals.sh");

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains("pass total: 6,111 s", output, StringComparison.Ordinal);
        Assert.Contains("measured ceilings: 24,333 s", output, StringComparison.Ordinal);

        var directory = Directory.CreateTempSubdirectory("rma-mutation-totals-");
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "scripts"));
            Directory.CreateDirectory(Path.Combine(directory.FullName, "mutation", "trials"));

            File.Copy(
                Path.Combine(RepositoryRoot().FullName, "scripts", "mutation-totals.sh"),
                Path.Combine(directory.FullName, "scripts", "mutation-totals.sh"));

            // The ceiling factors are read from the driver, so the copy needs the one line it reads.
            File.WriteAllText(
                Path.Combine(directory.FullName, "scripts", "mutation-trials.sh"),
                "allowance=$((measured * 3 + 600))\n");
            File.WriteAllText(Path.Combine(directory.FullName, "mutation", "trials", "one.txt"), "rows\n");
            File.WriteAllText(
                Path.Combine(directory.FullName, "mutation", "trials", "one.log"),
                "1 row(s), 1 killed, 0 survived, 0 unchanged, 0 without a verdict in 90s\n");
            File.WriteAllText(Path.Combine(directory.FullName, "README.md"), "no total here\n");
            File.WriteAllText(Path.Combine(directory.FullName, "plan.md"), "90 s\n");

            var disagreeing = Run(
                "bash",
                Path.Combine(directory.FullName, "scripts", "mutation-totals.sh").Replace('\\', '/'));

            Assert.Equal(1, disagreeing.ExitCode);
            Assert.Contains(
                "README.md does not state \"90 s\"",
                disagreeing.Output + disagreeing.Error,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "plan.md does not state",
                disagreeing.Output + disagreeing.Error,
                StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A run is checkable only through its report. A budget is written from two runs whose reports
    /// agree mutant for mutant, and Stryker writes into a temporary copy of the tree that the script
    /// deletes on the way out — so the script copies the JSON out and the job uploads it.
    /// </summary>
    [Fact]
    public void The_reports_are_kept_so_two_runs_can_be_compared_mutant_for_mutant()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");
        var script = RepositoryText("scripts", "mutation.sh");

        // Pinned to a release commit like every other action here, so the uploader cannot change under
        // the file that names it.
        Assert.Contains(
            "actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2",
            workflow,
            StringComparison.Ordinal);

        // Uploaded when the gate failed too: the run that went red is the one whose report is read next.
        Assert.Contains("if: always()", workflow, StringComparison.Ordinal);
        Assert.Contains("path: mutation-reports-out", workflow, StringComparison.Ordinal);
        Assert.Contains("MUTATION_REPORTS: mutation-reports-out", workflow, StringComparison.Ordinal);

        // The copy has to happen in the body of the script, after the run that writes the report and
        // before the counts are read: cleanup is an EXIT trap, so a copy there would find nothing.
        var run = script.IndexOf("dotnet stryker -f", StringComparison.Ordinal);
        var copy = script.IndexOf("cp -f {} \"$REPORTS/$project/\"", StringComparison.Ordinal);
        var counting = script.IndexOf("mutation-report.pl count \"$TREE\" $GATED", StringComparison.Ordinal);

        Assert.True(copy > 0, "the script does not copy the reports out of the working tree");
        Assert.True(run > 0 && copy > run, "the copy has to follow the run that writes the report");
        Assert.True(counting > copy, "the copy has to happen before the counts are read from the tree");
    }

    /// <summary>
    /// A budget that has never been taken has a mode of its own: measuring runs the projects asked
    /// for and compares nothing, and a dispatch input starts it deliberately, because a domain
    /// measurement is hours long rather than something the clock should start.
    /// </summary>
    /// <remarks>
    /// Unmeasured projects no longer refuse the run — they are reported, and the projects that do
    /// have budgets are gated (see <c>The_run_gates_the_projects_with_budgets_and_reports_the_ones_without</c>).
    /// What this pins is that a measurement still runs everything it is given and never claims a pass.
    /// </remarks>
    [Fact]
    public void A_project_with_no_budget_can_be_measured_without_being_called_a_pass()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");
        var script = RepositoryText("scripts", "mutation.sh");

        // The dispatch that produces a measurement, and the one project it runs.
        Assert.Contains("measure:", workflow, StringComparison.Ordinal);
        Assert.Contains("MUTATION_MEASURE:", workflow, StringComparison.Ordinal);

        var measures = script.IndexOf("GATED=$PROJECTS", StringComparison.Ordinal);
        var skipsComparison = script.IndexOf("[ \"$MEASURE\" = 0 ] || continue", StringComparison.Ordinal);
        var saysMeasured = script.IndexOf("measured, not compared", StringComparison.Ordinal);

        Assert.True(measures > 0, "the measure mode no longer runs every project it was asked for");
        Assert.True(skipsComparison > 0, "the comparison does not skip a project being measured");
        Assert.True(saysMeasured > skipsComparison, "the measure mode does not say it measured rather than passed");
    }

    /// <summary>
    /// The preflight is per project. Refusing the whole list over one project with no entry stopped
    /// the budgets that do exist from being compared with any run: privacy was measured on 2026-12-02
    /// and its 178 mutants went unchecked from that day on, because the five domain shards had no
    /// entry and their absence cancelled the one check that could have run.
    /// </summary>
    /// <remarks>
    /// A missing entry is a measurement that has not happened, so it is reported with the command
    /// that takes it; an entry that exists and cannot be read is a broken number and is still
    /// refused; and a run in which nothing could be gated exits non-zero rather than reporting a pass
    /// it never made. The gated list is what the run, the counting and the comparison are built from,
    /// so a project cannot be named as ungated and still be run.
    /// </remarks>
    [Fact]
    public void The_run_gates_the_projects_with_budgets_and_reports_the_ones_without()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        // The two lists, and the entry check that fills them.
        Assert.Contains("GATED=", script, StringComparison.Ordinal);
        Assert.Contains("UNBUDGETED=", script, StringComparison.Ordinal);
        // Both readers take the presence field that budget_for now prints first. A three-field read
        // shifts every number by one and compares survivors with the mutant total: the first run of
        // this change reported "0 survivors within a budget of 178" and passed, because the budget
        // it read was the run's own mutant count.
        Assert.Equal(
            2,
            Regex.Matches(script, "read -r budget_present budget_mutants budget_survived budget_uncovored").Count);

        // Nothing runs, counts or compares the requested list: each of those reads $GATED.
        Assert.Contains("for project in $GATED; do", script, StringComparison.Ordinal);
        Assert.Contains("mutation-report.pl count \"$TREE\" $GATED", script, StringComparison.Ordinal);
        Assert.DoesNotContain("for project in $PROJECTS; do\n    config=", script, StringComparison.Ordinal);

        // An absent entry is reported, not fatal, and the refusal for an entry that exists but
        // cannot be read follows it rather than replacing it.
        var missing = script.IndexOf("if [ \"$budget_present\" != yes ]", StringComparison.Ordinal);
        var reported = script.IndexOf("UNBUDGETED=\"$UNBUDGETED $project\"", StringComparison.Ordinal);
        var unreadable = script.IndexOf("has no measured mutant total", StringComparison.Ordinal);

        Assert.True(missing > 0, "the script does not check whether a project has an entry");
        Assert.True(reported > missing, "a project with no entry is not added to the reported list");
        Assert.True(unreadable > reported, "an unreadable entry is refused before the missing-entry check");

        // The summary names what was not gated, and the command that would measure it.
        Assert.Contains("not gated, no budget:", script, StringComparison.Ordinal);
        Assert.Contains("MUTATION_MEASURE=1 MUTATION_PROJECTS=", script, StringComparison.Ordinal);

        // A run that gated nothing is a failure rather than a quiet pass, which is the shape of the
        // gate this replaces: a green nightly that compared no number with anything.
        var nothingGated = script.IndexOf("nothing was gated", StringComparison.Ordinal);
        var exitOne = script.IndexOf("exit 1", nothingGated, StringComparison.Ordinal);

        Assert.True(nothingGated > 0, "the script does not refuse a run that gates nothing");
        Assert.True(exitOne > nothingGated, "the run that gates nothing does not exit non-zero");

        // And the split can be read without docker, so an operator sees what a run would gate before
        // a job is started rather than after it was billed for.
        var select = script.IndexOf("MUTATION_SELECT", StringComparison.Ordinal);
        var requiresDocker = script.IndexOf("docker is required", StringComparison.Ordinal);

        Assert.Contains("gated: %s", script, StringComparison.Ordinal);
        Assert.True(select > 0 && requiresDocker > select, "the selection cannot be printed without docker");
    }

    /// <summary>
    /// The README describes the gating the script does. It said the script "still refuses it by name"
    /// for a project with no entry, and that it refuses "a project with no entry, or a budget larger
    /// than that project's total" — the gating change of 2026-12-03 made both untrue, and a reader
    /// would have concluded that an unmeasured shard stops the whole run instead of being reported.
    /// </summary>
    [Fact]
    public void The_readme_describes_gating_and_reporting_rather_than_refusing_a_project()
    {
        var readme = RepositoryText("README.md");

        Assert.Contains("It no longer refuses a project with no entry", readme, StringComparison.Ordinal);
        Assert.Contains("the projects that have one and reports the rest", readme, StringComparison.Ordinal);
        Assert.Contains("refuses a file", readme, StringComparison.Ordinal);

        Assert.DoesNotContain("refuses it by name", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("a project with no entry, or a budget larger", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// Which shards are ungated is a fact in mutation/baseline.json, not a wording choice: only privacy
    /// has an entry, so every run reports all five domain shards as ungated. The README said the domain
    /// project "has no entry, so the script still refuses it by name" until the gating change made that
    /// untrue, and it then said "each domain shard is named as ungated" without naming one — a reader
    /// could not tell a shard that has no budget from a shard the run leaves out.
    /// </summary>
    [Fact]
    public void The_readme_names_every_shard_that_has_no_budget_as_still_ungated()
    {
        var readme = RepositoryText("README.md");
        var script = RepositoryText("scripts", "mutation.sh");

        var budgeted = JsonDocument.Parse(RepositoryText("mutation", "baseline.json"))
            .RootElement.GetProperty("projects").EnumerateObject()
            .Select(project => project.Name)
            .ToHashSet(StringComparer.Ordinal);

        var defaults = Regex.Match(script, "PROJECTS=\\$\\{MUTATION_PROJECTS:-\"([^\"]*)\"\\}")
            .Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        Assert.NotEmpty(budgeted);

        var ungated = defaults.Where(project => !budgeted.Contains(project)).ToList();

        // The ungated shards are spelled out rather than counted, so a shard that gains a budget moves
        // out of this list in the same change that records it and the diff says which one. Retention
        // and payment left it on 2026-12-03, webhooks on 2026-12-04, operations and policy on
        // 2026-12-05 - the last two from two agreeing reports each - so the list is empty now, and a
        // shard that loses its entry shows up here rather than passing unnoticed.
        Assert.Empty(ungated);
        Assert.Contains("nothing could be gated", readme, StringComparison.Ordinal);

        // A shard that was measured is named as measured, so the README cannot keep calling it ungated
        // after its budget is written.
        Assert.Contains("`domain-retention` is measured", readme, StringComparison.Ordinal);
        Assert.Contains("`domain-payment` is measured", readme, StringComparison.Ordinal);
        Assert.Contains("`domain-webhooks` is measured", readme, StringComparison.Ordinal);
        Assert.Contains("`domain-operations` is measured", readme, StringComparison.Ordinal);
        Assert.Contains("`domain-policy` is measured", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// The policy shard's budget is one survivor on purpose: the `ruleId = string.Empty` on the false
    /// path of `MatchesFraudIndicator` writes an `out` parameter that no caller reads there.
    /// </summary>
    /// <remarks>
    /// The mutant is `RmaPolicyEvaluator.cs:305:18`, the `String` mutation of `ruleId = string.Empty` to
    /// `"Stryker was here!"`. Its 30-mutant reputation as a survivor came from a test that was failing
    /// for a clock reason, not from a hole a test could close: with the mutant applied alone, the
    /// shard's whole filter passes, 145 tests at both anchors. Pinned here so a second survivor is a
    /// budget failure rather than a sentence someone has to remember, and so this one keeps its reason
    /// beside it in the README.
    /// </remarks>
    [Fact]
    public void The_policy_budget_records_the_one_equivalent_mutant_it_cannot_kill()
    {
        var baseline = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement;
        var entry = baseline.GetProperty("projects").GetProperty("domain-policy");

        Assert.Equal(95, entry.GetProperty("mutants").GetInt32());
        Assert.Equal(1, entry.GetProperty("survivors").GetInt32());
        Assert.Equal(0, entry.GetProperty("noCoverage").GetInt32());

        var readme = RepositoryText("README.md");

        Assert.Contains("RmaPolicyEvaluator.cs:305:18", readme, StringComparison.Ordinal);
        Assert.Contains("no caller reads", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// The budget records which mutants survive, not only how many, so a change that kills one and
    /// creates another is a budget failure rather than the same number twice.
    /// </summary>
    /// <remarks>
    /// A count cannot tell those apart: 18 mutants with two survivors stays two survivors whether the
    /// survivors are the two equivalent mutants the budget allows or two holes nobody has looked at.
    /// Each entry therefore lists the surviving mutants by identity - path, line, column, mutator and
    /// replacement - and the list is required to agree with the count beside it, so one cannot move
    /// without the other.
    /// </remarks>
    [Fact]
    public void The_budget_records_each_surviving_mutant_by_identity()
    {
        var baseline = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement;

        foreach (var project in baseline.GetProperty("projects").EnumerateObject())
        {
            var survivors = project.Value.GetProperty("survivors").GetInt32();
            var listed = project.Value.GetProperty("survivingMutants").EnumerateArray()
                .Select(mutant => mutant.GetString()!)
                .ToList();

            Assert.True(
                survivors == listed.Count,
                $"{project.Name} records {survivors} survivors and lists {listed.Count} of them");
            Assert.Equal(listed.Count, listed.Distinct(StringComparer.Ordinal).Count());
        }

        var policy = baseline.GetProperty("projects").GetProperty("domain-policy")
            .GetProperty("survivingMutants").EnumerateArray()
            .Select(mutant => mutant.GetString()!)
            .ToList();

        Assert.Equal(
            new[] { "src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:305:18:String mutation:\"Stryker was here!\"" },
            policy.ToArray());

        var webhooks = baseline.GetProperty("projects").GetProperty("domain-webhooks")
            .GetProperty("survivingMutants").EnumerateArray()
            .Select(mutant => mutant.GetString()!)
            .ToList();

        Assert.Equal(
            new[] { "src/AIEnabledRma.Data/EfWebhookEventLedger.cs:50:17:Statement mutation:;" },
            webhooks.ToArray());

        Assert.Empty(baseline.GetProperty("projects").GetProperty("domain-operations")
            .GetProperty("survivingMutants").EnumerateArray());
    }

    /// <summary>
    /// The reader prints a surviving mutant as one identity line, so two runs can be compared and a
    /// budget can be checked without either of them reading a count.
    /// </summary>
    [Fact]
    public void The_report_prints_a_surviving_mutant_by_its_identity()
    {
        var tree = TreeWith(("domain-webhooks", """
            {"schemaVersion":"1","files":{"/src/src/A.cs":{"mutants":[
              {"id":"1","mutatorName":"Statement mutation","replacement":";","status":"Survived",
               "location":{"start":{"line":50,"column":17},"end":{"line":50,"column":18}}},
              {"id":"2","mutatorName":"String","replacement":"\"x\"","status":"Killed",
               "location":{"start":{"line":7,"column":3},"end":{"line":8,"column":4}}}
            ]}}}
            """));

        var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "survivors", tree, "domain-webhooks");

        Assert.True(exit == 0, error);
        Assert.Equal("src/A.cs:50:17:Statement mutation:;\n", output.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    /// <summary>
    /// Which test killed a mutant used to be a question only a replay could answer: the artifact keeps
    /// the JSON report and nothing else, and `killedBy` holds opaque test ids. The names are in the same
    /// document, under `testFiles`, one entry per test file the runner reported — the filtered classes
    /// that actually ran — so the reader resolves them and a kill stays attributable after the run and
    /// its working tree are gone.
    /// </summary>
    /// <remarks>
    /// This is what a shard's budget cannot say. A budget records the mutants that survived; deciding
    /// whether a test class earns the ninety seconds a mutant pays for it needs the opposite list, and
    /// copying Stryker's console report into the artifact would have been a second copy of a table the
    /// JSON already carries, kept in a format nothing here can check.
    /// </remarks>
    [Fact]
    public void The_report_names_the_tests_that_killed_each_mutant()
    {
        var tree = TreeWith(("domain-policy", """
            {"schemaVersion":"1",
             "testFiles":{"/src/tests/AIEnabledRma.Tests/RmaPolicyEvaluatorTests.cs":{"language":"cs","source":"",
               "tests":[
                 {"id":"aaa","name":"AIEnabledRma.Tests.RmaPolicyEvaluatorTests.A_denial_names_its_reason"},
                 {"id":"bbb","name":"AIEnabledRma.Tests.WebWizardTests.A_step_past_the_window_is_refused"}]}},
             "files":{"/src/src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs":{"mutants":[
               {"id":"1","mutatorName":"String mutation","replacement":"\"x\"","status":"Killed","killedBy":["bbb","aaa"],
                "location":{"start":{"line":50,"column":18},"end":{"line":50,"column":30}}},
               {"id":"2","mutatorName":"Statement mutation","replacement":";","status":"Killed","killedBy":["bbb"],
                "location":{"start":{"line":51,"column":17},"end":{"line":51,"column":18}}},
               {"id":"3","mutatorName":"String mutation","replacement":"\"y\"","status":"Killed","killedBy":["ccc"],
                "location":{"start":{"line":52,"column":3},"end":{"line":52,"column":9}}},
               {"id":"4","mutatorName":"String mutation","replacement":"\"z\"","status":"Killed","killedBy":[],
                "location":{"start":{"line":53,"column":3},"end":{"line":53,"column":9}}},
               {"id":"5","mutatorName":"String mutation","replacement":"\"w\"","status":"Survived","killedBy":[],
                "location":{"start":{"line":54,"column":3},"end":{"line":54,"column":9}}},
               {"id":"6","mutatorName":"Logical","replacement":"!","status":"Timeout","killedBy":[],
                "location":{"start":{"line":55,"column":1},"end":{"line":55,"column":2}}}
             ]}}}
            """));

        try
        {
            var (exit, output, error) = Run("perl", "scripts/mutation-report.pl", "killers", tree, "domain-policy");

            Assert.True(exit == 0, error);

            // One line per kill: the mutant's identity, then the tests that killed it, sorted by name
            // rather than in the report's order, because `killedBy` is a set and a diff between two runs
            // is not worth paying for an order Stryker does not promise.
            //
            // The third line is a kill whose id the report does not name, which is what a partial or
            // older `testFiles` leaves behind: it prints `?<id>`, so a missing name reads as a question
            // and not as a test that happens to be called a hash. The fourth is a killed mutant no test
            // claims: the line stays, with nothing after the separator, because a kill nobody claimed is
            // a fact about the run and a dropped line would hide it. The survivor and the timeout name no
            // killer at all, and `count` is what reports those.
            Assert.Equal(
                """
                src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:50:18:String mutation:"x"|AIEnabledRma.Tests.RmaPolicyEvaluatorTests.A_denial_names_its_reason, AIEnabledRma.Tests.WebWizardTests.A_step_past_the_window_is_refused
                src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:51:17:Statement mutation:;|AIEnabledRma.Tests.WebWizardTests.A_step_past_the_window_is_refused
                src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:52:3:String mutation:"y"|?ccc
                src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs:53:3:String mutation:"z"|

                """.ReplaceLineEndings("\n"),
                output.ReplaceLineEndings("\n"));
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    /// <summary>
    /// The gate compares the surviving mutants themselves, so killing one and creating another fails
    /// even though the count did not move.
    /// </summary>
    [Fact]
    public void The_gate_compares_surviving_mutants_by_identity_not_by_count()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        Assert.Contains("mutation-report.pl survivors \"$TREE\"", script, StringComparison.Ordinal);
        Assert.Contains("mutation-report.pl budget-survivors \"$BASELINE\"", script, StringComparison.Ordinal);

        // The two lists are diffed, and the difference is what fails the shard.
        var listed = script.IndexOf("budget-survivors \"$BASELINE\"", StringComparison.Ordinal);
        var diff = script.IndexOf("diff -u", StringComparison.Ordinal);
        var failed = script.IndexOf("the surviving mutants are not the ones the budget records", StringComparison.Ordinal);

        Assert.True(listed > 0, "the gate never reads the mutants the budget lists");
        Assert.True(diff > listed, "the gate does not diff the two lists");
        Assert.True(failed > diff, "a difference between the lists does not fail the shard");

        // And a count that disagrees with the list beside it is refused here, not left for a review.
        Assert.Contains("lists %s", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// A shard that tests fewer mutants than its budget records has stopped mutating the code that
    /// budget describes, and neither comparison the gate already makes can see it: survivors below
    /// the budget's allowance pass the count, and two lists of survivors can agree while the
    /// population under them has shrunk. On 2026-12-03 the webhooks shard finished in 3m22s having
    /// created no mutants, because its `mutate` glob pointed at a file that holds none - a run this
    /// gate would have reported as within budget.
    /// </summary>
    /// <remarks>
    /// The comparison is against the population the budget was measured from, so growth is not a
    /// failure: a change that adds mutants and kills them is still inside its budget. A shortfall is
    /// not a smaller budget but a stale one, and the answer is the pair of runs that measures the
    /// shard at this commit rather than a smaller number in the file.
    /// </remarks>
    [Fact]
    public void A_shard_that_tests_fewer_mutants_than_its_budget_records_fails()
    {
        var script = RepositoryText("scripts", "mutation.sh");
        var readme = RepositoryText("README.md");

        // Inside the gate's own comparison, after the budget line and before the survivors: the
        // population is what both of those checks are counted over.
        var measureSkips = script.IndexOf("[ \"$MEASURE\" = 0 ] || continue", StringComparison.Ordinal);
        var budgetLine = script.IndexOf("budget:         %s survivors, %s never executed, of %s mutants", StringComparison.Ordinal);
        var shortfall = script.IndexOf("if [ \"$mutants\" -lt \"$budget_mutants\" ]", StringComparison.Ordinal);
        var survivors = script.IndexOf("if [ \"$survived\" -gt \"$budget_survived\" ]", StringComparison.Ordinal);

        Assert.True(measureSkips > 0, "the comparison does not skip a project being measured");
        Assert.True(budgetLine > 0, "the run no longer prints the population its budget records");
        Assert.True(shortfall > budgetLine, "the gate does not compare the run's population with its budget's");
        Assert.True(shortfall < survivors, "the population is compared after the survivors rather than before them");

        // It fails the shard and says what the shortfall means, not only that two numbers differ.
        Assert.Contains("is not mutating the code it was measured over", script, StringComparison.Ordinal);
        Assert.Contains("failures=1", script[shortfall..survivors], StringComparison.Ordinal);

        // And the README describes the rule rather than only the number it protects.
        Assert.Contains("tests fewer mutants than the budget records", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// The webhooks shard's budget is one survivor, and it is the one no test can observe: the
    /// blank-number `return` was pinned by watching the SQL and is killed, while the explicit
    /// `RollbackAsync` leaves the same answer, row and rollback behind.
    /// </summary>
    /// <remarks>
    /// Pinned here so a second survivor is a budget failure rather than a sentence someone has to
    /// remember, and so the survivor keeps its reason beside it in the README.
    /// </remarks>
    [Fact]
    public void The_webhooks_budget_records_the_one_equivalent_mutant_it_cannot_kill()
    {
        var baseline = JsonDocument.Parse(RepositoryText("mutation", "baseline.json")).RootElement;
        var entry = baseline.GetProperty("projects").GetProperty("domain-webhooks");

        Assert.Equal(1, entry.GetProperty("survivors").GetInt32());
        Assert.Equal(0, entry.GetProperty("noCoverage").GetInt32());

        var readme = RepositoryText("README.md");

        Assert.Contains(
            "`RollbackAsync`, which `await using` does on dispose anyway",
            readme,
            StringComparison.Ordinal);

        // The blank-number one is killed by a test that watches the SQL, and the README has to say so
        // rather than keep listing it as an allowance.
        Assert.Contains("A_blank_number_is_answered_without_a_lookup", readme, StringComparison.Ordinal);
    }

    /// <summary>
    /// The mutation work is split into shards, one per concern, and every file with statements the
    /// single config used to carry still belongs to exactly one of them. Two things follow from that: a mutant stops
    /// paying for the tests of a file it cannot reach — the measured filter was 92% six classes, of
    /// which the policy's own 25 tests were 0.1 s — and each shard can be measured and budgeted on its
    /// own, cheapest first. A mutant pays for the filter it runs, not for a rebuild of its own: the
    /// 190.6 s build measured on 2026-12-03 was a whole `--no-incremental` build, while mutants cost
    /// about their filter (retention 23 tested in five minutes, the runner 52 s each on policy), so the
    /// split is worth the difference in filter passes — about a quarter of the work — and a report that
    /// can be attributed to one concern and checked before it is written as a budget.
    /// </summary>
    /// <remarks>
    /// The rules here are a partition: no file in two shards (it would be measured twice and counted
    /// against two budgets), nothing dropped from the set the old config carried, a filter that selects
    /// something, and every shard named in the script's default list — a shard missing from it is a
    /// project nobody runs and nobody gates.
    /// </remarks>
    [Fact]
    public void The_domain_project_is_sharded_by_concern_and_every_file_has_exactly_one_home()
    {
        string[] shards =
        [
            "mutation/stryker-domain-policy.json",
            "mutation/stryker-domain-operations.json",
            "mutation/stryker-domain-payment.json",
            "mutation/stryker-domain-retention.json",
            "mutation/stryker-domain-webhooks.json",
            "mutation/stryker-domain-scope.json",
        ];

        var claimed = new List<string>();

        foreach (var shard in shards)
        {
            var root = JsonDocument.Parse(RepositoryText(shard)).RootElement.GetProperty("stryker-config");
            var mutated = root.GetProperty("mutate").EnumerateArray()
                .Select(entry => entry.GetString()!)
                .ToList();

            Assert.NotEmpty(mutated);
            Assert.False(
                string.IsNullOrWhiteSpace(root.GetProperty("test-case-filter").GetString()),
                $"{shard} selects no tests, so every mutant in it would run against the whole filtered suite");

            Assert.Empty(mutated.Intersect(claimed));
            claimed.AddRange(mutated);
        }

        Assert.Equal(
            new[]
            {
                "**/EfWebhookEventLedger.cs",
                "**/Operations/Operations.cs",
                "**/Operations/PaymentReconciler.cs",
                "**/Operations/Retention.cs",
                "**/Rules/RmaDecisionReason.cs",
                "**/Rules/RmaPolicyEvaluator.cs",
                "**/Triage/ScopeGuard.cs",
            },
            claimed.OrderBy(entry => entry, StringComparer.Ordinal));

        var script = RepositoryText("scripts", "mutation.sh");

        foreach (var shard in shards)
        {
            var project = Path.GetFileNameWithoutExtension(shard)["stryker-".Length..];

            Assert.Contains(project, script, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A shard's filter names real test classes, and names a class from every test file whose tests
    /// construct a type declared in one of the shard's mutated files.
    /// </summary>
    /// <remarks>
    /// The filters were first written by grepping the test tree for each mutated type's name. That is
    /// not the same question as "which tests can reach this code", and it answered wrong: the policy
    /// shard left out <c>RequestConcurrencyTests</c>, which constructs an <c>RmaPolicyEvaluator</c>, and
    /// <c>WebWizardTests</c>, which drives one through the wizard and asserts on its reason and rule
    /// trace. With coverage analysis off every in-filter test is scored as covering every covered
    /// mutant (stryker-net #3629), so a test missing from a filter does not lower a mutant's score —
    /// it makes the mutant look unkilled, and that survivor is then written into the budget as a fact.
    ///
    /// So the property pinned here is reachability rather than a name: a selected class must exist (a
    /// typo selects nothing, and Stryker then falls back to the whole suite), and a test file that
    /// constructs a type from the shard's own mutated files must have one of its classes selected.
    /// Enums are excluded because naming a decision reason is data, not a call; the records are not,
    /// deliberately — constructing one runs the file's code, and a shard that cannot see such a test
    /// cannot rule it out as a killer either.
    /// </remarks>
    [Fact]
    public void Every_shard_filter_names_its_tests_by_reachability_and_not_by_grep()
    {
        string[] shards =
        [
            "mutation/stryker-domain-policy.json",
            "mutation/stryker-domain-operations.json",
            "mutation/stryker-domain-payment.json",
            "mutation/stryker-domain-retention.json",
            "mutation/stryker-domain-webhooks.json",
            "mutation/stryker-namepass.json",
            "mutation/stryker-domain-scope.json",
        ];

        var testClasses = typeof(MutationGateTests).Assembly.GetTypes()
            .Where(type => type.Name.EndsWith("Tests", StringComparison.Ordinal))
            .Select(type => type.Name)
            .ToHashSet(StringComparer.Ordinal);

        var testSources = RepositoryFiles("tests", "AIEnabledRma.Tests").ToList();

        foreach (var shard in shards)
        {
            var root = JsonDocument.Parse(RepositoryText(shard)).RootElement.GetProperty("stryker-config");
            var selected = root.GetProperty("test-case-filter").GetString()!
                .Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim()["FullyQualifiedName~".Length..])
                .ToHashSet(StringComparer.Ordinal);

            foreach (var name in selected)
            {
                Assert.Contains(name, testClasses);
            }

            var declared = root.GetProperty("mutate").EnumerateArray()
                .SelectMany(entry => SourceFilesFor(entry.GetString()!))
                .SelectMany(path => Regex.Matches(File.ReadAllText(path), @"\b(?:class|record|struct)\s+([A-Z]\w+)")
                    .Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            Assert.NotEmpty(declared);

            foreach (var file in testSources)
            {
                if (Path.GetFileName(file) == "MutationGateTests.cs")
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                var constructed = declared.Any(name =>
                    Regex.IsMatch(text, $@"\bnew\s+{Regex.Escape(name)}\s*[({{\[]"));

                if (!constructed)
                {
                    continue;
                }

                var classes = Regex.Matches(text, @"\b(?:class|record|struct)\s+(\w+Tests)\b")
                    .Select(match => match.Groups[1].Value)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                Assert.True(
                    classes.Count == 0 || classes.Any(selected.Contains),
                    $"{shard} mutates a type that {Path.GetFileName(file)} constructs, but no class from "
                    + $"that file ({string.Join(", ", classes)}) is in its filter, so every mutant only "
                    + "that file could kill would be reported as a survivor and budgeted as one");
            }
        }
    }

    /// <summary>
    /// The job is named for the shard it runs, and a job this dispatch did not name says which step it
    /// skipped.
    /// </summary>
    /// <remarks>
    /// A matrix expands whether or not a dispatch wants every shard, and the selection is a step
    /// condition, so a dispatch of one project starts six jobs of which five do nothing. Named
    /// `mutation`, those five are green ticks that read as five gated shards beside the one that ran,
    /// and a skipped step does not appear in a run's check list at all - the only evidence is a log
    /// nobody opened. The name carries the shard and says which jobs were not named, and the job that
    /// was not named has a step named after the one it stood in for. The four readers of the selection
    /// - the name, the concurrency group and the two steps - are asserted to share one membership test,
    /// so a shard cannot be named as run and announced as skipped, or wait in another shard's group.
    /// </remarks>
    [Fact]
    public void A_job_is_named_after_its_shard_and_an_unselected_job_says_what_it_skipped()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        var name = Regex.Match(workflow, @"(?m)^    name: (?<name>.+)$");

        Assert.True(name.Success, "the mutation job has no name, so every job of a run lists as `mutation`");
        Assert.Contains("matrix.project", name.Groups["name"].Value, StringComparison.Ordinal);
        Assert.Contains("not named by this dispatch", name.Groups["name"].Value, StringComparison.Ordinal);

        var steps = Regex.Matches(workflow, @"(?m)^      - name: (?<name>.+)$")
            .Select(match => match.Groups["name"].Value.Trim())
            .ToList();

        var running = steps.Where(step => step.StartsWith("Mutation-test ", StringComparison.Ordinal)).ToList();
        var skipped = steps.Where(step => step.StartsWith("Skipped Mutation-test ", StringComparison.Ordinal)).ToList();

        Assert.True(running.Count == 1, $"the workflow names {running.Count} steps that run a shard, not one");
        Assert.True(skipped.Count == 1, $"the workflow names {skipped.Count} steps that report a shard skipped, not one");

        // Named after the step it stood in for, which is the tick a reader would otherwise read as a
        // shard that was gated.
        Assert.Contains(running[0], skipped[0], StringComparison.Ordinal);

        // And it names the dispatch's own list, which is what a reader has to compare against the matrix
        // to see what did not run.
        Assert.Contains("github.event.inputs.projects", skipped[0], StringComparison.Ordinal);
        Assert.Contains("Nothing was measured or gated", workflow, StringComparison.Ordinal);

        var membership = "contains(format(' {0} ', github.event.inputs.projects), format(' {0} ', matrix.project))";

        // Four: the job's name, its concurrency group, and the run and skip conditions.
        Assert.Equal(4, Regex.Matches(workflow, Regex.Escape(membership)).Count);

        // `\r?` before the end-of-line anchor: a checkout on a machine with core.autocrlf writes CRLF,
        // and `$` in .NET matches before the `\n` but after the `\r`, so the line would not match at all.
        var conditions = Regex.Matches(workflow, @"(?m)^        if: \$\{\{ (?<condition>.+?) \}\}\r?$")
            .Select(match => match.Groups["condition"].Value)
            .ToList();

        Assert.True(conditions.Count == 4, $"the four conditions this reads are not the four it found: {conditions.Count} conditioned steps");

        // The run is the dispatch's membership test and, on a pull request, the shard's own answer to
        // whether the change can reach it.
        Assert.Contains(
            conditions,
            condition => condition == "(github.event_name != 'pull_request' || steps.touched.outputs.run == '1') "
                + "&& (!github.event.inputs.projects || " + membership + ")");

        // The announcement is the negation of the run rather than a second decision: a shard that ran
        // and a shard announced as skipped have to be the same question asked twice.
        Assert.Contains(conditions, condition => condition == "github.event.inputs.projects && !" + membership);

        // A pull request decides per shard from that shard's own config, and a shard whose files it
        // does not touch says so in a step of its own - the same reason a dispatch's stub has one.
        Assert.Contains(conditions, condition => condition == "github.event_name == 'pull_request'");
        Assert.Contains(
            conditions,
            condition => condition == "github.event_name == 'pull_request' && steps.touched.outputs.run != '1'");
    }

    /// <summary>
    /// A test file that names a shard's class in a comment is not a file the shard's filter runs, and
    /// selecting it spends the shard's hours on a change that cannot move its survivors.
    /// </summary>
    /// <remarks>
    /// The content rule exists because one file can hold several classes - `McpPolicyToolTests` is
    /// declared in `McpToolTests.cs` - and matching the file name alone misses it. It was written as
    /// "the file's text contains the entry", which also matches every comment and every use of the
    /// class: this class names `PiiRedactor` twice in prose and declares only `MutationGateTests`, so a
    /// pull request that edits this file ran privacy's 192 mutants, and six other files mentioning it
    /// did the same. What does select a shard is a declaration - a type whose name contains the entry -
    /// because that is the class `dotnet test --filter FullyQualifiedName~X` would run.
    /// </remarks>
    [Fact]
    public void A_test_file_that_only_names_a_class_in_a_comment_does_not_select_its_shard()
    {
        // Comments only: the declarations in this file are MutationGateTests and its own helpers.
        var (comment, _, error) = RunWithInput(
            "tests/AIEnabledRma.Tests/MutationGateTests.cs\n", "bash", "scripts/mutation-touched.sh", "privacy");

        Assert.Equal(1, comment);
        Assert.Contains("no changed file matches", error, StringComparison.Ordinal);

        // And the file that declares the class still selects the shard it is a filter entry of.
        var (declares, output, _) = RunWithInput(
            "tests/AIEnabledRma.Tests/PiiRedactorTests.cs\n", "bash", "scripts/mutation-touched.sh", "privacy");

        Assert.Equal(0, declares);
        Assert.Contains("PiiRedactorTests.cs is a test class its filter runs", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// A type declared with the entry in its name, which is what a `FullyQualifiedName~` filter runs.
    /// </summary>
    private static bool Declares(string path, string entry) =>
        Regex.IsMatch(
            File.ReadAllText(path),
            $@"\b(class|record|struct|interface)\s+[A-Za-z0-9_]*{Regex.Escape(entry)}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The selector answers a third thing: 2, when the shard has no config, when the config names no
    /// `mutate` globs, or when no shard was named. Read as a two-way answer, that is a shard skipped
    /// with a green tick and a step claiming the change matches nothing - a claim the run never
    /// checked, about a config it could not read. It fails the step instead.
    /// </summary>
    /// <remarks>
    /// The three statuses are distinct for a reason: 0 is "this shard is in the change", 1 is "it is
    /// not", and only a run that can read the config can tell those apart. A shard whose globs have
    /// gone missing measures the whole project instead of a file, so the shard reporting green on a
    /// review would be a gate that measured something else.
    /// </remarks>
    [Fact]
    public void A_config_the_selector_cannot_read_fails_the_decision_rather_than_reading_as_untouched()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        var decide = Regex.Match(
            workflow,
            @"(?ms)^      - name: Decide .*?^        run: \|\r?\n(?<body>(?:^          .*\r?\n|^\r?\n)+)");

        Assert.True(decide.Success, "the Decide step is gone, so nothing selects a shard on a pull request");

        var body = decide.Groups["body"].Value;

        // The two answers the step can act on, and the read that gives it the selector's own status: a
        // pipeline tested by `if` answers for the pipeline, and a status taken after it that way is
        // the `if`'s, which is always 0.
        Assert.Contains("0) echo \"run=1\"", body, StringComparison.Ordinal);
        Assert.Contains("1) echo \"run=0\"", body, StringComparison.Ordinal);
        Assert.Contains("| bash ./scripts/mutation-touched.sh", body, StringComparison.Ordinal);
        Assert.Contains("|| status=$?", body, StringComparison.Ordinal);

        // And the third status fails the step. Without this branch 2 falls through to `run=0`, which is
        // the silent skip: the shard is not run, the job is green, and the step beside it says the
        // change matches no glob or test or gate file when what happened is that the config could not
        // be read.
        Assert.Contains("*)", body, StringComparison.Ordinal);
        Assert.Contains("exit \"$status\"", body, StringComparison.Ordinal);
        Assert.Contains("::error::", body, StringComparison.Ordinal);

        // The branch runs on the status, not on a message: the selector's own refusal is on stderr and
        // is what the annotation points at.
        var unknown = body.IndexOf("*)", StringComparison.Ordinal);
        var writesRunZero = body.IndexOf("run=0", StringComparison.Ordinal);

        Assert.True(writesRunZero < unknown, "a status the step has not classified writes run=0, which is the fold this test exists for");

        // And the status exists: a shard with no config is 2, with the line that names the file.
        var (exit, _, error) = RunWithInput("README.md\n", "bash", "scripts/mutation-touched.sh", "no-such-shard");

        Assert.Equal(2, exit);
        Assert.Contains("no config for no-such-shard", error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A survivor regression fails the pull request that caused it rather than the next nightly: a pull
    /// request runs the shards whose `mutate` globs its change can reach, and nothing else.
    /// </summary>
    /// <remarks>
    /// Which shards those are is read from each shard's own config, so the matrix stays the single list:
    /// the workflow names no shard, and a shard added to the matrix is a shard the selection knows about
    /// without a second copy to update. This runs the selector against every committed config with one
    /// path its globs do name and one they do not, rather than asserting that the globs look right - a
    /// selector that matched nothing would still pass a check on the config's text.
    /// </remarks>
    [Fact]
    public void A_pull_request_runs_the_shards_its_change_can_reach()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");

        // The base commit, not a branch name: a pull request checks out the merge commit, and the diff
        // has to be against the branch it is being merged into.
        Assert.Contains("pull_request:", workflow, StringComparison.Ordinal);
        Assert.Contains("scripts/mutation-touched.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("github.event.pull_request.base.sha", workflow, StringComparison.Ordinal);

        var configs = Directory.GetFiles(Path.Combine(RepositoryRoot().FullName, "mutation"), "stryker-*.json");

        Assert.NotEmpty(configs);

        foreach (var config in configs)
        {
            var project = Path.GetFileNameWithoutExtension(config)["stryker-".Length..];
            var globs = JsonDocument.Parse(File.ReadAllText(config)).RootElement
                .GetProperty("stryker-config").GetProperty("mutate").EnumerateArray()
                .Select(entry => entry.GetString()!)
                .ToList();

            foreach (var glob in globs)
            {
                var file = SourceFilesFor(glob).First();
                var changed = Path.GetRelativePath(RepositoryRoot().FullName, file).Replace('\\', '/');

                var (exit, output, error) = RunWithInput(changed + "\n", "bash", "scripts/mutation-touched.sh", project);

                Assert.True(exit == 0, $"{project} does not run on {changed}, which {glob} names: {output}{error}");
                Assert.Contains(glob, output, StringComparison.Ordinal);
                Assert.Empty(error);
            }

            // A document no shard mutates is not this shard's business, and a selector that ran every
            // shard on every pull request would be the nightly in review's time rather than a gate.
            var (untouched, _, _) = RunWithInput("README.md\n", "bash", "scripts/mutation-touched.sh", project);

            Assert.Equal(1, untouched);
        }

        // A path nothing in the change list provides is a selector with nothing to say, and silence
        // must not read as a shard that was gated.
        var (empty, _, emptyError) = RunWithInput(string.Empty, "bash", "scripts/mutation-touched.sh", "privacy");

        Assert.NotEqual(0, empty);
        Assert.Contains("no changed", emptyError, StringComparison.Ordinal);
    }

    /// <summary>
    /// A pull request that weakens or deletes a killing test creates a survivor exactly as editing the
    /// code does, so a change to the files a shard's filter runs selects that shard too.
    /// </summary>
    /// <remarks>
    /// Read from the same configs the run is: a `test-case-filter` entry is a substring of the test
    /// class's name, the way `dotnet test --filter FullyQualifiedName~X` reads it, so it selects every
    /// test file that is named after the class or holds it - `McpPolicyToolTests` is declared in
    /// `McpToolTests.cs`, and a rule that read only file names would miss the change it is there for.
    /// Each entry is run through the selector rather than its text being asserted, because a mapping
    /// that matched nothing would look exactly like a correct one.
    /// </remarks>
    [Fact]
    public void A_pull_request_that_changes_a_shards_tests_runs_that_shard()
    {
        var root = RepositoryRoot().FullName;
        var testFiles = Directory.GetFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories);
        var configs = Directory.GetFiles(Path.Combine(root, "mutation"), "stryker-*.json");

        Assert.NotEmpty(testFiles);
        Assert.NotEmpty(configs);

        foreach (var config in configs)
        {
            var project = Path.GetFileNameWithoutExtension(config)["stryker-".Length..];
            var filter = JsonDocument.Parse(File.ReadAllText(config)).RootElement
                .GetProperty("stryker-config").GetProperty("test-case-filter").GetString()!;

            var entries = filter.Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Contains('~', StringComparison.Ordinal)
                    ? entry[(entry.LastIndexOf('~') + 1)..]
                    : entry)
                .ToList();

            Assert.NotEmpty(entries);

            foreach (var entry in entries)
            {
                var file = testFiles.FirstOrDefault(candidate =>
                    Path.GetFileNameWithoutExtension(candidate).Contains(entry, StringComparison.OrdinalIgnoreCase)
                    || Declares(candidate, entry));

                Assert.True(
                    file is not null,
                    $"{project}'s filter names {entry}, and no test file's class name contains it");

                var changed = Path.GetRelativePath(root, file!).Replace('\\', '/');
                var (exit, output, error) = RunWithInput(
                    changed + "\n", "bash", "scripts/mutation-touched.sh", project);

                Assert.True(exit == 0, $"{project} does not run on {changed}, which its filter names: {output}{error}");
                Assert.Contains(changed, output, StringComparison.Ordinal);
            }
        }

        // And the other direction: a test file no filter names in either way is no shard's business. A
        // selector that ran every shard on every test change would be the nightly in review's time, not
        // a gate.
        var unrelated = "tests/AIEnabledRma.Tests/ArticleSanitizerTests.cs";

        foreach (var config in configs)
        {
            var project = Path.GetFileNameWithoutExtension(config)["stryker-".Length..];

            var (exit, _, _) = RunWithInput(unrelated + "\n", "bash", "scripts/mutation-touched.sh", project);

            Assert.Equal(1, exit);
        }
    }

    /// <summary>
    /// The gate's own machinery is a change no shard's `mutate` globs and no test file cover: the script
    /// that runs every shard, the budget every shard is compared with, and one shard's config. A pull
    /// request that changes them has to run what it changes, or the gate itself merges unchecked.
    /// </summary>
    /// <remarks>
    /// Every shard for the script and the budget, and the one shard whose config it is. A config edit is
    /// not every shard's business: seven other shards running for one glob edit would be the nightly in
    /// review's time, and the shard whose population the edit changes is the one that has to say whether
    /// the budget still holds.
    /// </remarks>
    [Fact]
    public void A_pull_request_that_changes_the_gate_runs_the_shards_it_affects()
    {
        var root = RepositoryRoot().FullName;
        var configs = Directory.GetFiles(Path.Combine(root, "mutation"), "stryker-*.json");

        Assert.NotEmpty(configs);

        var projects = configs
            .Select(config => Path.GetFileNameWithoutExtension(config)["stryker-".Length..])
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(projects.Count > 1, $"a one-shard matrix cannot tell a config's shard from the others: {projects.Count}");

        for (var index = 0; index < projects.Count; index++)
        {
            var project = projects[index];

            // The script that runs a shard, and the budget it is compared with, are every shard's
            // business: a change to either can move any shard's survivors.
            foreach (var shared in new[] { "scripts/mutation.sh", "mutation/baseline.json" })
            {
                var (exit, output, error) = RunWithInput(
                    shared + "\n", "bash", "scripts/mutation-touched.sh", project);

                Assert.True(exit == 0, $"{project} does not run on {shared}: {output}{error}");
                Assert.Contains(shared, output, StringComparison.Ordinal);
            }

            // Its own config runs it, and the next shard's config does not.
            var (ownExit, ownOutput, _) = RunWithInput(
                $"mutation/stryker-{project}.json\n", "bash", "scripts/mutation-touched.sh", project);

            Assert.True(ownExit == 0, $"{project} does not run on its own config: {ownOutput}");
            Assert.Contains($"mutation/stryker-{project}.json", ownOutput, StringComparison.Ordinal);

            var foreign = projects[(index + 1) % projects.Count];
            var (foreignExit, _, _) = RunWithInput(
                $"mutation/stryker-{foreign}.json\n", "bash", "scripts/mutation-touched.sh", project);

            Assert.Equal(1, foreignExit);
        }
    }

    /// <summary>
    /// Reports under a tree of their own, one per project, as a run's copies are laid out.
    /// </summary>
    private static string TreeWith(params (string Project, string Report)[] reports)
    {
        var tree = Path.Combine(Path.GetTempPath(), $"mutation-report-{Guid.NewGuid():N}");

        foreach (var (project, report) in reports)
        {
            var directory = Path.Combine(tree, "mutation-reports", project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "mutation-report.json"), report);
        }

        return tree;
    }

    /// <summary>
    /// A report with one mutant per status and a line of its own for each, laid out as
    /// <c>MUTATION_REPORTS</c> leaves it: the comparison between two runs is about mutants, so the
    /// keys have to stay still while the statuses change.
    /// </summary>
    private static string LineTree(string name, params string[] statuses)
    {
        var tree = Path.Combine(Path.GetTempPath(), $"mutation-compare-{name}-{Guid.NewGuid():N}");
        var directory = Path.Combine(tree, "privacy");
        Directory.CreateDirectory(directory);

        var mutants = statuses.Select((status, index) =>
            "{\"id\":\"" + (index + 1) + "\",\"mutatorName\":\"Equality\",\"replacement\":\"r" + index
            + "\",\"status\":\"" + status + "\",\"location\":{\"start\":{\"line\":" + (index + 1)
            + ",\"column\":1}}}");

        File.WriteAllText(
            Path.Combine(directory, "mutation-report.json"),
            "{\"schemaVersion\":\"1\",\"files\":{\"src/A.cs\":{\"mutants\":[" + string.Join(",", mutants) + "]}}}");

        return tree;
    }

    /// <summary>
    /// A Stryker-shaped report under a tree of its own, with one row per status, so the counting rules
    /// can be run against a report whose answer is known without a run of hours.
    /// </summary>
    private static string ReportTree(string project, IEnumerable<string> statuses)
    {
        var tree = Path.Combine(Path.GetTempPath(), $"mutation-report-{Guid.NewGuid():N}");
        var directory = Path.Combine(tree, "mutation-reports", project);
        Directory.CreateDirectory(directory);

        var mutants = statuses.Select(status =>
            "{\"id\":\"1\",\"mutatorName\":\"String\",\"replacement\":\"r\",\"status\":\"" + status + "\"}");

        File.WriteAllText(
            Path.Combine(directory, "mutation-report.json"),
            "{\"schemaVersion\":\"1\",\"files\":{\"src/A.cs\":{\"mutants\":[" + string.Join(",", mutants) + "]}}}");

        return tree;
    }

    private static (int ExitCode, string Output, string Error) RunWithInput(
        string input, string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = RepositoryRoot().FullName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{file} could not be started.");

        process.StandardInput.Write(input);
        process.StandardInput.Close();

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

    private static (int ExitCode, string Output, string Error) Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = RepositoryRoot().FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{file} could not be started.");

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

    /// <summary>
    /// The shards the mutation job declares. Read from the matrix rather than repeated here, so the
    /// assertion is between the workflow and the configs on disk rather than between two copies of a
    /// list.
    /// </summary>
    private static List<string> MatrixProjects(string workflow)
    {
        var match = Regex.Match(
            workflow,
            @"matrix:\s*\r?\n\s+project:\s*\[([^\]]*)\]",
            RegexOptions.CultureInvariant);

        Assert.True(match.Success, "the mutation job declares no project matrix");

        return match.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static DirectoryInfo RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!;
    }

    private static IEnumerable<string> RepositoryFiles(params string[] parts) =>
        Directory.EnumerateFiles(
            Path.Combine([RepositoryRoot().FullName, .. parts]),
            "*.cs",
            SearchOption.AllDirectories);

    /// <summary>
    /// Resolves a Stryker <c>mutate</c> glob such as <c>**/Rules/RmaPolicyEvaluator.cs</c> against the
    /// source tree. The globs are rooted with <c>**/</c> because Stryker resolves them from the test
    /// project, so only the tail after it identifies the file here.
    /// </summary>
    private static IEnumerable<string> SourceFilesFor(string glob)
    {
        var marker = glob.IndexOf("**/", StringComparison.Ordinal);
        var suffix = (marker < 0 ? glob : glob[(marker + 3)..]).Replace('/', Path.DirectorySeparatorChar);

        return RepositoryFiles("src")
            .Where(path => path.EndsWith(Path.DirectorySeparatorChar + suffix, StringComparison.Ordinal));
    }

    /// <summary>
    /// A shard's own test filter has to pass on the unmutated tree before any mutant runs. On
    /// 2026-12-13 a failing wall-clock test on a slow machine was counted as killing 149 mutants on
    /// the rag-retrieval shard, while the faster runner found 42 survivors.
    /// </summary>
    [Fact]
    public void Every_shard_runs_its_filter_on_unmutated_code_before_a_mutant()
    {
        var script = RepositoryText("scripts", "mutation.sh");

        var baseline = script.IndexOf(
            "dotnet test /src/tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --filter",
            StringComparison.Ordinal);
        var stryker = script.IndexOf("dotnet stryker -f /src/$config", StringComparison.Ordinal);

        Assert.True(baseline > 0, "mutation.sh does not run the shard filter on unmutated code");
        Assert.True(stryker > baseline, "the baseline run must come before Stryker applies the first mutant");
        Assert.Contains("baseline: running the shard filter on unmutated code before any mutant", script, StringComparison.Ordinal);
        Assert.Contains("Skipped:[[:space:]]+[1-9]", script, StringComparison.Ordinal);
        Assert.Contains("No test is available", script, StringComparison.Ordinal);
        Assert.Contains("test-case-filter", script, StringComparison.Ordinal);

        // Every shard's config has a filter to run; a shard without one cannot be baselined.
        foreach (var path in Directory.GetFiles(
            Path.Combine(RepositoryRoot().FullName, "mutation"), "stryker-*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var filter = document.RootElement
                .GetProperty("stryker-config")
                .GetProperty("test-case-filter")
                .GetString();

            Assert.False(string.IsNullOrWhiteSpace(filter), $"{Path.GetFileName(path)} has no test-case-filter");
        }
    }

    private static string RepositoryText(params string[] parts) =>
        File.ReadAllText(Path.Combine([RepositoryRoot().FullName, .. parts]));
}
