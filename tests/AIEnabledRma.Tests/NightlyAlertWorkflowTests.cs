using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// A scheduled job that fails with nobody watching is a silent failure, and a schedule that stops
/// running is even quieter. The alert workflow names every scheduled workflow, reports a failed run
/// as an issue, closes the issue on recovery, and checks for missing or stale runs on its own
/// schedule. The shell logic is exercised against a local GitHub API stub.
/// </summary>
public sealed class NightlyAlertWorkflowTests
{
    private static readonly string[] ScheduledWorkflows =
    [
        "mutation",
        "mutation-trials-scheduled",
        "browser-test-scheduled",
        "dependency-audit-scheduled",
        "hybrid-scale-scheduled",
        "restore-drill-scheduled",
        "local-rehearsals-scheduled",
        "codeql",
    ];

    [Fact]
    public void A_failed_scheduled_run_opens_an_issue_for_every_scheduled_workflow()
    {
        var alert = RepositoryText(".github", "workflows", "nightly-alert.yml");

        Assert.Contains("workflow_run:", alert, StringComparison.Ordinal);
        Assert.Contains("types: [completed]", alert, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.conclusion == 'failure'", alert, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.conclusion == 'timed_out'", alert, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.conclusion == 'cancelled'", alert, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.conclusion == 'success'", alert, StringComparison.Ordinal);

        // A named workflow also runs on pull requests, where a red run is already visible on the PR.
        // The alert is for the scheduled run that nobody watched, so it must require that event.
        Assert.Contains("github.event.workflow_run.event == 'schedule'", alert, StringComparison.Ordinal);

        // The repository token, not a personal access token: a secret nobody rotates is the way this
        // check stops working without anyone noticing. The optional alert webhook is the one secret
        // the workflow may name, and the issues themselves need no second credential.
        Assert.Contains("github.token", alert, StringComparison.Ordinal);
        var secretNames = Regex.Matches(alert, @"secrets\.([A-Z0-9_]+)")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["RMA_ALERT_WEBHOOK_URL"], secretNames);

        Assert.Contains("contents: read", alert, StringComparison.Ordinal);
        Assert.Contains("actions: read", alert, StringComparison.Ordinal);
        Assert.Contains("issues: write", alert, StringComparison.Ordinal);

        // The daily watchdog is the half that notices a schedule that stopped running: workflow_run
        // never fires when no run starts at all.
        Assert.Contains("schedule:", alert, StringComparison.Ordinal);
        Assert.Contains("cron:", alert, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", alert, StringComparison.Ordinal);
        Assert.Contains("bash ./scripts/nightly-alert.sh run", alert, StringComparison.Ordinal);
        Assert.Contains("bash ./scripts/nightly-alert.sh watchdog", alert, StringComparison.Ordinal);

        foreach (var name in ScheduledWorkflows)
        {
            Assert.Contains($"      - {name}", alert, StringComparison.Ordinal);

            var workflow = RepositoryText(".github", "workflows", $"{name}.yml");
            Assert.Contains("schedule:", workflow, StringComparison.Ordinal);
            Assert.Contains("cron:", workflow, StringComparison.Ordinal);
        }

        Assert.Contains(
            "\"codeql.yml:192\"",
            RepositoryText("scripts", "nightly-alert.sh"),
            StringComparison.Ordinal);

        // The watchdog watches itself: its own daily schedule is one of the checked entries, and a
        // failed watchdog run opens an issue from the job's failure step rather than from
        // workflow_run, which cannot watch this workflow without a possible loop.
        Assert.Contains(
            "\"nightly-alert.yml:26\"",
            RepositoryText("scripts", "nightly-alert.sh"),
            StringComparison.Ordinal);
        Assert.Contains("WORKFLOW_NAME: nightly-alert", alert, StringComparison.Ordinal);
        Assert.Contains("if: failure()", alert, StringComparison.Ordinal);
        Assert.Contains("bash ./scripts/nightly-alert.sh run failure", alert, StringComparison.Ordinal);

        // The watchdog step passes the event so the script skips its own stale check on a
        // scheduled run, where this job's clear step owns the recovery.
        var watchdogStep = WorkflowStep(alert, "Alert when a scheduled workflow has no recent successful run");
        Assert.Contains("EVENT_NAME: ${{ github.event_name }}", watchdogStep, StringComparison.Ordinal);

        // Only a scheduled run clears the issues, with the run fields the closing comment names: a
        // manual run can succeed while the scheduled runs still fail and must not close the alert.
        var clearStep = WorkflowStep(alert, "Clear the watchdog failure issue after a successful run");
        Assert.Contains("if: ${{ success() && github.event_name == 'schedule' }}", clearStep, StringComparison.Ordinal);
        Assert.Contains("WORKFLOW_FILE: nightly-alert.yml", clearStep, StringComparison.Ordinal);
        Assert.Contains("RUN_URL: ${{ github.server_url }}/${{ github.repository }}/actions/runs/${{ github.run_id }}", clearStep, StringComparison.Ordinal);
        Assert.Contains("RUN_ID: ${{ github.run_id }}", clearStep, StringComparison.Ordinal);
        Assert.Contains("RUN_HEAD: ${{ github.sha }}", clearStep, StringComparison.Ordinal);
        Assert.Contains("bash ./scripts/nightly-alert.sh run success", clearStep, StringComparison.Ordinal);

        // The clear step runs first: a failure in it turns the job red after the report step, so the
        // report would never run. In this order the same run reports a failed clear as well.
        var cleared = alert.IndexOf("bash ./scripts/nightly-alert.sh run success", StringComparison.Ordinal);
        var reported = alert.IndexOf("bash ./scripts/nightly-alert.sh run failure", StringComparison.Ordinal);
        Assert.True(cleared >= 0 && reported > cleared, "the watchdog failure report must come after the clear step.");
    }

