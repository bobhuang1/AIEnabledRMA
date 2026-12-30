using System.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// Repository and process helpers shared by MutationSelectorTests and MutationGateTests, so both
/// classes drive scripts/mutation-touched.sh the same way and there is one copy to keep true.
/// </summary>
internal static class MutationScript
{
    public static (int ExitCode, string Output, string Error) RunWithInput(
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

    public static DirectoryInfo RepositoryRoot()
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

    public static IEnumerable<string> RepositoryFiles(params string[] parts) =>
        Directory.EnumerateFiles(
            Path.Combine([RepositoryRoot().FullName, .. parts]),
            "*.cs",
            SearchOption.AllDirectories);

    /// <summary>
    /// Resolves a Stryker <c>mutate</c> glob such as <c>**/Rules/RmaPolicyEvaluator.cs</c> against the
    /// source tree. The globs are rooted with <c>**/</c> because Stryker resolves them from the test
    /// project, so only the tail after it identifies the file here.
    /// </summary>
    public static IEnumerable<string> SourceFilesFor(string glob)
    {
        var marker = glob.IndexOf("**/", StringComparison.Ordinal);
        var suffix = (marker < 0 ? glob : glob[(marker + 3)..]).Replace('/', Path.DirectorySeparatorChar);

        return RepositoryFiles("src")
            .Where(path => path.EndsWith(Path.DirectorySeparatorChar + suffix, StringComparison.Ordinal));
    }

    public static string RepositoryText(params string[] parts) =>
        File.ReadAllText(Path.Combine([RepositoryRoot().FullName, .. parts]));
}
