using System.Text.Json;

namespace AIEnabledRma.Tests;

/// <summary>
/// The suite runs one test collection at a time, and that setting has to travel with the assembly.
/// </summary>
/// <remarks>
/// A review run on a 4 GB machine failed six tests with <c>Cannot allocate memory</c> and two more
/// with a pattern timeout while every collection ran at once on every core. Neither was a defect the
/// tests were written to catch: both were the machine running out of headroom, and the second is a
/// wall-clock budget a garbage-collection pause can spend. xUnit only reads the setting from a
/// <c>xunit.runner.json</c> beside the test assembly, so a pin in the repository is not a pin in the
/// run — the project item has to copy it. This test reads the copy that shipped, which means it fails
/// when the setting is dropped and when the copy is removed, the two ways a green local run could
/// stop meaning what a green CI run means.
/// </remarks>
public sealed class TestParallelismTests
{
    [Fact]
    public void The_test_assembly_ships_a_runner_configuration_that_serialises_collections()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "xunit.runner.json");

        Assert.True(
            File.Exists(path),
            $"{path} is missing. xUnit reads the setting from beside the test assembly, so the "
            + "project must copy xunit.runner.json to the output directory.");

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        Assert.True(
            document.RootElement.TryGetProperty("parallelizeTestCollections", out var parallelise),
            "xunit.runner.json does not set parallelizeTestCollections, and the default is one "
            + "collection per core.");

        Assert.Equal(JsonValueKind.False, parallelise.ValueKind);
    }
}
