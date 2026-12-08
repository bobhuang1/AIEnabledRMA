using System.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// The review sheet is the pre-deployment form of the loader's RequireReview check: it has to mark every
/// article whose bytes moved, every article with no line, and every line with no article, and its
/// <c>--write</c> has to produce a manifest the loader can parse.
/// </summary>
public sealed class CorpusReviewTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "corpus-review-" + Guid.NewGuid().ToString("N"));

    public CorpusReviewTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "power"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void The_review_sheet_marks_drift_and_write_regenerates_the_manifest()
    {
        Write("power/a.md", "Hold the power button for ten seconds.\n");
        Write("display/b.md", "Check the display cable.\n");
        Write("README.md", "This is the corpus readme, not an article.\n");

        var initial = Run("--write");
        Assert.Equal(0, initial.ExitCode);
        Assert.Contains("wrote 2 line(s)", initial.Output);

        var manifest = File.ReadAllText(Path.Combine(_root, "REVIEWED.sha256"));
        Assert.Contains("power/a.md", manifest);
        Assert.Contains("display/b.md", manifest);
        Assert.DoesNotContain("README.md", manifest);
        Assert.Matches(@"(?m)^[0-9a-f]{64}  display/b\.md$", manifest);
        Assert.Matches(@"(?m)^[0-9a-f]{64}  power/a\.md$", manifest);

        var clean = Run();
        Assert.Equal(0, clean.ExitCode);
        Assert.Contains("2 article(s): 2 ok, 0 changed, 0 new, 0 missing", clean.Output);
        Assert.Contains("every article matches the hash a reviewer recorded", clean.Output);

        Write("power/a.md", "Hold the power button for fifteen seconds.\n");
        Write("display/c.md", "Reseat the display connector.\n");
        File.Delete(Path.Combine(_root, "display", "b.md"));

        var drift = Run();
        Assert.Equal(1, drift.ExitCode);
        Assert.Contains("CHANGED    power/a.md", drift.Output);
        Assert.Contains("NEW        display/c.md", drift.Output);
        Assert.Contains("MISSING    display/b.md", drift.Output);
        Assert.Contains("1 changed, 1 new, 1 missing", drift.Output);
        Assert.Contains("re-read the marked articles", drift.Error);

        var rewritten = Run("--write");
        Assert.Equal(0, rewritten.ExitCode);
        Assert.Contains("REWRITTEN  power/a.md", rewritten.Output);
        Assert.Contains("ADDED      display/c.md", rewritten.Output);
        Assert.Contains("REMOVED    display/b.md", rewritten.Output);

        var after = File.ReadAllText(Path.Combine(_root, "REVIEWED.sha256"));
        Assert.Contains("power/a.md", after);
        Assert.Contains("display/c.md", after);
        Assert.DoesNotContain("display/b.md", after);
        Assert.Equal(2, after.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        Assert.Equal(0, Run().ExitCode);
    }

    [Fact]
    public void A_line_that_is_not_a_sha256_entry_is_reported_rather_than_ignored()
    {
        Write("power/a.md", "Hold the power button.\n");
        File.WriteAllText(
            Path.Combine(_root, "REVIEWED.sha256"),
            "not-a-hash  power/a.md\n");

        var report = Run();

        Assert.Equal(1, report.ExitCode);
        Assert.Contains("MALFORMED", report.Output);
        Assert.Contains("malformed manifest line(s)", report.Output);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private (int ExitCode, string Output, string Error) Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        start.ArgumentList.Add("scripts/corpus-review.sh");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["CORPUS_ROOT"] = _root;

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
