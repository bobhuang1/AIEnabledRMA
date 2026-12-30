using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The mutation gate's pull-request selector: which shards a change can reach, read from the
/// shard configs themselves rather than a second list. Split out of <see cref="MutationGateTests"/>
/// so the two classes run in parallel; every assertion here runs scripts/mutation-touched.sh.
/// </summary>
public sealed class MutationSelectorTests
{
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
