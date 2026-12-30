using System.Diagnostics;
using System.Text.Json;

namespace AIEnabledRma.Tests;

/// <summary>
/// Backup failure and freshness alerts: the backup unit fails visibly, a daily check catches a
/// destination that stopped receiving new dumps, and both reach the operator's Alertmanager
/// webhook through the same receiver the Prometheus alerts use.
/// </summary>
public sealed class BackupAlertTests
{
    [Fact]
    public void The_backup_and_freshness_units_alert_on_failure()
    {
        var backup = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-backup.service"));
        var freshness = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-backup-freshness.service"));
        var reconcile = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-reconcile.service"));
        var timer = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-backup-freshness.timer"));
        var template = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-alert@.service"));

        Assert.Contains("OnFailure=rma-alert@%n.service", backup, StringComparison.Ordinal);

        Assert.Contains("OnFailure=rma-alert@%n.service", freshness, StringComparison.Ordinal);

        // The reconciliation sweep is scheduled too. A failed sweep is an unanswered payment
        // provider, and it must reach the same receiver instead of only the journal.
        Assert.Contains("OnFailure=rma-alert@%n.service", reconcile, StringComparison.Ordinal);
        Assert.Contains("Type=oneshot", freshness, StringComparison.Ordinal);
        Assert.Contains("EnvironmentFile=/srv/aienabledrma/prod.env", freshness, StringComparison.Ordinal);
        Assert.Contains("scripts/backup-freshness.sh", freshness, StringComparison.Ordinal);
        Assert.Contains("User=rma", freshness, StringComparison.Ordinal);
        Assert.Contains("Group=docker", freshness, StringComparison.Ordinal);

        Assert.Contains("OnCalendar=*-*-* 05:20:00", timer, StringComparison.Ordinal);
        Assert.Contains("Persistent=true", timer, StringComparison.Ordinal);
        Assert.Contains("WantedBy=timers.target", timer, StringComparison.Ordinal);

        Assert.Contains("EnvironmentFile=-/etc/aienabledrma/alert.env", template, StringComparison.Ordinal);
        Assert.Contains("scripts/alert-webhook.sh %i", template, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_backup_sends_an_alertmanager_shaped_alert_to_the_receiver()
    {
        await using var receiver = new TestHttpServer(_ => TestHttpResponse.Text("ok", 200));

        var (exit, output, error) = RunBash(
            RepositoryRoot(),
            new Dictionary<string, string>
            {
                ["RMA_ALERT_WEBHOOK_URL"] = receiver.Url + "/rma",
                ["RMA_ALERT_ALLOW_LOOPBACK_HTTP"] = "1",
                ["HOSTNAME"] = "rma-trial-host",
            },
            "scripts/alert-webhook.sh",
            "rma-backup.service");

        Assert.Equal(0, exit);
        Assert.Contains("sent RmaBackupFailed", output, StringComparison.Ordinal);
        Assert.Equal(string.Empty, error);

        var request = Assert.Single(receiver.Requests);
        Assert.Equal("/rma", request.Path);

        using var json = JsonDocument.Parse(request.Body);
        var root = json.RootElement;

        Assert.Equal("firing", root.GetProperty("status").GetString());
        Assert.Equal("RmaBackupFailed", root.GetProperty("commonLabels").GetProperty("alertname").GetString());
        Assert.Equal("critical", root.GetProperty("commonLabels").GetProperty("severity").GetString());

        var alert = Assert.Single(root.GetProperty("alerts").EnumerateArray());
        Assert.Equal("rma-backup.service", alert.GetProperty("labels").GetProperty("service").GetString());
        Assert.Contains("rma-trial-host", alert.GetProperty("annotations").GetProperty("summary").GetString(), StringComparison.Ordinal);
        Assert.Contains("docs/operations.md", alert.GetProperty("annotations").GetProperty("description").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_alert_receiver_must_be_a_real_https_url()
    {
        var (emptyExit, _, emptyError) = RunBash(
            RepositoryRoot(),
            new Dictionary<string, string> { ["RMA_ALERT_WEBHOOK_URL"] = string.Empty },
            "scripts/alert-webhook.sh",
            "rma-backup.service");

        Assert.NotEqual(0, emptyExit);
        Assert.Contains("RMA_ALERT_WEBHOOK_URL is not set", emptyError, StringComparison.Ordinal);

        var (exampleExit, _, exampleError) = RunBash(
            RepositoryRoot(),
            new Dictionary<string, string> { ["RMA_ALERT_WEBHOOK_URL"] = "https://alerts.example.com/rma" },
            "scripts/alert-webhook.sh",
            "rma-backup.service");

        Assert.NotEqual(0, exampleExit);
        Assert.Contains("published example host", exampleError, StringComparison.Ordinal);

        // A plain http receiver is refused unless it is the tests' own loopback receiver, which
        // sets the flag: a host value must be https.
        var (loopbackExit, _, loopbackError) = RunBash(
            RepositoryRoot(),
            new Dictionary<string, string> { ["RMA_ALERT_WEBHOOK_URL"] = "http://127.0.0.1:9/rma" },
            "scripts/alert-webhook.sh",
            "rma-backup.service");

        Assert.NotEqual(0, loopbackExit);
        Assert.Contains("must start with https://", loopbackError, StringComparison.Ordinal);

        var (flaggedExit, _, flaggedError) = RunBash(
            RepositoryRoot(),
            new Dictionary<string, string>
            {
                ["RMA_ALERT_WEBHOOK_URL"] = "http://127.0.0.1:9/rma",
                ["RMA_ALERT_ALLOW_LOOPBACK_HTTP"] = "1",
            },
            "scripts/alert-webhook.sh",
            "rma-backup.service");

        Assert.NotEqual(0, flaggedExit);
        Assert.DoesNotContain("must start with https://", flaggedError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rma-20261216T012000Z.dump.enc", 0, "within")]
    [InlineData("rma-20261214T012000Z.dump.enc", 1, "over the 26-hour limit")]
    [InlineData("", 1, "no encrypted backup")]
    public void The_freshness_check_passes_a_recent_object_and_fails_a_stale_one(
        string objectName,
        int expectedExit,
        string expectedMessage)
    {
        var directory = Directory.CreateTempSubdirectory("rma-backup-freshness-");

        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "scripts"));

            File.Copy(
                Path.Combine(RepositoryRoot(), "scripts", "backup-freshness.sh"),
                Path.Combine(directory.FullName, "scripts", "backup-freshness.sh"));

            var fakeBackup = string.IsNullOrEmpty(objectName)
                ? "#!/usr/bin/env bash\nexit 0\n"
                : $"#!/usr/bin/env bash\nprintf '%s\\n' '{objectName}'\n";

            File.WriteAllText(Path.Combine(directory.FullName, "scripts", "backup.sh"), fakeBackup);

            var (exit, output, error) = RunBash(
                directory.FullName,
                new Dictionary<string, string>
                {
                    ["BACKUP_FRESHNESS_NOW_EPOCH"] = "1797408000", // 2026-12-16T05:20:00Z
                    ["BACKUP_MAX_AGE_HOURS"] = "26",
                },
                "scripts/backup-freshness.sh");

            Assert.Equal(expectedExit, exit);
            Assert.Contains(expectedMessage, output + error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_disk_space_and_retention_units_alert_on_failure_and_never_prune()
    {
        var retentionService = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-retention-check.service"));
        var retentionTimer = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-retention-check.timer"));
        var diskService = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-disk-space.service"));
        var diskTimer = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "rma-disk-space.timer"));

        Assert.Contains("OnFailure=rma-alert@%n.service", retentionService, StringComparison.Ordinal);
        Assert.Contains("scripts/retention-window-check.sh", retentionService, StringComparison.Ordinal);
        Assert.Contains("Type=oneshot", retentionService, StringComparison.Ordinal);
        Assert.Contains("OnCalendar=*-*-* 05:47:00", retentionTimer, StringComparison.Ordinal);
        Assert.Contains("Persistent=true", retentionTimer, StringComparison.Ordinal);
        Assert.Contains("WantedBy=timers.target", retentionTimer, StringComparison.Ordinal);

        Assert.Contains("OnFailure=rma-alert@%n.service", diskService, StringComparison.Ordinal);
        Assert.Contains("scripts/disk-space-check.sh", diskService, StringComparison.Ordinal);
        Assert.Contains("EnvironmentFile=/srv/aienabledrma/prod.env", diskService, StringComparison.Ordinal);
        Assert.Contains("OnCalendar=*-*-* 05:37:00", diskTimer, StringComparison.Ordinal);
        Assert.Contains("Persistent=true", diskTimer, StringComparison.Ordinal);

        // The timer's script must ask the read-only question: the delete stays with the operator.
        var script = TestRepo.Script("retention-window-check.sh");
        Assert.Contains("run --rm migrate prune --check", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "no audit table holds rows past its retention window")]
    [InlineData(3, "rows are past their retention window")]
    [InlineData(1, "the check could not run")]
    public void The_retention_check_runs_prune_check_and_fails_when_rows_are_past_the_window(
        int dockerExit,
        string expectedMessage)
    {
        var directory = Directory.CreateTempSubdirectory("rma-retention-check-");

        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(directory.FullName, "scripts"));
            File.Copy(
                Path.Combine(RepositoryRoot(), "scripts", "retention-window-check.sh"),
                Path.Combine(scripts.FullName, "retention-window-check.sh"));
            File.WriteAllText(Path.Combine(directory.FullName, "prod.env"), "POSTGRES_USER=rma_app\n");

            var bin = Directory.CreateDirectory(Path.Combine(directory.FullName, "bin"));
            var arguments = Path.Combine(directory.FullName, "docker-args.log");
            var fakeDocker = Path.Combine(bin.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\n"
                + "printf '%s\\n' \"$@\" >> \"$DOCKER_ARGS_LOG\"\n"
                + "if [ \"${FAKE_DOCKER_EXIT:-0}\" = 0 ]; then\n"
                + "  printf 'Retention (dry run): nothing is deleted until you re-run with --apply.\\n'\n"
                + "  printf '  total: 0 row(s) would be deleted.\\n'\n"
                + "else\n"
                + "  printf 'Retention (dry run): nothing is deleted until you re-run with --apply.\\n'\n"
                + "  printf '  total: 2 row(s) would be deleted.\\n'\n"
                + "fi\n"
                + "exit \"${FAKE_DOCKER_EXIT:-0}\"\n");
            TestRepo.MakeExecutable(fakeDocker);

            var environment = new Dictionary<string, string>
            {
                ["PATH"] = bin.FullName.Replace('\\', '/') + ":" + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
                ["DOCKER_ARGS_LOG"] = arguments.Replace('\\', '/'),
                ["FAKE_DOCKER_EXIT"] = dockerExit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };

            var (exit, output, error) = RunBash(directory.FullName, environment, "scripts/retention-window-check.sh");

            Assert.Equal(dockerExit, exit);
            Assert.Contains(expectedMessage, output + error, StringComparison.OrdinalIgnoreCase);

            var called = File.ReadAllLines(arguments);
            Assert.Contains("--profile", called);
            Assert.Contains("ops", called);
            Assert.Contains("run", called);
            Assert.Contains("migrate", called);
            Assert.Contains("prune", called);
            Assert.Contains("--check", called);
            Assert.DoesNotContain("--apply", called);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_disk_space_check_fails_when_a_filesystem_is_near_full_or_unreadable()
    {
        var directory = Directory.CreateTempSubdirectory("rma-disk-space-");

        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(directory.FullName, "scripts"));
            File.Copy(
                Path.Combine(RepositoryRoot(), "scripts", "disk-space-check.sh"),
                Path.Combine(scripts.FullName, "disk-space-check.sh"));
            Directory.CreateDirectory(Path.Combine(directory.FullName, "data"));

            var bin = Directory.CreateDirectory(Path.Combine(directory.FullName, "bin"));
            var fakeDf = Path.Combine(bin.FullName, "df");
            File.WriteAllText(
                fakeDf,
                "#!/usr/bin/env bash\n"
                + "if [ \"${FAKE_DF_FAIL:-0}\" = 1 ]; then exit 1; fi\n"
                + "printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\\n'\n"
                + "printf 'fakefs 100000 90000 10000 %s%% /mnt/fake\\n' \"${FAKE_DF_USED:-50}\"\n");
            TestRepo.MakeExecutable(fakeDf);

            var path = bin.FullName.Replace('\\', '/') + ":" + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
            var data = Path.Combine(directory.FullName, "data").Replace('\\', '/');

            Dictionary<string, string> Env(string used, string extraPath = "") => new()
            {
                ["PATH"] = path,
                ["RMA_DISK_PATHS"] = extraPath.Length > 0 ? extraPath : data,
                ["RMA_DISK_MIN_FREE_PERCENT"] = "10",
                ["FAKE_DF_USED"] = used,
            };

            var ok = RunBash(directory.FullName, Env("45"), "scripts/disk-space-check.sh");
            Assert.Equal(0, ok.ExitCode);
            Assert.Contains("within the 90% limit", ok.Output, StringComparison.Ordinal);

            var full = RunBash(directory.FullName, Env("95"), "scripts/disk-space-check.sh");
            Assert.Equal(1, full.ExitCode);
            Assert.Contains("under the 10% limit", full.Error, StringComparison.Ordinal);

            var missing = RunBash(
                directory.FullName,
                Env("45", Path.Combine(directory.FullName, "not-there").Replace('\\', '/')),
                "scripts/disk-space-check.sh");
            Assert.Equal(1, missing.ExitCode);
            Assert.Contains("does not exist", missing.Error, StringComparison.Ordinal);

            var unreadable = RunBash(
                directory.FullName,
                new Dictionary<string, string>
                {
                    ["PATH"] = path,
                    ["RMA_DISK_PATHS"] = data,
                    ["FAKE_DF_FAIL"] = "1",
                },
                "scripts/disk-space-check.sh");
            Assert.Equal(1, unreadable.ExitCode);
            Assert.Contains("could not read", unreadable.Error, StringComparison.Ordinal);

            var badLimit = RunBash(
                directory.FullName,
                new Dictionary<string, string>
                {
                    ["PATH"] = path,
                    ["RMA_DISK_PATHS"] = data,
                    ["RMA_DISK_MIN_FREE_PERCENT"] = "0",
                },
                "scripts/disk-space-check.sh");
            Assert.Equal(2, badLimit.ExitCode);
            Assert.Contains("between 1 and 99", badLimit.Error, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static (int ExitCode, string Output, string Error) RunBash(
        string workingDirectory,
        Dictionary<string, string> environment,
        params string[] arguments)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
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
