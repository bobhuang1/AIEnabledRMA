using System.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// Shared helpers for tests that read the repository or run its shell scripts. Every test process
/// starts in the same checkout and clears the same ambient settings, so the helpers live here once.
/// </summary>
internal static class TestRepo
{
    private static readonly string[] EnvironmentNamesToRemove =
    [
        "DOCKER", "DOCKER_LOG", "MSYS_NO_PATHCONV", "KEEP", "REGISTRY_PORT",
        "COMPOSE_FILE", "PROD_ENV_FILE",
        "RMA_EVAL_AI_BASE_URL", "RMA_EVAL_AI_MODEL", "RMA_EVAL_AI_API_KEY",
        "DATAVERSE_BASE_URL", "DATAVERSE_TENANT_ID", "DATAVERSE_CLIENT_ID", "DATAVERSE_CLIENT_SECRET",
        "DATAVERSE_AUTHORITY_BASE_URL", "DATAVERSE_AUTHORITY_HOST_ALLOWLIST", "DATAVERSE_ALLOW_LOCAL",
        "REGISTRY_HOST", "REGISTRY_USER", "REGISTRY_TOKEN", "REVIEWER",
        "RMA_ALERT_WEBHOOK_URL", "RMA_ALERT_ALLOW_LOOPBACK_HTTP", "GIT_REVISION", "STRIPE_WEBHOOK_SECRET",
        "RMA_GATE_SHARDS", "RMA_VERIFY_ALL_LOCK", "RMA_GATE_PROC_ROOT",
        "GITHUB_ACTIONS", "GITHUB_REPOSITORY", "GITHUB_SERVER_URL", "GITHUB_RUN_ID",
        "GITHUB_RUN_ATTEMPT", "GITHUB_EVENT_NAME", "GITHUB_REF",
    ];

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }

    public static string RepositoryPath(params string[] parts) =>
        Path.Combine([RepositoryRoot(), .. parts]);

    public static string RepositoryText(params string[] parts) =>
        File.ReadAllText(RepositoryPath(parts));

    public static string Script(string name) =>
        RepositoryText("scripts", name).ReplaceLineEndings("\n");

    public static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var child in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
        }
    }

    public static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    public static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public static void MakePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static (int ExitCode, string Output, string Error) RunCommand(
        string command,
        IEnumerable<string> arguments,
        string? workingDirectory = null) =>
        Run(command, arguments, workingDirectory, configure: null, standardInput: null);

    public static (int ExitCode, string Output, string Error) RunScript(
        string script,
        string[] arguments,
        Dictionary<string, string>? environment = null,
        string? standardInput = null,
        string? workingDirectory = null) =>
        Run(
            "bash",
            arguments.Prepend(script),
            workingDirectory,
            start =>
            {
                start.RedirectStandardInput = standardInput is not null;
                foreach (var name in EnvironmentNamesToRemove)
                {
                    start.Environment.Remove(name);
                }

                if (environment is not null)
                {
                    foreach (var (name, value) in environment)
                    {
                        start.Environment[name] = value;
                    }
                }
            },
            standardInput);

    private static (int ExitCode, string Output, string Error) Run(
        string command,
        IEnumerable<string> arguments,
        string? workingDirectory,
        Action<ProcessStartInfo>? configure,
        string? standardInput)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = workingDirectory ?? RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        configure?.Invoke(start);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{command} could not be started.");

        if (standardInput is not null)
        {
            process.StandardInput.Write(standardInput);
            process.StandardInput.Close();
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, error);
    }
}
