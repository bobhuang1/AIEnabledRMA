namespace AIEnabledRma.Tests;

/// <summary>
/// The extra local proofs stay safe without owner accounts: each uses its own throwaway project,
/// cleans up, and points at a fake endpoint instead of a real provider.
/// </summary>
public sealed class LocalRehearsalTests
{
    [Fact]
    public void The_local_drill_help_lists_the_drill_options()
    {
        var (exit, output, error) = TestRepo.RunScript("scripts/local-owner-drill.sh", ["--help"]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        foreach (var option in new[] { "--skip-pack", "--skip-restore", "--skip-corpus", "--skip-extra" })
        {
            Assert.Contains(option, output, StringComparison.Ordinal);
        }

        Assert.Contains("corpus signing", output, StringComparison.Ordinal);
        Assert.Contains("key-rotation", output, StringComparison.Ordinal);
        Assert.Contains("local registry", output, StringComparison.Ordinal);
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
            TestRepo.MakeExecutable(fakeDocker);

            var fakeBin = Path.Combine(directory.FullName, "bin");
            Directory.CreateDirectory(fakeBin);
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

            if (!OperatingSystem.IsWindows())
            {
                var fakeUname = Path.Combine(fakeBin, "uname");
                File.WriteAllText(fakeUname, "#!/usr/bin/env bash\necho MINGW64_NT-10.0\n");
                TestRepo.MakeExecutable(fakeUname);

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
                TestRepo.MakeExecutable(fakeCygpath);

                path = fakeBin.Replace('\\', '/') + Path.PathSeparator + path;
            }

            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
                ["PATH"] = path,
            };

            var (exit, output, error) = TestRepo.RunScript(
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
    public void The_extra_rehearsal_scripts_parse_and_share_the_rehearsal_library()
    {
        foreach (var script in new[]
                 {
                     "rehearsal-lib.sh",
                     "rehearse-key-rotation.sh",
                     "rehearse-local-registry.sh",
                     "rehearse-dataverse.sh",
                     "rehearse-stripe-api.sh",
                 })
        {
            var (exit, _, error) = TestRepo.RunScript("-n", [$"scripts/{script}"]);
            Assert.True(exit == 0, $"scripts/{script} has a shell syntax error: {error}");
            if (script != "rehearsal-lib.sh")
            {
                Assert.Contains("rehearsal-lib.sh", TestRepo.Script(script), StringComparison.Ordinal);
            }
        }
    }
}