    [Fact]
    public void The_watchdog_passes_the_owner_host_variables_to_the_certificate_check()
    {
        var alert = RepositoryText(".github", "workflows", "nightly-alert.yml");

        Assert.Contains("RMA_WEB_HOST: ${{ vars.RMA_WEB_HOST }}", alert, StringComparison.Ordinal);
        Assert.Contains("RMA_MCP_HOST: ${{ vars.RMA_MCP_HOST }}", alert, StringComparison.Ordinal);

        // The optional alert webhook is the only secret the workflow names: the issues themselves
        // still use only the repository token, and every step that runs the script passes it.
        var secrets = Regex.Matches(alert, @"secrets\.([A-Z0-9_]+)")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["RMA_ALERT_WEBHOOK_URL"], secrets);

        foreach (var step in new[]
                 {
                     "Open, update or close the issue for this scheduled run",
                     "Alert when a scheduled workflow has no recent successful run",
                     "Clear the watchdog failure issue after a successful run",
                     "Report a failed watchdog run",
                 })
        {
            Assert.Contains(
                "RMA_ALERT_WEBHOOK_URL: ${{ secrets.RMA_ALERT_WEBHOOK_URL }}",
                WorkflowStep(alert, step),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_workflow_adds_no_unpinned_action()
    {
        var alert = RepositoryText(".github", "workflows", "nightly-alert.yml");

        var uses = Regex.Matches(alert, @"uses:\s*(\S+)")
            .Select(match => match.Groups[1].Value)
            .ToArray();

        Assert.NotEmpty(uses);

        foreach (var action in uses)
        {
            Assert.Matches(@"@[0-9a-f]{40}$", action);
        }
    }

    [Fact]
    public async Task An_optional_webhook_receives_firing_and_resolved_without_a_github_failure()
    {
        await using var github = new FakeGitHub();
        await using var receiver = new TestHttpServer(_ => TestHttpResponse.Text("ok", 200));
        var env = new Dictionary<string, string>
        {
            ["WORKFLOW_NAME"] = "mutation",
            ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/1",
            ["RUN_ID"] = "1",
            ["RUN_HEAD"] = "abc123",
            ["RMA_ALERT_WEBHOOK_URL"] = receiver.Url + "/hook",
            ["RMA_ALERT_ALLOW_LOOPBACK_HTTP"] = "1",
        };

        var failure = await RunScriptAsync(github, ["run", "failure"], env);

        Assert.Equal(0, failure.ExitCode);
        Assert.Single(github.Issues);
        var firing = Assert.Single(receiver.Requests);
        Assert.Equal("/hook", firing.Path);
        string firingFingerprint;
        using (var json = JsonDocument.Parse(firing.Body))
        {
            var root = json.RootElement;
            Assert.Equal("firing", root.GetProperty("status").GetString());
            firingFingerprint = root.GetProperty("alerts")[0].GetProperty("fingerprint").GetString()!;
            Assert.NotEmpty(firingFingerprint);
            Assert.Equal(
                "RmaNightlyAlert",
                root.GetProperty("commonLabels").GetProperty("alertname").GetString());
            Assert.Equal(
                "Scheduled run failed: mutation",
                root.GetProperty("alerts")[0].GetProperty("annotations").GetProperty("summary").GetString());
            Assert.Contains(
                "https://github.com/owner/repo/actions/runs/1",
                root.GetProperty("alerts")[0].GetProperty("annotations").GetProperty("description").GetString(),
                StringComparison.Ordinal);
        }

        // A comment on the already open issue is not a new alert and must not notify again.
        var second = await RunScriptAsync(github, ["run", "failure"], env);
        Assert.Equal(0, second.ExitCode);
        Assert.Single(receiver.Requests);

        var success = await RunScriptAsync(github, ["run", "success"], env);

        Assert.Equal(0, success.ExitCode);
        Assert.Equal(2, receiver.Requests.Count);
        using (var json = JsonDocument.Parse(receiver.Requests[1].Body))
        {
            Assert.Equal("resolved", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(
                firingFingerprint,
                json.RootElement.GetProperty("alerts")[0].GetProperty("fingerprint").GetString());
            Assert.Equal(
                "Scheduled run failed: mutation",
                json.RootElement.GetProperty("alerts")[0].GetProperty("annotations").GetProperty("summary").GetString());
        }
    }

    [Fact]
    public async Task Two_alert_titles_get_two_fingerprints()
    {
        await using var receiver = new TestHttpServer(_ => TestHttpResponse.Text("ok", 200));
        var fingerprints = new List<string>();

        foreach (var workflow in new[] { "mutation", "browser-test-scheduled" })
        {
            await using var github = new FakeGitHub();
            var result = await RunScriptAsync(
                github,
                ["run", "failure"],
                new Dictionary<string, string>
                {
                    ["WORKFLOW_NAME"] = workflow,
                    ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/1",
                    ["RUN_ID"] = "1",
                    ["RUN_HEAD"] = "abc123",
                    ["RMA_ALERT_WEBHOOK_URL"] = receiver.Url + "/hook",
                    ["RMA_ALERT_ALLOW_LOOPBACK_HTTP"] = "1",
                });
            Assert.Equal(0, result.ExitCode);
        }

        foreach (var request in receiver.Requests)
        {
            using var json = JsonDocument.Parse(request.Body);
            fingerprints.Add(json.RootElement.GetProperty("alerts")[0].GetProperty("fingerprint").GetString()!);
        }

        Assert.Equal(2, fingerprints.Count);
        Assert.NotEqual(fingerprints[0], fingerprints[1]);
    }

    [Fact]
    public async Task An_unusable_webhook_url_is_a_warning_and_the_issue_still_opens()
    {
        await using var github = new FakeGitHub();

        var result = await RunScriptAsync(
            github,
            ["run", "failure"],
            new Dictionary<string, string>
            {
                ["WORKFLOW_NAME"] = "mutation",
                ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/1",
                ["RUN_ID"] = "1",
                ["RUN_HEAD"] = "abc123",
                ["RMA_ALERT_WEBHOOK_URL"] = "https://alerts.example.com/rma",
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("no webhook sent", result.Error, StringComparison.Ordinal);
        Assert.Single(github.Issues);
    }

    [Fact]
    public async Task A_failed_run_opens_one_issue_and_a_success_closes_it()
    {
        await using var github = new FakeGitHub();

        var failure = await RunScriptAsync(
            github,
            ["run", "failure"],
            new Dictionary<string, string>
            {
                ["WORKFLOW_NAME"] = "mutation",
                ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/1",
                ["RUN_ID"] = "1",
                ["RUN_HEAD"] = "abc123",
            });

        Assert.Equal(0, failure.ExitCode);
        Assert.Contains("opened issue", failure.Output, StringComparison.Ordinal);

        var issue = Assert.Single(github.Issues);
        Assert.Equal("Scheduled run failed: mutation", issue.Title);
        Assert.Contains("https://github.com/owner/repo/actions/runs/1", issue.Body, StringComparison.Ordinal);
        Assert.Equal("open", issue.State);

        var second = await RunScriptAsync(
            github,
            ["run", "failure"],
            new Dictionary<string, string>
            {
                ["WORKFLOW_NAME"] = "mutation",
                ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/2",
                ["RUN_ID"] = "2",
                ["RUN_HEAD"] = "def456",
            });

        Assert.Equal(0, second.ExitCode);
        Assert.Contains("commented on issue #1", second.Output, StringComparison.Ordinal);
        Assert.Single(github.Issues);
        Assert.Single(issue.Comments);

        var success = await RunScriptAsync(
            github,
            ["run", "success"],
            new Dictionary<string, string>
            {
                ["WORKFLOW_NAME"] = "mutation",
                ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/3",
                ["RUN_ID"] = "3",
                ["RUN_HEAD"] = "ghi789",
            });

        Assert.Equal(0, success.ExitCode);
        Assert.Contains("closed issue #1", success.Output, StringComparison.Ordinal);
        Assert.Equal("closed", issue.State);
        Assert.Equal(2, issue.Comments.Count);
    }

    [Fact]
    public async Task The_watchdog_alerts_on_a_stale_success_and_clears_it_when_fresh()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-watchdog-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            const string stale = "2026-12-14T03:30:00Z";
            var env = WatchdogEnvironment(directory.FullName, now);

            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            github.Runs["mutation.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/old")];

            var first = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, first.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal("Scheduled run missing: mutation.yml", issue.Title);
            Assert.Contains("no recent successful run", issue.Body, StringComparison.Ordinal);
            Assert.Contains("Limit: every 26 hour(s)", issue.Body, StringComparison.Ordinal);
            Assert.Contains("https://github.com/owner/repo/actions/runs/old", issue.Body, StringComparison.Ordinal);

            github.Runs["mutation.yml"] = [new FakeRun(fresh, "https://github.com/owner/repo/actions/runs/new")];

            var second = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, second.ExitCode);
            Assert.Equal("closed", issue.State);
            Assert.Contains("cleared", issue.Comments.Single(), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_watchdog_alerts_on_its_own_stale_scheduled_run_and_clears_it_when_fresh()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-self-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            const string stale = "2026-12-14T03:30:00Z";
            var env = WatchdogEnvironment(directory.FullName, now);

            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            env["EVENT_NAME"] = "workflow_dispatch";
            github.Runs["nightly-alert.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/self-old")];

            var first = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, first.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal("Scheduled run missing: nightly-alert.yml", issue.Title);
            Assert.Contains("no recent successful run", issue.Body, StringComparison.Ordinal);
            Assert.Contains("https://github.com/owner/repo/actions/runs/self-old", issue.Body, StringComparison.Ordinal);
            Assert.Equal("open", issue.State);

            github.Runs["nightly-alert.yml"] = [new FakeRun(fresh, "https://github.com/owner/repo/actions/runs/self-new")];

            var second = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, second.ExitCode);
            Assert.Equal("closed", issue.State);
            Assert.Contains("cleared", issue.Comments.Single(), StringComparison.Ordinal);
            Assert.Contains("ok    nightly-alert.yml:", second.Output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_scheduled_watchdog_run_skips_its_own_stale_check_so_recovery_does_not_churn()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-self-schedule-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            const string stale = "2026-12-14T03:30:00Z";
            var env = WatchdogEnvironment(directory.FullName, now);

            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            // The current scheduled run has not finished, so the self history still looks stale.
            // The self check must not open an issue that the clear step closes in the same run.
            github.Runs["nightly-alert.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/self-old")];
            env["EVENT_NAME"] = "schedule";

            var result = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, result.ExitCode);
            Assert.Empty(github.Issues);

            // The other workflows are still checked on a scheduled run.
            github.Runs["mutation.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/old")];
            var staleOther = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, staleOther.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal("Scheduled run missing: mutation.yml", issue.Title);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_watchdog_success_clears_both_its_failed_run_and_missing_run_issues()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-self-clear-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            const string stale = "2026-12-14T03:30:00Z";
            var env = WatchdogEnvironment(directory.FullName, now);

            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            // Day one failed: the failure step opens the failed-run issue.
            var failed = await RunScriptAsync(
                github,
                ["run", "failure"],
                new Dictionary<string, string>
                {
                    ["WORKFLOW_NAME"] = "nightly-alert",
                    ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/failed-day",
                    ["RUN_ID"] = "10",
                    ["RUN_HEAD"] = "abc123",
                });
            Assert.Equal(0, failed.ExitCode);

