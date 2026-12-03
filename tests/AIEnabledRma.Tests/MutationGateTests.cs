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
        // away from reporting a number nobody verified.
        Assert.Contains("\"Survived\"", script, StringComparison.Ordinal);
        Assert.Contains("\"NoCoverage\"", script, StringComparison.Ordinal);

        // No report means the run proved nothing, and a gate that treats a missing report as zero
        // survivors is the exact failure this file exists to prevent.
        Assert.Contains("no JSON report for", script, StringComparison.Ordinal);
        Assert.Contains("covered no files, so nothing was mutated", script, StringComparison.Ordinal);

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
        Assert.Contains("mutants += 1", script, StringComparison.Ordinal);
        Assert.Contains("print(f\"{project}|{survived}|{killed}|{no_coverage}|{mutants}\")", script, StringComparison.Ordinal);
        Assert.Contains("budget_for", script, StringComparison.Ordinal);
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
    /// filtered suite at about 2.8 minutes each, so a run of it is hours of work and not a stall. Two
    /// hours would have cancelled it part way through, and the report of every project that had run
    /// would have gone with the temporary directory the script deletes.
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
            "actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02 # v4.6.2",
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
        var counting = script.IndexOf("python - \"$TREE\" \"$PROJECTS\"", StringComparison.Ordinal);

        Assert.True(copy > 0, "the script does not copy the reports out of the working tree");
        Assert.True(run > 0 && copy > run, "the copy has to follow the run that writes the report");
        Assert.True(counting > copy, "the copy has to happen before the counts are read from the tree");
    }

    /// <summary>
    /// The gate refuses a project with no budget, which is right — survivors compared with another
    /// project's number is not a pass. That refusal also refused the run which could produce the
    /// budget, so there is a mode that measures and compares nothing, and a dispatch input for it: the
    /// domain measurement is hours long and is started deliberately rather than by the clock.
    /// </summary>
    [Fact]
    public void A_project_with_no_budget_can_be_measured_without_being_called_a_pass()
    {
        var workflow = RepositoryText(".github", "workflows", "mutation.yml");
        var script = RepositoryText("scripts", "mutation.sh");

        // The dispatch that produces a measurement, and the one project it runs.
        Assert.Contains("measure:", workflow, StringComparison.Ordinal);
        Assert.Contains("MUTATION_MEASURE:", workflow, StringComparison.Ordinal);

        var measures = script.IndexOf("if [ \"$MEASURE\" = 0 ]", StringComparison.Ordinal);
        var refusesTotal = script.IndexOf("has no measured mutant total", StringComparison.Ordinal);
        var skipsComparison = script.IndexOf("[ \"$MEASURE\" = 0 ] || continue", StringComparison.Ordinal);
        var saysMeasured = script.IndexOf("measured, not compared", StringComparison.Ordinal);

        Assert.True(refusesTotal > 0, "the script no longer refuses a project with no budget");
        Assert.True(measures > 0 && refusesTotal > measures, "the budget refusal is not behind the measure check");
        Assert.True(skipsComparison > 0, "the comparison does not skip a project being measured");
        Assert.True(saysMeasured > skipsComparison, "the measure mode does not say it measured rather than passed");
    }

    /// <summary>
    /// The mutation work is split into shards, one per concern, and every file with statements the
    /// single config used to carry still belongs to exactly one of them. Two things follow from that: a mutant stops
    /// paying for the tests of a file it cannot reach — the measured filter was 92% six classes, of
    /// which the policy's own 25 tests were 0.1 s — and each shard can be measured and budgeted on its
    /// own, cheapest first. Splitting does not make a run cheap: every mutant still rebuilds the
    /// mutated assembly, so a shard is hours on the development VM too; what the split buys is a
    /// report that can be attributed to one concern and checked before it is written as a budget.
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

    private static string RepositoryText(params string[] parts) =>
        File.ReadAllText(Path.Combine([RepositoryRoot().FullName, .. parts]));
}
