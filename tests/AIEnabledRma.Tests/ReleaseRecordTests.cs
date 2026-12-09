using System.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// A rollback puts images back rather than rebuilding source, so the record is the whole safety
/// story: the ids it names, the release it picks, and the cases it refuses. Those are decisions the
/// scripts make, so they run here. Only the containers are absent — a docker stub answers the two
/// calls <c>scripts/prod-release.sh</c> makes, and <c>true</c> or <c>false</c> answers the image
/// check <c>scripts/prod-rollback.sh</c> makes — which keeps the test about the scripts instead of
/// about a machine that happens to hold a production pack.
/// </summary>
public sealed class ReleaseRecordTests
{
    private const string Stub = """
        #!/usr/bin/env bash
        # Answers the calls scripts/prod-release.sh makes, for one fake container per service.
        set -euo pipefail
        last=""
        for argument in "$@"; do last=$argument; done

        case "${1:-}" in
            compose)
                # compose -f FILE --env-file FILE ps -q <service>
                echo "cid-$last"
                ;;
            inspect)
                # inspect --format <format> <container>
                format=$3
                service=${4#cid-}
                label=$(awk -v s="$service" '$1==s { print $2 }' "$STUB_LABELS")

                case $format in
                    *Config.Labels*) echo "$label" ;;
                    *Config.Image*) echo "app-$service:latest" ;;
                    *Image*) echo "sha256:$service-$label" ;;
                    *) echo "unexpected format: $format" >&2; exit 9 ;;
                esac
                ;;
            *)
                echo "unexpected command: $1" >&2
                exit 9
                ;;
        esac
        """;

    [Fact]
    public void The_record_a_release_writes_is_the_one_a_rollback_reads()
    {
        using var host = new ReleaseHost();

        var first = host.Record("1111111");
        Assert.True(first.ExitCode == 0, first.Error);
        Assert.Contains("recorded 1111111 in", first.Output);

        var second = host.Record("2222222");
        Assert.True(second.ExitCode == 0, second.Error);

        var lines = host.Lines();
        Assert.Equal(2, lines.Length);
        Assert.Contains("\t1111111\t", lines[0]);
        Assert.Contains("web=app-web:latest=sha256:web-1111111", lines[0]);
        Assert.Contains("mcp=app-mcp:latest=sha256:mcp-1111111", lines[0]);
        Assert.Contains("rag=app-rag:latest=sha256:rag-1111111", lines[0]);
        Assert.Contains("\t2222222\t", lines[1]);

        // What the release wrote, the rollback reads: the release before the running one, and the
        // image ids that release ran rather than the ones running now.
        var rollback = host.Rollback(dryRun: true);
        Assert.True(rollback.ExitCode == 0, rollback.Error);
        Assert.Contains("1111111 was the release before 2222222", rollback.Output);
        Assert.Contains("sha256:web-1111111", rollback.Output);
        Assert.DoesNotContain("sha256:web-2222222", rollback.Output);
        Assert.Contains("up -d --no-build", rollback.Output);

        // A dry run says what it would do and changes nothing, the record included.
        Assert.Equal(2, host.Lines().Length);
    }

    [Fact]
    public void A_pack_that_is_not_running_is_not_recorded()
    {
        using var host = new ReleaseHost();

        // `true` answers every docker call with success and no output, which is what a stopped
        // pack looks like to `compose ps -q`: no container id, so no release.
        var result = host.RunRelease(docker: "true");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("the pack is not running web", result.Error);
        Assert.False(File.Exists(host.RecordPath));
    }

    [Fact]
    public void A_pack_of_two_commits_is_not_recorded()
    {
        using var host = new ReleaseHost(new Dictionary<string, string>
        {
            ["web"] = "1111111",
            ["mcp"] = "2222222",
            ["rag"] = "1111111",
        });

        var result = host.RecordAsConfigured();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("mcp runs 2222222 and the rest of the pack runs 1111111", result.Error);
        Assert.False(File.Exists(host.RecordPath));
    }

    [Fact]
    public void An_image_with_no_commit_is_not_recorded()
    {
        using var host = new ReleaseHost(new Dictionary<string, string>
        {
            ["web"] = "unknown",
            ["mcp"] = "unknown",
            ["rag"] = "unknown",
        });

        var result = host.RecordAsConfigured();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("web carries no commit", result.Error);
        Assert.False(File.Exists(host.RecordPath));
    }

    [Fact]
    public void A_rollback_with_nothing_to_go_back_to_is_refused()
    {
        using var host = new ReleaseHost();
        host.Seed("2026-12-09T10:00:00Z\t1111111\tweb=app-web:latest=sha256:a mcp=app-mcp:latest=sha256:b rag=app-rag:latest=sha256:c");

        var result = host.Rollback(dryRun: true);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("holds 1 release(s)", result.Error);
        Assert.Contains("Nothing was changed", result.Error);
        Assert.Single(host.Lines());
    }

