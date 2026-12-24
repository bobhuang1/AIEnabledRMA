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

    private static (int ExitCode, string Output, string Error) RunWithInput(
        string input, string file, params string[] arguments)
    {
        var start = StartInfo(file, arguments);
        start.RedirectStandardInput = true;

        using var process = System.Diagnostics.Process.Start(start)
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