            // Day two runs before a success is recorded, so the watchdog opens its own missing-run issue.
            github.Runs["nightly-alert.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/self-old")];
            var staleRun = await RunScriptAsync(github, ["watchdog"], env);
            Assert.Equal(0, staleRun.ExitCode);
            Assert.Equal(2, github.Issues.Count);

            // Day two succeeds: one clear step closes both titles instead of leaving one open for a day.
            var cleared = await RunScriptAsync(
                github,
                ["run", "success"],
                new Dictionary<string, string>
                {
                    ["WORKFLOW_NAME"] = "nightly-alert",
                    ["WORKFLOW_FILE"] = "nightly-alert.yml",
                    ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/good-day",
                    ["RUN_ID"] = "11",
                    ["RUN_HEAD"] = "def456",
                });

            Assert.Equal(0, cleared.ExitCode);
            Assert.Contains("Scheduled run failed: nightly-alert", cleared.Output, StringComparison.Ordinal);
            Assert.Contains("Scheduled run missing: nightly-alert.yml", cleared.Output, StringComparison.Ordinal);
            Assert.All(github.Issues, issue => Assert.Equal("closed", issue.State));

            // The closing comment names the recovery run, so it is not "Run: unknown" (the old
            // workflow passed WORKFLOW_FILE without the run fields).
            var missing = github.Issues.Single(issue => issue.Title == "Scheduled run missing: nightly-alert.yml");
            Assert.Contains(
                "https://github.com/owner/repo/actions/runs/good-day",
                Assert.Single(missing.Comments),
                StringComparison.Ordinal);
            Assert.Contains("- Run: https://github.com/owner/repo/actions/runs/good-day", Assert.Single(missing.Comments), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_watchdog_alerts_on_a_stale_local_drill_pass_and_clears_it_when_fresh()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-drills-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            var progress = WriteProgress(directory.FullName, "2026-11-01", "custom-drill-log.md");
            var env = new Dictionary<string, string>
            {
                ["NOW_EPOCH"] = now.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["HANDOVER_PROGRESS"] = progress.Replace('\\', '/'),
            };

            var first = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, first.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal($"Local drill pass stale: {progress.Replace('\\', '/')}", issue.Title);
            Assert.Contains("custom-drill-log.md", issue.Body, StringComparison.Ordinal);
            Assert.Equal("open", issue.State);
            Assert.Contains("missing or stale", issue.Body, StringComparison.Ordinal);
            Assert.Contains("scripts/local-owner-drill.sh", issue.Body, StringComparison.Ordinal);
            Assert.Contains("day(s) old, limit 30", issue.Body, StringComparison.Ordinal);

            WriteProgress(directory.FullName, "2026-12-15", "custom-drill-log.md");

            var second = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, second.ExitCode);
            Assert.Equal("closed", issue.State);
            Assert.Contains("stale-pass alert is cleared", issue.Comments.Single(), StringComparison.Ordinal);
            Assert.Contains("fresh pass recorded", second.Output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_timed_out_or_cancelled_run_opens_or_updates_the_failure_issue()
    {
        await using var github = new FakeGitHub();

        // A run that times out or is cancelled is not a success, and the next run that succeeds
        // would otherwise close an issue that was never opened for it.
        foreach (var conclusion in new[] { "timed_out", "cancelled" })
        {
            var result = await RunScriptAsync(
                github,
                ["run", conclusion],
                new Dictionary<string, string>
                {
                    ["WORKFLOW_NAME"] = "restore-drill-scheduled",
                    ["RUN_URL"] = $"https://github.com/owner/repo/actions/runs/{conclusion}",
                    ["RUN_ID"] = "9",
                    ["RUN_HEAD"] = "abc123",
                });

            Assert.Equal(0, result.ExitCode);
        }

        var issue = Assert.Single(github.Issues);
        Assert.Equal("Scheduled run failed: restore-drill-scheduled", issue.Title);
        Assert.Equal("open", issue.State);
        Assert.Contains("timed out", issue.Body, StringComparison.Ordinal);
        Assert.Contains("- Outcome: timed_out", issue.Body, StringComparison.Ordinal);
        Assert.Contains("was cancelled", issue.Comments.Single(), StringComparison.Ordinal);
        Assert.Contains("- Outcome: cancelled", issue.Comments.Single(), StringComparison.Ordinal);

        var success = await RunScriptAsync(
            github,
            ["run", "success"],
            new Dictionary<string, string>
            {
                ["WORKFLOW_NAME"] = "restore-drill-scheduled",
                ["RUN_URL"] = "https://github.com/owner/repo/actions/runs/10",
                ["RUN_ID"] = "10",
                ["RUN_HEAD"] = "def456",
            });

        Assert.Equal(0, success.ExitCode);
        Assert.Equal("closed", issue.State);
        Assert.Equal(2, issue.Comments.Count);
    }

    [Fact]
    public async Task The_watchdog_alerts_on_an_expiring_certificate_and_clears_it_when_valid()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-certs-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            var progress = WriteProgress(directory.FullName, "2026-12-15");
            var fakeBin = CreateFakeOpenSsl(directory.FullName);
            var env = new Dictionary<string, string>
            {
                ["NOW_EPOCH"] = now.ToString(CultureInfo.InvariantCulture),
                ["HANDOVER_PROGRESS"] = progress.Replace('\\', '/'),
                ["PATH"] = $"{fakeBin}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
                ["RMA_WEB_HOST"] = "returns.example.net",
                ["RMA_MCP_HOST"] = "mcp.example.net",
                ["FAKE_CERT_END"] = CertEndDate(now + (5 * 86400) + 3600),
            };

            var first = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, first.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal("TLS certificate expiring or unreadable", issue.Title);
            Assert.Equal("open", issue.State);
            Assert.Contains("WARN  returns.example.net: certificate expires in 5 day(s)", issue.Body, StringComparison.Ordinal);
            Assert.Contains("WARN  mcp.example.net: certificate expires in 5 day(s)", issue.Body, StringComparison.Ordinal);
            Assert.Contains("Warn limit: 14 day(s)", issue.Body, StringComparison.Ordinal);

            env["FAKE_CERT_END"] = CertEndDate(now + (30 * 86400) + 3600);

            var second = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, second.ExitCode);
            Assert.Equal("closed", issue.State);
            Assert.Contains("more than 14 day(s) left", issue.Comments.Single(), StringComparison.Ordinal);
            Assert.Contains("ok    TLS certificates", second.Output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_certificate_problem_does_not_hide_a_stale_workflow_issue()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-certs-both-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            const string stale = "2026-12-14T03:30:00Z";
            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            github.Runs["mutation.yml"] = [new FakeRun(stale, "https://github.com/owner/repo/actions/runs/old")];
            var progress = WriteProgress(directory.FullName, "2026-12-15");
            var fakeBin = CreateFakeOpenSsl(directory.FullName);
            var env = new Dictionary<string, string>
            {
                ["NOW_EPOCH"] = now.ToString(CultureInfo.InvariantCulture),
                ["HANDOVER_PROGRESS"] = progress.Replace('\\', '/'),
                ["PATH"] = $"{fakeBin}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
                ["RMA_WEB_HOST"] = "returns.example.net",
                ["FAKE_CERT_END"] = CertEndDate(now + (2 * 86400) + 3600),
            };

            var result = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(2, github.Issues.Count);
            Assert.Contains(github.Issues, issue => issue.Title == "Scheduled run missing: mutation.yml");
            Assert.Contains(github.Issues, issue => issue.Title == "TLS certificate expiring or unreadable");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_certificate_check_that_cannot_run_still_opens_an_issue()
    {
        await using var github = new FakeGitHub();
        var directory = Directory.CreateTempSubdirectory("rma-nightly-certs-bad-");

        try
        {
            // 2026-12-16T07:17:00Z.
            const long now = 1797405420;
            const string fresh = "2026-12-16T03:30:00Z";
            foreach (var name in ScheduledWorkflows.Concat(["nightly-alert"]))
            {
                github.Runs[$"{name}.yml"] = [new FakeRun(fresh, $"https://github.com/owner/repo/actions/runs/{name}")];
            }

            var progress = WriteProgress(directory.FullName, "2026-12-15");
            var env = new Dictionary<string, string>
            {
                ["NOW_EPOCH"] = now.ToString(CultureInfo.InvariantCulture),
                ["HANDOVER_PROGRESS"] = progress.Replace('\\', '/'),
                ["RMA_WEB_HOST"] = "bad host",
            };

            var result = await RunScriptAsync(github, ["watchdog"], env);

            Assert.Equal(0, result.ExitCode);
            var issue = Assert.Single(github.Issues);
            Assert.Equal("TLS certificate expiring or unreadable", issue.Title);
            Assert.Contains("could not run (exit 2)", issue.Body, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Dictionary<string, string> WatchdogEnvironment(string directory, long now)
    {
        var progress = WriteProgress(directory, "2026-12-15");
        return new Dictionary<string, string>
        {
            ["NOW_EPOCH"] = now.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["HANDOVER_PROGRESS"] = progress.Replace('\\', '/'),
        };
    }

    private static string CertEndDate(long epoch) =>
        DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime
            .ToString("MMM d HH:mm:ss yyyy 'GMT'", CultureInfo.InvariantCulture);

    private static string CreateFakeOpenSsl(string directory)
    {
        var path = Path.Combine(directory, "openssl");
        File.WriteAllText(path, """
            #!/usr/bin/env bash
            if [ "$1" = "s_client" ]; then
                if [ "${FAKE_CERT_FAIL:-0}" = "1" ]; then exit 1; fi
                echo "FAKE CERT"
                exit 0
            fi
            if grep -q "FAKE CERT"; then
                echo "notAfter=${FAKE_CERT_END}"
                exit 0
            fi
            exit 1
            """.ReplaceLineEndings("\n"));
        TestRepo.MakeExecutable(path);
        return directory;
    }

    private static string WriteProgress(string directory, string date, string fileName = "progress.md")
    {
        var progress = Path.Combine(directory, fileName);
        var lines = new StringBuilder();
        lines.Append($"### {date} (local owner drill passed)\n\n");
        foreach (var drill in HandoverDrills())
        {
            lines.Append($"- `{drill}` passed in the local owner drill.\n");
        }

        File.WriteAllText(progress, lines.ToString());
        return progress;
    }

    private static string[] HandoverDrills()
    {
        var library = RepositoryText("scripts", "handover-lib.sh");
        var match = Regex.Match(library, @"HANDOVER_DRILLS=\(\s*(?<list>(?:scripts/[a-z0-9-]+\.sh\s+)+)\)");
        Assert.True(match.Success, "scripts/handover-lib.sh no longer defines HANDOVER_DRILLS.");
        return Regex.Matches(match.Groups["list"].Value, @"scripts/[a-z0-9-]+\.sh")
            .Select(found => found.Value)
            .ToArray();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunScriptAsync(
        FakeGitHub github,
        string[] arguments,
        Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        start.ArgumentList.Add("scripts/nightly-alert.sh");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["GITHUB_REPOSITORY"] = "owner/repo";
        start.Environment["GH_TOKEN"] = "test-token";
        start.Environment["GITHUB_API_URL"] = github.Url;

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("bash could not be started.");

        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, await output, await error);
    }

    private sealed record FakeRun(string CreatedAt, string HtmlUrl);

    private sealed class FakeIssue
    {
        public int Number { get; init; }

        public string Title { get; init; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        public string State { get; set; } = "open";

        public List<string> Comments { get; } = [];
    }

    private sealed class FakeGitHub : IAsyncDisposable
    {
        private readonly object _lock = new();
        private readonly List<FakeIssue> _issues = [];
        private readonly TestHttpServer _server;
        private int _next = 1;

        public FakeGitHub()
        {
            _server = new TestHttpServer(Handle);
        }

        public string Url => _server.Url;

        public Dictionary<string, List<FakeRun>> Runs { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<FakeIssue> Issues
        {
            get
            {
                lock (_lock)
                {
                    return _issues.ToArray();
                }
            }
        }

        private TestHttpResponse Handle(TestHttpRequest request)
        {
            var path = request.Path;

            if (request.Method == "GET" && path == "/repos/owner/repo/issues")
            {
                lock (_lock)
                {
                    var open = _issues
                        .Where(issue => issue.State == "open")
                        .Select(issue => new { number = issue.Number, title = issue.Title })
                        .ToArray();

                    return TestHttpResponse.Json(JsonSerializer.Serialize(open));
                }
            }

            if (request.Method == "POST" && path == "/repos/owner/repo/issues")
            {
                using var json = JsonDocument.Parse(request.Body);
                var title = json.RootElement.GetProperty("title").GetString() ?? string.Empty;
                var body = json.RootElement.GetProperty("body").GetString() ?? string.Empty;

                lock (_lock)
                {
                    var issue = new FakeIssue { Number = _next++, Title = title, Body = body };
                    _issues.Add(issue);
                    return TestHttpResponse.Json(JsonSerializer.Serialize(new { number = issue.Number }), 201);
                }
            }

            var comment = Regex.Match(path, @"^/repos/owner/repo/issues/(\d+)/comments$");
            if (request.Method == "POST" && comment.Success)
            {
                var number = int.Parse(comment.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                using var json = JsonDocument.Parse(request.Body);
                var body = json.RootElement.GetProperty("body").GetString() ?? string.Empty;

                lock (_lock)
                {
                    var issue = _issues.Single(i => i.Number == number);
                    issue.Comments.Add(body);
                    return TestHttpResponse.Json("""{"id":1}""", 201);
                }
            }

            var single = Regex.Match(path, @"^/repos/owner/repo/issues/(\d+)$");
            if (request.Method == "PATCH" && single.Success)
            {
                var number = int.Parse(single.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                using var json = JsonDocument.Parse(request.Body);

                lock (_lock)
                {
                    var issue = _issues.Single(i => i.Number == number);
                    issue.State = json.RootElement.GetProperty("state").GetString() ?? issue.State;
                    return TestHttpResponse.Json(JsonSerializer.Serialize(new { number = issue.Number, state = issue.State }));
                }
            }

            var runs = Regex.Match(path, @"^/repos/owner/repo/actions/workflows/([^/]+)/runs$");
            if (request.Method == "GET" && runs.Success)
            {
                var name = runs.Groups[1].Value;

                // The script must address workflows by file name (ending in .yml); a stub that
                // also answered the bare name would hide a call GitHub answers 404 to.
                if (!name.EndsWith(".yml", StringComparison.Ordinal))
                {
                    return TestHttpResponse.Json("""{"message":"not found"}""", 404);
                }

                lock (_lock)
                {
                    var list = Runs.TryGetValue(name, out var configured) ? configured : [];
                    var payload = new
                    {
                        workflow_runs = list.Select(run => new
                        {
                            conclusion = "success",
                            created_at = run.CreatedAt,
                            html_url = run.HtmlUrl,
                        }).ToArray(),
                    };

                    return TestHttpResponse.Json(JsonSerializer.Serialize(payload));
                }
            }

            return TestHttpResponse.Json("""{"message":"not found"}""", 404);
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private static string WorkflowStep(string workflow, string name)
    {
        var start = workflow.IndexOf($"- name: {name}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"the step '{name}' is missing.");
        var next = workflow.IndexOf("\n      - ", start + 1, StringComparison.Ordinal);

        return next < 0 ? workflow[start..] : workflow[start..next];
    }

    private static string RepositoryText(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");

        return File.ReadAllText(Path.Combine([root, .. parts]));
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