    [Fact]
    public void A_release_line_that_names_part_of_the_pack_is_refused()
    {
        using var host = new ReleaseHost();
        host.Seed(
            "2026-12-09T10:00:00Z\t1111111\tweb=app-web:latest=sha256:a mcp=app-mcp:latest=sha256:b",
            "2026-12-09T11:00:00Z\t2222222\tweb=app-web:latest=sha256:d mcp=app-mcp:latest=sha256:e rag=app-rag:latest=sha256:f");

        var result = host.Rollback(dryRun: true);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("does not name rag", result.Error);
        Assert.DoesNotContain("would run", result.Output);
    }

    [Fact]
    public void A_rollback_of_a_pruned_image_is_refused()
    {
        using var host = new ReleaseHost();
        host.Seed(
            "2026-12-09T10:00:00Z\t1111111\tweb=app-web:latest=sha256:a mcp=app-mcp:latest=sha256:b rag=app-rag:latest=sha256:c",
            "2026-12-09T11:00:00Z\t2222222\tweb=app-web:latest=sha256:d mcp=app-mcp:latest=sha256:e rag=app-rag:latest=sha256:f");

        // `false` is an image the host no longer has: a prune, or a hand-typed `rmi`.
        var result = host.Rollback(dryRun: true, docker: "false");

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("is not on this host", result.Error);
        Assert.Contains("Nothing was changed", result.Error);
        Assert.DoesNotContain("would run", result.Output);
    }

    [Fact]
    public void A_rollback_after_a_rollback_returns_to_the_release_it_left()
    {
        using var host = new ReleaseHost();

        // The third line is what a completed rollback appends: the release now live at the front,
        // and the one it left named in a marker. The marker is not an image, so the next rollback
        // has to read past it and put back the release the first one moved away from.
        host.Seed(
            "2026-12-09T10:00:00Z\t1111111\tweb=app-web:latest=sha256:a mcp=app-mcp:latest=sha256:b rag=app-rag:latest=sha256:c",
            "2026-12-09T11:00:00Z\t2222222\tweb=app-web:latest=sha256:d mcp=app-mcp:latest=sha256:e rag=app-rag:latest=sha256:f",
            "2026-12-09T12:00:00Z\t1111111\tweb=app-web:latest=sha256:a mcp=app-mcp:latest=sha256:b rag=app-rag:latest=sha256:c\trollback-of=2222222");

        var result = host.Rollback(dryRun: true);

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains("2222222 was the release before 1111111", result.Output);
        Assert.Contains("tag sha256:d app-web:latest", result.Output);
    }

    private sealed class ReleaseHost : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "rma-release-" + Guid.NewGuid().ToString("N"));

        private readonly string _labels;
        private readonly string _docker;

        public ReleaseHost(IReadOnlyDictionary<string, string>? labels = null)
        {
            Directory.CreateDirectory(_root);
            RecordPath = Path.Combine(_root, "releases.log");
            _labels = Path.Combine(_root, "labels");
            _docker = Path.Combine(_root, "docker");

            WriteLabels(labels ?? new Dictionary<string, string>
            {
                ["web"] = "1111111",
                ["mcp"] = "1111111",
                ["rag"] = "1111111",
            });

            File.WriteAllText(_docker, Stub.ReplaceLineEndings("\n"));
            Chmod(_docker);
        }

        public string RecordPath { get; }

        public string[] Lines() => File.Exists(RecordPath) ? File.ReadAllLines(RecordPath) : [];

        public void Seed(params string[] lines) =>
            File.WriteAllText(RecordPath, string.Concat(lines.Select(line => line + "\n")));

        public (int ExitCode, string Output, string Error) Record(string revision)
        {
            WriteLabels(new Dictionary<string, string>
            {
                ["web"] = revision,
                ["mcp"] = revision,
                ["rag"] = revision,
            });

            return RunRelease(docker: _docker);
        }

        public (int ExitCode, string Output, string Error) RunRelease(string docker) =>
            Run("scripts/prod-release.sh", docker, dryRun: false, ["record"]);

        public (int ExitCode, string Output, string Error) RecordAsConfigured() => RunRelease(_docker);

        public (int ExitCode, string Output, string Error) Rollback(bool dryRun, string? docker = null) =>
            Run("scripts/prod-rollback.sh", docker ?? "true", dryRun, []);

        private (int ExitCode, string Output, string Error) Run(
            string script, string docker, bool dryRun, string[] arguments)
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

            start.Environment["RMA_RELEASES_FILE"] = RecordPath;
            start.Environment["DOCKER"] = docker;
            start.Environment["DRY_RUN"] = dryRun ? "1" : "0";
            start.Environment["STUB_LABELS"] = _labels;

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("bash could not be started.");

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            return (process.ExitCode, output, error);
        }

        private void WriteLabels(IReadOnlyDictionary<string, string> labels) =>
            File.WriteAllText(_labels, string.Concat(labels.Select(pair => $"{pair.Key} {pair.Value}\n")));

        private static void Chmod(string path)
        {
            var start = new ProcessStartInfo("bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("chmod +x \"$1\"");
            start.ArgumentList.Add("bash");
            start.ArgumentList.Add(path);

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("bash could not be started.");

            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory is not a test result.
            }
        }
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
