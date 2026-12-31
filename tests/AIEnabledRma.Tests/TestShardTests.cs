using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The shard partition in scripts/test-shard.sh has to cover every test class exactly once, or a
/// class dropped from the filter would silently stop running while every shard stayed green.
/// </summary>
public sealed class TestShardTests
{
    private const string ScriptPath = "scripts/test-shard.sh";

    [Fact]
    public void Every_test_class_lands_in_exactly_one_shard_and_scale_is_excluded()
    {
        var input = string.Join(
            "\r\n",
            [
                "Test run for /build/AIEnabledRma.Tests.dll (.NETCoreApp,Version=v10.0)",
                "Microsoft (R) Test Execution Command Line Tool Version 18.0.0",
                "The following Tests are available:",
                "    AIEnabledRma.Tests.AlphaTests.One",
                "    AIEnabledRma.Tests.AlphaTests.Two",
                "    AIEnabledRma.Tests.AlphaTests.Three",
                "    AIEnabledRma.Tests.BetaTests.One",
                "    AIEnabledRma.Tests.GammaTests.One",
                "    AIEnabledRma.Tests.GammaTests.Two",
                "    AIEnabledRma.Tests.DeltaTests.One(x: \"a.b\")",
                "    AIEnabledRma.Tests.HybridScaleTests.Scale_runs_by_name",
                "",
            ]);

        var expected = new[]
        {
            "AIEnabledRma.Tests.AlphaTests",
            "AIEnabledRma.Tests.BetaTests",
            "AIEnabledRma.Tests.GammaTests",
            "AIEnabledRma.Tests.DeltaTests",
        };

        var found = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var shard = 1; shard <= 4; shard++)
        {
            var (exit, output, error) = RunWithInput(input, "bash", ScriptPath, shard.ToString(), "4");

            Assert.Equal(0, exit);
            Assert.DoesNotContain("no test classes", error, StringComparison.OrdinalIgnoreCase);

            var filter = output.Trim();

            Assert.NotEmpty(filter);
            Assert.DoesNotContain("HybridScaleTests", filter, StringComparison.Ordinal);
            Assert.DoesNotContain(" ", filter, StringComparison.Ordinal);

            foreach (var term in filter.Split('|'))
            {
                Assert.StartsWith("FullyQualifiedName~", term, StringComparison.Ordinal);

                var name = term["FullyQualifiedName~".Length..];

                Assert.True(
                    expected.Contains(name, StringComparer.Ordinal),
                    $"unexpected test class in shard {shard}: {name}");
                Assert.False(
                    found.ContainsKey(name),
                    $"{name} appears in both shard {found.GetValueOrDefault(name)} and shard {shard}");
                found[name] = shard;
            }
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_class_with_more_listed_tests_stays_together_on_one_shard()
    {
        var input = "    AIEnabledRma.Tests.BigTests.A\r\n    AIEnabledRma.Tests.BigTests.B\r\n" +
                    "    AIEnabledRma.Tests.BigTests.C\r\n    AIEnabledRma.Tests.SmallTests.A\r\n";

        var (exit, output, _) = RunWithInput(input, "bash", ScriptPath, "1", "2");

        Assert.Equal(0, exit);
        Assert.Contains("FullyQualifiedName~AIEnabledRma.Tests.BigTests", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_or_malformed_input_is_refused()
    {
        foreach (var (shard, count) in new[] { ("0", "4"), ("x", "4"), ("1", "0") })
        {
            var (exit, _, error) = RunWithInput("    AIEnabledRma.Tests.FooTests.A\n", "bash", ScriptPath, shard, count);

            Assert.Equal(2, exit);
            Assert.Contains("positive integers", error, StringComparison.Ordinal);
        }

        var (tooHighExit, _, tooHighError) = RunWithInput(
            "    AIEnabledRma.Tests.FooTests.A\n", "bash", ScriptPath, "5", "4");

        Assert.Equal(2, tooHighExit);
        Assert.Contains("greater than count", tooHighError, StringComparison.Ordinal);

        var (emptyExit, _, emptyError) = RunWithInput("", "bash", ScriptPath, "1", "4");

        Assert.Equal(2, emptyExit);
        Assert.Contains("no test names", emptyError, StringComparison.Ordinal);

        // A test name the script cannot parse is refused: skipping it would drop its class from
        // every shard while all shards stayed green.
        var (badExit, _, badError) = RunWithInput(
            "    AIEnabledRma.Tests.FooTests.A\n    AIEnabledRma.Tests..BrokenTests.A\n",
            "bash",
            ScriptPath,
            "1",
            "4");

        Assert.Equal(2, badExit);
        Assert.Contains("cannot parse test name", badError, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_list_file_is_refused()
    {
        var (exit, _, error) = Run("bash", ScriptPath, "1", "4", "does-not-exist-list-tests.log");

        Assert.Equal(2, exit);
        Assert.Contains("does not exist", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_test_class_has_a_measured_weight_and_no_row_is_stale()
    {
        var weightsPath = Path.Combine(RepositoryRoot(), "scripts", "test-shard-weights.tsv");
        var weights = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var raw in File.ReadAllLines(weightsPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, parts.Length);
            Assert.True(
                int.TryParse(parts[1], out var weight) && weight > 0,
                $"scripts/test-shard-weights.tsv has a bad weight row: {raw}");
            Assert.True(
                weights.TryAdd(parts[0], weight),
                $"scripts/test-shard-weights.tsv repeats {parts[0]}.");
        }

        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(
                     Path.Combine(RepositoryRoot(), "tests", "AIEnabledRma.Tests"), "*Tests.cs"))
        {
            foreach (Match match in Regex.Matches(
                         File.ReadAllText(file),
                         @"public\s+(?:sealed\s+|abstract\s+|static\s+|partial\s+)*class\s+([A-Za-z0-9_]+Tests)\b"))
            {
                classes.Add(match.Groups[1].Value);
            }
        }

        classes.Remove("HybridScaleTests");

        Assert.NotEmpty(classes);
        Assert.Equal(classes.Order(StringComparer.Ordinal), weights.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_generator_reads_milliseconds_seconds_and_minutes()
    {
        var directory = Directory.CreateTempSubdirectory("rma-measure-classes-");

        try
        {
            var log = Path.Combine(directory.FullName, "suite.log");
            File.WriteAllLines(log, new[]
            {
                "  Passed AIEnabledRma.Tests.TinyTests.A [< 1 ms]",
                "  Passed AIEnabledRma.Tests.TinyTests.B [12 ms]",
                "  Passed AIEnabledRma.Tests.SlowTests.A [2 s]",
                "  Passed AIEnabledRma.Tests.SlowTests.B [1 m 27 s]",
                "  Passed AIEnabledRma.Tests.HybridScaleTests.Scale [9 s]",
                "  Failed AIEnabledRma.Tests.SlowTests.C(x: \"a b\") [1 s]",
                "  Passed AIEnabledRma.Tests.OtherTests.Unexpected [2 m]",
            });

            var (exit, output, error) = Run("bash", "scripts/measure-test-classes.sh", Slash(log));

            Assert.True(exit == 0, error);
            var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith('#')).Select(line => line.Trim()).ToArray();
            Assert.Contains("TinyTests\t13", rows);
            Assert.Contains("SlowTests\t90000", rows);
            Assert.Contains("OtherTests\t120000", rows);
            Assert.DoesNotContain(rows, row => row.StartsWith("HybridScaleTests", StringComparison.Ordinal));

            // A duration the generator does not know must fail loudly, not turn into a wrong weight.
            File.WriteAllText(log, "  Passed AIEnabledRma.Tests.TinyTests.A [1 h]\n");
            var (badExit, _, badError) = Run("bash", "scripts/measure-test-classes.sh", Slash(log));
            Assert.Equal(2, badExit);
            Assert.Contains("cannot read duration", badError, StringComparison.Ordinal);

            // The committed header is exactly what the generator writes, including the source log
            // name, so the note in the file cannot drift from the code that produced it.
            var committedPath = Path.Combine(RepositoryRoot(), "scripts", "test-shard-weights.tsv");
            var committedHeader = File.ReadAllLines(committedPath)
                .TakeWhile(line => line.StartsWith('#'))
                .ToArray();
            Assert.NotEmpty(committedHeader);
            var sourceLine = Assert.Single(
                committedHeader, line => line.StartsWith("# Source: ", StringComparison.Ordinal));
            var sourceName = sourceLine["# Source: ".Length..].Split(' ')[0];
            Assert.EndsWith(".log", sourceName, StringComparison.Ordinal);
            var headerDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "header")).FullName;
            var headerLog = Path.Combine(headerDirectory, sourceName);
            File.WriteAllText(headerLog, "  Passed AIEnabledRma.Tests.TinyTests.A [1 ms]\n");
            var (headerExit, headerOutput, headerError) = Run("bash", "scripts/measure-test-classes.sh", Slash(headerLog));
            Assert.True(headerExit == 0, headerError);
            var generatedHeader = headerOutput.Split('\n')
                .TakeWhile(line => line.StartsWith('#'))
                .ToArray();
            Assert.Equal(committedHeader, generatedHeader);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Measured_weights_balance_by_cost_not_by_test_count()
    {
        var directory = Directory.CreateTempSubdirectory("rma-shard-weights-");

        try
        {
            var list = Path.Combine(directory.FullName, "list-tests.log");
            var rows = Enumerable.Range(1, 10).Select(index => $"    AIEnabledRma.Tests.BigTests.Test{index}")
                .Concat(new[]
                {
                    "    AIEnabledRma.Tests.SlowTests.Test1",
                    "    AIEnabledRma.Tests.SmallTests.Test1",
                    "    AIEnabledRma.Tests.SmallTests.Test2",
                });
            File.WriteAllLines(list, rows);

            var weights = Path.Combine(directory.FullName, "weights.tsv");
            File.WriteAllLines(weights, new[]
            {
                "# measured",
                "SlowTests\t1000",
                "BigTests\t100",
                "SmallTests\t50",
            });

            var (exit, first, error) = Run("bash", ScriptPath, "1", "2", Slash(list), Slash(weights));
            Assert.True(exit == 0, error);
            Assert.Equal("FullyQualifiedName~AIEnabledRma.Tests.SlowTests", first.Trim());

            var (secondExit, second, secondError) = Run("bash", ScriptPath, "2", "2", Slash(list), Slash(weights));
            Assert.True(secondExit == 0, secondError);
            Assert.Contains("FullyQualifiedName~AIEnabledRma.Tests.BigTests", second, StringComparison.Ordinal);
            Assert.Contains("FullyQualifiedName~AIEnabledRma.Tests.SmallTests", second, StringComparison.Ordinal);
            Assert.DoesNotContain("SlowTests", second, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_missing_or_malformed_weights_file_is_refused()
    {
        var directory = Directory.CreateTempSubdirectory("rma-shard-weights-bad-");

        try
        {
            var list = Path.Combine(directory.FullName, "list-tests.log");
            File.WriteAllText(list, "    AIEnabledRma.Tests.FooTests.A\n");
            var bad = Path.Combine(directory.FullName, "bad.tsv");
            File.WriteAllText(bad, "FooTests not-a-number\n");

            var (missingExit, _, missingError) = Run(
                "bash", ScriptPath, "1", "2", Slash(list), Slash(Path.Combine(directory.FullName, "missing.tsv")));
            Assert.Equal(2, missingExit);
            Assert.Contains("does not exist", missingError, StringComparison.Ordinal);

            var (badExit, _, badError) = Run("bash", ScriptPath, "1", "2", Slash(list), Slash(bad));
            Assert.Equal(2, badExit);
            Assert.Contains("cannot parse weight row", badError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Slash(string path) => path.Replace('\\', '/');

    private static (int ExitCode, string Output, string Error) RunWithInput(
        string input, string file, params string[] arguments)
    {
        var start = StartInfo(file, arguments);
        start.RedirectStandardInput = true;

        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException($"{file} could not be started.");

        try
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The script refused the arguments before it read any input, so the pipe is already
            // closed. The exit code and the error message are what these tests assert.
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

    private static (int ExitCode, string Output, string Error) Run(string file, params string[] arguments)
    {
        var start = StartInfo(file, arguments);

        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException($"{file} could not be started.");

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }

    private static System.Diagnostics.ProcessStartInfo StartInfo(string file, string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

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
