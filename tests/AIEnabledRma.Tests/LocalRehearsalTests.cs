using System.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// The extra local proofs stay safe without owner accounts: each uses its own throwaway project,
/// cleans up, and points at a fake endpoint instead of a real provider.
/// </summary>
public sealed class LocalRehearsalTests
{
    [Fact]
    public void The_local_drill_includes_corpus_signing_and_can_skip_it()
    {
        var script = Script("local-owner-drill.sh");

        Assert.Contains("scripts/corpus-sign.sh", script, StringComparison.Ordinal);
        Assert.Contains("--skip-corpus", script, StringComparison.Ordinal);
        Assert.Contains("CORPUS_PROJECT=", script, StringComparison.Ordinal);
        Assert.Contains("cp -R \"$REPO_ROOT/knowledge-base\"", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/corpus-review.sh", script, StringComparison.Ordinal);
        Assert.Contains("--apply", script, StringComparison.Ordinal);
        Assert.Contains("trap cleanup EXIT", script, StringComparison.Ordinal);
        Assert.Contains("down -v --remove-orphans", script, StringComparison.Ordinal);
        Assert.Contains("cleanup_corpus\nfi", script, StringComparison.Ordinal);
        Assert.True(
            script.IndexOf("cleanup_corpus\nfi", StringComparison.Ordinal)
                < script.IndexOf("== local owner drill: key rotation rehearsal", StringComparison.Ordinal),
            "the temporary corpus project must release its fixed network before key rotation starts");

        var (exit, output, error) = Run("scripts/local-owner-drill.sh", ["--help"]);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains("--skip-corpus", output, StringComparison.Ordinal);
        Assert.Contains("corpus signing", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_corpus_sign_helper_converts_paths_and_disables_pathconv_on_git_bash()
    {
        var directory = Directory.CreateTempSubdirectory("rma-corpus-windows-");

        try
        {
            var corpus = Path.Combine(directory.FullName, "corpus");
            Directory.CreateDirectory(corpus);
            File.WriteAllText(
                Path.Combine(corpus, "kb-0001-local.md"),
                string.Join('\n',
                [
                    "---",
                    "id: kb-0001",
                    "title: Local drill article",
                    "category: local",
                    "owner: docs-team",
                    "reviewed_by: docs-team",
                    "reviewed_at: 2026-09-29",
                    "next_review: 2027-09-29",
                    "product_scope: [\"*\"]",
                    "keywords: [local]",
                    "related: []",
                    "---",
                    string.Empty,
                    "# Local drill article",
                    string.Empty,
                    "Body.",
                    string.Empty,
                ]));

            var envFile = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(envFile, "POSTGRES_USER=rma_app\n");
            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\n"
                + "printf 'MSYS_NO_PATHCONV=%s\\n' \"${MSYS_NO_PATHCONV:-}\" >> \"$DOCKER_LOG\"\n"
                + "printf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\n"
                + "exit 0\n");
            MakeExecutable(fakeDocker);

            var fakeBin = Path.Combine(directory.FullName, "bin");
            Directory.CreateDirectory(fakeBin);
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

            if (!OperatingSystem.IsWindows())
            {
                var fakeUname = Path.Combine(fakeBin, "uname");
                File.WriteAllText(fakeUname, "#!/usr/bin/env bash\necho MINGW64_NT-10.0\n");
                MakeExecutable(fakeUname);

                var fakeCygpath = Path.Combine(fakeBin, "cygpath");
                File.WriteAllText(
                    fakeCygpath,
                    "#!/usr/bin/env bash\n"
                    + "case \"$1\" in\n"
                    + "  -m|-w)\n"
                    + "    p=\"$2\"\n"
                    + "    case \"$p\" in\n"
                    + "      C:*) printf '%s\\n' \"$p\" ;;\n"
                    + "      *) printf 'C:/fake%s\\n' \"$p\" ;;\n"
                    + "    esac ;;\n"
                    + "  *) printf '%s\\n' \"$2\" ;;\n"
                    + "esac\n");
                MakeExecutable(fakeCygpath);

                path = fakeBin.Replace('\\', '/') + Path.PathSeparator + path;
            }

            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
                ["PATH"] = path,
            };

            var (exit, output, error) = Run(
                "scripts/corpus-sign.sh",
                [
                    "--by", "Local Drill Reviewer",
                    "--env-file", envFile.Replace('\\', '/'),
                    "--path", corpus.Replace('\\', '/'),
                    "--apply",
                ],
                env);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("Signed 1 article(s) under 'Local Drill Reviewer'", output, StringComparison.Ordinal);

            var lines = File.ReadAllLines(logFile);
            Assert.Equal("MSYS_NO_PATHCONV=1", lines[0]);
            var arguments = lines.Skip(1).ToArray();
            if (!OperatingSystem.IsWindows())
            {
                var envIndex = Array.IndexOf(arguments, "--env-file");
                Assert.True(envIndex >= 0);
                Assert.StartsWith("C:/fake", arguments[envIndex + 1], StringComparison.Ordinal);
            }

            var volumeIndex = Array.IndexOf(arguments, "-v");
            Assert.True(volumeIndex >= 0);
            var bind = arguments[volumeIndex + 1];
            Assert.StartsWith("C:", bind, StringComparison.Ordinal);
            Assert.EndsWith(":/corpus", bind, StringComparison.Ordinal);
            Assert.Contains("--no-deps", arguments, StringComparer.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_extra_local_rehearsals_use_throwaway_projects_and_fake_endpoints()
    {
        var registry = Script("rehearse-local-registry.sh");
        Assert.Contains("registry@sha256:", registry, StringComparison.Ordinal);
        Assert.Contains("scripts/push-images.sh", registry, StringComparison.Ordinal);
        Assert.Contains("deploy/compose.registry.yml", registry, StringComparison.Ordinal);
        Assert.Contains("REGISTRY_PORT", registry, StringComparison.Ordinal);
        Assert.Contains(" --profile ops pull web mcp rag migrate", registry, StringComparison.Ordinal);
        Assert.Contains("for name in web mcp rag dbadmin; do", registry, StringComparison.Ordinal);
        Assert.Contains("trap cleanup EXIT", registry, StringComparison.Ordinal);
        Assert.Contains("down -v --remove-orphans", registry, StringComparison.Ordinal);
        Assert.Contains("all local registry rehearsal checks passed", registry, StringComparison.Ordinal);

        var dataverse = Script("rehearse-dataverse.sh");
        Assert.Contains("PROJECT=rma-dataverse-rehearsal", dataverse, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_ALLOW_LOCAL=true", dataverse, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_AUTHORITY_BASE_URL=http://fake-dataverse:8080", dataverse, StringComparison.Ordinal);
        Assert.Contains("oauth2/v2.0/token", dataverse, StringComparison.Ordinal);
        Assert.Contains("kb-cases --dataverse --report", dataverse, StringComparison.Ordinal);
        Assert.Contains("ASPNETCORE_ENVIRONMENT=Development", dataverse, StringComparison.Ordinal);
        Assert.Contains("trap cleanup EXIT", dataverse, StringComparison.Ordinal);
        Assert.Contains("down -v --remove-orphans", dataverse, StringComparison.Ordinal);
        Assert.Contains("all fake Dataverse rehearsal checks passed", dataverse, StringComparison.Ordinal);

        var stripe = Script("rehearse-stripe-api.sh");
        Assert.Contains("PROJECT=rma-stripe-api-rehearsal", stripe, StringComparison.Ordinal);
        Assert.Contains("STRIPE_API_BASE_URL=http://fake-stripe:8080/", stripe, StringComparison.Ordinal);
        Assert.Contains("pi_rehearsal_captured", stripe, StringComparison.Ordinal);
        Assert.Contains("pi_rehearsal_authorized", stripe, StringComparison.Ordinal);
        Assert.Contains("reconcile-payments --older-than 1 --take 10", stripe, StringComparison.Ordinal);
        Assert.Contains("audit-payments --take 10", stripe, StringComparison.Ordinal);
        Assert.Contains("provider only", stripe, StringComparison.Ordinal);
        Assert.Contains("RMA-2026-00101", stripe, StringComparison.Ordinal);
        Assert.Contains("payment-mismatch", stripe, StringComparison.Ordinal);
        Assert.Contains("trap cleanup EXIT", stripe, StringComparison.Ordinal);
        Assert.Contains("down -v --remove-orphans", stripe, StringComparison.Ordinal);
        Assert.Contains("all fake Stripe API rehearsal checks passed", stripe, StringComparison.Ordinal);

        var compose = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker-compose.prod.yml"))
            .ReplaceLineEndings("\n");
        var stripeBaseUrl = "Payments__Stripe__BaseUrl: ${STRIPE_API_BASE_URL:-https://api.stripe.com/}";
        Assert.True(
            compose.Split(stripeBaseUrl).Length - 1 >= 3,
            "web, migrate and reconcile-payments must all pass the Stripe base URL override");
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string Script(string name) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", name)).ReplaceLineEndings("\n");

    private static (int ExitCode, string Output, string Error) Run(
        string script,
        string[] arguments,
        Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        start.ArgumentList.Add(script);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var name in new[]
                 {
                     "DOCKER", "DOCKER_LOG", "MSYS_NO_PATHCONV", "DBADMIN_CMD",
                     "COMPOSE_FILE", "PROD_ENV_FILE", "KEEP", "REGISTRY_PORT",
                 })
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
