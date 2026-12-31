using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The owner handover has to be usable without an owner account: one checklist, a copyable request,
/// a launch checklist, and helpers that prove what they can locally. These tests run the scripts
/// with synthetic values and never contact a real provider, registry or host.
/// </summary>
public sealed class OwnerHandoverTests
{
    [Fact]
    public void The_checklist_lists_all_six_checks_with_every_missing_value_and_one_command_each()
    {
        var (exit, output, error) = TestRepo.RunScript("scripts/owner-checklist.sh", ["deploy/prod.env.example"]);

        Assert.NotEqual(0, exit);
        var text = output + error;
        Assert.Equal(6, TestRepo.CountOccurrences(text, "  missing:\n"));
        Assert.Contains("0 of 6 owner checks have their values set; 6 still open.", text, StringComparison.Ordinal);
        Assert.Contains("command: scripts/trial-preflight.sh deploy/prod.env.example", text, StringComparison.Ordinal);
        Assert.Contains("scripts/fake-stripe-webhook.sh", text, StringComparison.Ordinal);
        Assert.Contains("scripts/record-measurement.sh triage", text, StringComparison.Ordinal);
        Assert.Contains("scripts/corpus-sign.sh", text, StringComparison.Ordinal);
        Assert.Contains("kb-cases --dataverse", text, StringComparison.Ordinal);
        Assert.Contains("scripts/push-images.sh", text, StringComparison.Ordinal);

        // Every missing value for a check is listed, in order, not only the first one.
        foreach (var value in new[]
                 {
                     "STRIPE_SECRET_KEY", "STRIPE_WEBHOOK_SECRET", "STRIPE_PUBLISHABLE_KEY",
                     "RMA_EVAL_AI_BASE_URL", "RMA_EVAL_AI_MODEL", "RMA_EVAL_AI_API_KEY",
                     "DATAVERSE_BASE_URL", "DATAVERSE_TENANT_ID", "DATAVERSE_CLIENT_ID", "DATAVERSE_CLIENT_SECRET",
                     "REGISTRY_HOST", "REGISTRY_USER", "REGISTRY_TOKEN",
                 })
        {
            Assert.Contains(value, text, StringComparison.Ordinal);
        }

        Assert.True(
            text.IndexOf("STRIPE_SECRET_KEY", StringComparison.Ordinal)
                < text.IndexOf("STRIPE_WEBHOOK_SECRET", StringComparison.Ordinal));
        Assert.Contains("pk_test_", text, StringComparison.Ordinal);

        // It reports what is missing, not the placeholder secret values themselves.
        Assert.DoesNotContain("replace-with-a-long-random-password", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_live_replace-me", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_checklist_only_option_reports_one_check_and_names_its_dependency()
    {
        var (exit, output, error) = TestRepo.RunScript(
            "scripts/owner-checklist.sh",
            ["--only", "2", "deploy/prod.env.example"]);

        Assert.NotEqual(0, exit);
        var text = output + error;
        Assert.Contains("[2/6] Stripe test-mode run and webhook", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[1/6]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[3/6]", text, StringComparison.Ordinal);
        Assert.Contains("STRIPE_SECRET_KEY", text, StringComparison.Ordinal);
        Assert.Contains(
            "Note: check 2 uses the hostname and TLS from check 1; close check 1 first.",
            text,
            StringComparison.Ordinal);
        Assert.Contains("check 2 is still open.", text, StringComparison.Ordinal);

        var (badExit, _, badError) = TestRepo.RunScript("scripts/owner-checklist.sh", ["--only", "9"]);
        Assert.Equal(2, badExit);
        Assert.Contains("--only needs a check number from 1 to 6", badError, StringComparison.Ordinal);
    }

    [Fact]
    public void The_checklist_state_mode_prints_one_line_per_check()
    {
        var (exit, output, error) = TestRepo.RunScript(
            "scripts/owner-checklist.sh",
            ["--state", "--env-file", "deploy/prod.env.example"]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Equal(
            ["1 OPEN", "2 OPEN", "3 OPEN", "4 OPEN", "5 OPEN", "6 OPEN"],
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r'))
                .ToArray());
        Assert.DoesNotContain("[1/6]", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_added_to_the_runbook_is_listed_by_the_checklist_and_status()
    {
        var directory = Directory.CreateTempSubdirectory("rma-owner-extra-check-");

        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, "docs"));
            TestRepo.CopyDirectory(
                TestRepo.RepositoryPath("scripts"),
                Path.Combine(repo, "scripts"));

            var docs = TestRepo.RepositoryText("docs", "operations.md")
                .ReplaceLineEndings("\n");
            var start = docs.IndexOf("## Owner handover", StringComparison.Ordinal);
            Assert.True(start >= 0);
            var nextSection = docs.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
            Assert.True(nextSection > start);
            File.WriteAllText(
                Path.Combine(repo, "docs", "operations.md"),
                docs[..nextSection]
                + "\n\n### 7. Extra owner check\n\nAn owner value.\n"
                + docs[nextSection..]);
            File.Copy(TestRepo.RepositoryPath("progress.md"), Path.Combine(repo, "progress.md"));

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/owner-checklist.sh",
                ["--state", "--fast"],
                workingDirectory: repo);
            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Equal(
                // Check 4 runs no corpus review with --fast, so it reads as SET here.
                ["1 OPEN", "2 OPEN", "3 OPEN", "4 SET", "5 OPEN", "6 OPEN", "7 OPEN"],
                output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.TrimEnd('\r'))
                    .ToArray());

            var (statusExit, statusOutput, statusError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--closed-only", "--progress", "progress.md"],
                workingDirectory: repo);
            Assert.Equal(0, statusExit);
            Assert.Equal(string.Empty, statusError);
            Assert.Contains("open   7. Extra owner check", statusOutput, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Owner_checks_must_be_numbered_without_gaps()
    {
        var directory = Directory.CreateTempSubdirectory("rma-owner-gap-");

        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, "docs"));
            TestRepo.CopyDirectory(
                TestRepo.RepositoryPath("scripts"),
                Path.Combine(repo, "scripts"));

            var docs = TestRepo.RepositoryText("docs", "operations.md")
                .ReplaceLineEndings("\n");
            const string heading = "### 2. Stripe test-mode run and webhook";
            Assert.Contains(heading, docs, StringComparison.Ordinal);
            File.WriteAllText(
                Path.Combine(repo, "docs", "operations.md"),
                docs.Replace(heading, "### 3. Stripe test-mode run and webhook", StringComparison.Ordinal));
            File.Copy(TestRepo.RepositoryPath("progress.md"), Path.Combine(repo, "progress.md"));

            const string message = "owner checks must be numbered 1 to N with no gaps: expected 2, found 3";

            var (checklistExit, _, checklistError) = TestRepo.RunScript(
                "scripts/owner-checklist.sh",
                ["--state", "--fast"],
                workingDirectory: repo);
            Assert.Equal(2, checklistExit);
            Assert.Contains(message, checklistError, StringComparison.Ordinal);

            var (closeExit, _, closeError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["2", "--proof", "x", "--progress", "progress.md"],
                workingDirectory: repo);
            Assert.Equal(2, closeExit);
            Assert.Contains(message, closeError, StringComparison.Ordinal);

            var (statusExit, _, statusError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--closed-only", "--progress", "progress.md"],
                workingDirectory: repo);
            Assert.Equal(2, statusExit);
            Assert.Contains(message, statusError, StringComparison.Ordinal);

            var (reportExit, _, reportError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                ["--progress", "progress.md"],
                workingDirectory: repo);
            Assert.Equal(2, reportExit);
            Assert.Contains(message, reportError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_checklist_reports_a_ready_trial_and_leaves_only_the_reviewer_missing_when_values_are_supplied()
    {
        var directory = Directory.CreateTempSubdirectory("rma-owner-checklist-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            var alert = Path.Combine(directory.FullName, "alert.env");
            File.WriteAllText(env, """
                POSTGRES_USER=rma_app
                POSTGRES_PASSWORD=long-random-password-for-trial
                POSTGRES_DB=rmaprod
                RMA_WEB_HOST=returns.rma-trial.net
                RMA_MCP_HOST=mcp.rma-trial.net
                ACME_EMAIL=ops@rma-trial.net
                RMA_OPERATIONS_KEY=long-random-operations-key
                OIDC_AUTHORITY=https://idp.rma-trial.net/realms/rma
                OIDC_OPERATOR_CLIENT_ID=rma-operator
                OIDC_OPERATOR_CLIENT_SECRET=long-random-oidc-secret
                MCP_CLIENT_ID=support-agent
                MCP_AUDIT_HASH_KEY=bG9uZy1yYW5kb20ta2V5LWZvci10cmlhbC0xMjM0NTY3ODkw
                STRIPE_SECRET_KEY=sk_test_trial_key_123
                STRIPE_WEBHOOK_SECRET=whsec_trial_key_123
                STRIPE_PUBLISHABLE_KEY=pk_test_trial_key_123
                RAG_ADMIN_KEY=long-random-rag-key
                BACKUP_REMOTE=s3:rma-trial-backups/postgres
                AI_PROVIDER=openai-compatible
                AI_BASE_URL=https://llm.rma-trial.net/v1
                AI_API_KEY=long-random-ai-key
                """.ReplaceLineEndings("\n"));
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
            TestRepo.MakePrivate(env);
            TestRepo.MakePrivate(alert);

            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\n"
                + "printf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\n"
                + "printf 'Dataverse settings are valid.\\n'\n"
                + "exit 0\n");
            TestRepo.MakeExecutable(fakeDocker);

            var envVars = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
                ["RMA_EVAL_AI_BASE_URL"] = "https://llm.rma-trial.net/v1",
                ["RMA_EVAL_AI_MODEL"] = "rma-trial-model",
                ["RMA_EVAL_AI_API_KEY"] = "long-random-eval-key",
                ["DATAVERSE_BASE_URL"] = "https://contoso.crm.dynamics.com",
                ["DATAVERSE_TENANT_ID"] = "11111111-2222-3333-4444-555555555555",
                ["DATAVERSE_CLIENT_ID"] = "66666666-7777-8888-9999-000000000000",
                ["DATAVERSE_CLIENT_SECRET"] = "long-random-dataverse-secret",
                ["REGISTRY_HOST"] = "registry.rma-internal.net",
                ["REGISTRY_USER"] = "deploy",
                ["REGISTRY_TOKEN"] = "long-random-registry-token",
            };

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/owner-checklist.sh",
                ["--env-file", env, "--alert-env", alert],
                envVars);

            var text = output + error;
            Assert.NotEqual(0, exit);
            Assert.Contains("5 of 6 owner checks have their values set; 1 still open.", text, StringComparison.Ordinal);
            Assert.Equal(1, TestRepo.CountOccurrences(text, "  missing:\n"));
            Assert.Contains("a named reviewer (the articles still name docs-team)", text, StringComparison.Ordinal);
            Assert.DoesNotContain("long-random-dataverse-secret", text, StringComparison.Ordinal);
            Assert.DoesNotContain("long-random-registry-token", text, StringComparison.Ordinal);

            var dockerArguments = File.ReadAllLines(logFile);
            Assert.Contains("validate-dataverse", dockerArguments);
            Assert.Contains("--no-deps", dockerArguments);
            Assert.Contains("--no-build", dockerArguments);
            Assert.Contains("migrate", dockerArguments);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_checklist_check_five_reports_the_real_dataverse_validator_error()
    {
        var directory = Directory.CreateTempSubdirectory("rma-owner-dataverse-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(env, """
                DATAVERSE_BASE_URL=http://contoso.crm.dynamics.com
                DATAVERSE_TENANT_ID=11111111-2222-3333-4444-555555555555
                DATAVERSE_CLIENT_ID=66666666-7777-8888-9999-000000000000
                DATAVERSE_CLIENT_SECRET=long-random-dataverse-secret
                """.ReplaceLineEndings("\n"));

            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\n"
                + "printf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\n"
                + "printf 'Dataverse settings are not valid:\\n  DATAVERSE_BASE_URL must be an absolute https URL, for example https://<org>.crm.dynamics.com.\\n' >&2\n"
                + "exit 1\n");
            TestRepo.MakeExecutable(fakeDocker);

            var envVars = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
            };

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/owner-checklist.sh",
                ["--env-file", env],
                envVars);

            var text = output + error;
            Assert.NotEqual(0, exit);
            var checkFive = text[text.IndexOf("[5/6] Dataverse CRM import", StringComparison.Ordinal)..];
            Assert.Contains("state: OPEN", checkFive, StringComparison.Ordinal);
            Assert.Contains(
                "DATAVERSE_BASE_URL must be an absolute https URL",
                checkFive,
                StringComparison.Ordinal);
            Assert.Contains("validate-dataverse", File.ReadAllLines(logFile));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_lists_the_six_open_checks_and_recorded_drill_passes()
    {
        var (exit, output, error) = TestRepo.RunScript(
            "scripts/handover-status.sh",
            ["--env-file", "deploy/prod.env.example"]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        foreach (var title in new[]
                 {
                     "1. Trial hostname, mailbox, DNS and TLS",
                     "2. Stripe test-mode run and webhook",
                     "3. Hosted-provider eval run",
                     "4. Signed corpus review",
                     "5. Dataverse CRM import",
                     "6. Registry push and second-host key rotation",
                 })
        {
            Assert.Contains($"open   {title}  (values missing)", output, StringComparison.Ordinal);
        }

        var drills = HandoverDrills();
        foreach (var drill in drills)
        {
            Assert.Contains($"passed     {drill}", output, StringComparison.Ordinal);
        }

        Assert.Contains(
            $"6 owner check(s) open (0 with values set); {drills.Length} of {drills.Length} local drills have a recorded pass.",
            output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_handover_status_reads_a_progress_file_and_marks_missing_drills()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-status-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n"
                + "- Owner check 2 closed: the webhook answered 200.\n"
                + "- `scripts/rehearse-dataverse.sh` passed.\n\n"
                + "## Later notes\n\n"
                + "Owner check 3 closed in another section.\n");

            // The day is pinned so the pass dated 2026-12-21 stays fresh whenever the test runs.
            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--env-file", "deploy/prod.env.example", "--progress", progress, "--today", "2026-12-22"]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains(
                "closed 2. Stripe test-mode run and webhook  (2026-12-21 (owner check 2 closed))",
                output,
                StringComparison.Ordinal);
            Assert.Contains(
                "passed     scripts/rehearse-dataverse.sh  (2026-12-21 (owner check 2 closed))",
                output,
                StringComparison.Ordinal);
            Assert.Contains(
                "open   3. Hosted-provider eval run  (values missing)",
                output,
                StringComparison.Ordinal);
            Assert.Contains("no record  scripts/verify-proxy.sh", output, StringComparison.Ordinal);
            Assert.Contains(
                "5 owner check(s) open (0 with values set); 1 of 9 local drills have a recorded pass.",
                output,
                StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_shows_a_check_whose_values_are_set()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-values-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(
                env,
                "STRIPE_SECRET_KEY=sk_test_handover_key\nSTRIPE_WEBHOOK_SECRET=whsec_handover_key\n");

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--env-file", env, "--progress", "progress.md"]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains(
                "open   2. Stripe test-mode run and webhook  (values set)",
                output,
                StringComparison.Ordinal);
            Assert.Contains("6 owner check(s) open (1 with values set);", output, StringComparison.Ordinal);
            Assert.DoesNotContain("sk_test_handover_key", output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_registry_push_script_dry_run_prints_all_four_images_and_redacts_the_token()
    {
        var env = new Dictionary<string, string>
        {
            ["REGISTRY_HOST"] = "registry.rma-internal.net",
            ["REGISTRY_USER"] = "deploy",
            ["REGISTRY_TOKEN"] = "super-secret-registry-token",
            ["GIT_REVISION"] = "deadbeef",
        };

        var (exit, output, error) = TestRepo.RunScript("scripts/push-images.sh", ["--dry-run"], env);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        foreach (var image in new[] { "rma-web:deadbeef", "rma-mcp:deadbeef", "rma-rag:deadbeef", "rma-dbadmin:deadbeef" })
        {
            Assert.Contains($"registry.rma-internal.net/aienabledrma/{image}", output, StringComparison.Ordinal);
        }

        Assert.Contains("docker login registry.rma-internal.net -u deploy", output, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-registry-token", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_corpus_sign_helper_rejects_a_synthetic_reviewer_and_lists_the_article_commands()
    {
        var (rejectedExit, _, rejectedError) = TestRepo.RunScript("scripts/corpus-sign.sh", ["--by", "docs-team"]);
        Assert.NotEqual(0, rejectedExit);
        Assert.Contains("not a real reviewer name", rejectedError, StringComparison.Ordinal);

        var (exit, output, error) = TestRepo.RunScript("scripts/corpus-sign.sh", ["--by", "Real Reviewer Name"]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains("Reviewer: Real Reviewer Name", output, StringComparison.Ordinal);
        Assert.Contains("Articles: 19", output, StringComparison.Ordinal);
        Assert.Contains("docker compose -f docker-compose.prod.yml --env-file prod.env", output, StringComparison.Ordinal);
        Assert.Contains("--profile ops run --rm", output, StringComparison.Ordinal);
        Assert.Contains(":/corpus migrate kb-mark-reviewed --id kb-0001 --by Real\\ Reviewer\\ Name --apply", output, StringComparison.Ordinal);
        Assert.Contains("--path /corpus", output, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet run", output, StringComparison.Ordinal);
        Assert.Contains("CORPUS_ROOT=", output, StringComparison.Ordinal);
        Assert.Contains("scripts/corpus-review.sh --write", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_corpus_sign_helper_applies_through_docker_compose_without_the_dotnet_sdk()
    {
        var directory = Directory.CreateTempSubdirectory("rma-corpus-sign-");

        try
        {
            var corpus = Path.Combine(directory.FullName, "knowledge-base");
            TestRepo.CopyDirectory(TestRepo.RepositoryPath("knowledge-base"), corpus);
            var envFile = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(envFile, "POSTGRES_USER=rma_app\n");
            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(fakeDocker, "#!/usr/bin/env bash\nprintf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\nexit 0\n");
            TestRepo.MakeExecutable(fakeDocker);

            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
                ["MSYS_NO_PATHCONV"] = "1",
            };

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/corpus-sign.sh",
                [
                    "--by", "Real Reviewer Name", "--env-file", envFile.Replace('\\', '/'),
                    "--path", corpus.Replace('\\', '/'), "--apply",
                ],
                env);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("Signed 19 article(s) under 'Real Reviewer Name'", output, StringComparison.Ordinal);

            var log = File.ReadAllText(logFile);
            Assert.Contains("compose", log, StringComparison.Ordinal);
            Assert.Contains("-f", log, StringComparison.Ordinal);
            Assert.Contains("docker-compose.prod.yml", log, StringComparison.Ordinal);
            Assert.Contains("--env-file", log, StringComparison.Ordinal);
            Assert.Contains("--profile", log, StringComparison.Ordinal);
            Assert.Contains("ops", log, StringComparison.Ordinal);
            Assert.Contains(":/corpus", log, StringComparison.Ordinal);
            Assert.Contains("migrate", log, StringComparison.Ordinal);
            Assert.Equal(19, TestRepo.CountOccurrences(log, "kb-mark-reviewed\n"));
            Assert.Equal(19, TestRepo.CountOccurrences(log, "Real Reviewer Name\n"));
            Assert.Equal(19, TestRepo.CountOccurrences(log, "--apply\n"));
            Assert.Equal(19, TestRepo.CountOccurrences(log, "--path\n"));
            Assert.Equal(19, TestRepo.CountOccurrences(log, ":/corpus\n"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_fake_stripe_webhook_signs_the_exact_payload_as_timestamp_dot_payload()
    {
        const string secret = "whsec_test_secret";
        var (exit, output, error) = TestRepo.RunScript(
            "scripts/fake-stripe-webhook.sh",
            [
                "--url", "http://127.0.0.1:18080/payments/stripe/webhook",
                "--event-id", "evt_test",
                "--timestamp", "1700000000",
                "--event-type", "payment_intent.payment_failed",
                "--dry-run",
            ],
            new Dictionary<string, string> { ["STRIPE_WEBHOOK_SECRET"] = secret });

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);

        var payload = LineAfter(output, "payload=");
        var header = LineAfter(output, "Stripe-Signature: ");
        Assert.Contains("\"type\":\"payment_intent.payment_failed\"", payload, StringComparison.Ordinal);
        Assert.Contains("\"rma_number\":\"RMA-LOCAL-0001\"", payload, StringComparison.Ordinal);

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes($"1700000000.{payload}")));
        Assert.Equal($"t=1700000000,v1={expected}", header);
    }

    [Fact]
    public void The_owner_request_links_to_the_runbook_checks_and_readme_links_the_handover()
    {
        var request = TestRepo.RepositoryText("docs", "owner-request.md");
        var runbook = TestRepo.RepositoryText("docs", "operations.md");
        var readme = TestRepo.RepositoryText("README.md");

        // The runbook holds the full list; the request links each check section to it.
        Assert.Contains("operations.md#owner-handover", request, StringComparison.Ordinal);
        var handover = runbook.ReplaceLineEndings("\n");
        handover = handover[handover.IndexOf("## Owner handover", StringComparison.Ordinal)..];
        var nextSection = handover.IndexOf("\n## ", 5, StringComparison.Ordinal);
        if (nextSection >= 0)
        {
            handover = handover[..nextSection];
        }

        foreach (var anchor in HeadingAnchors(handover).Where(anchor => Regex.IsMatch(anchor, "^[1-6]-")))
        {
            Assert.Contains($"operations.md#{anchor}", request, StringComparison.Ordinal);
        }

        Assert.Contains("## Reply checklist", request, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh", request, StringComparison.Ordinal);
        Assert.DoesNotContain("six open checks", request, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("open items", request, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lists as open", request, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_test_", request, StringComparison.Ordinal);
        Assert.DoesNotContain("DATAVERSE_BASE_URL", request, StringComparison.Ordinal);
        Assert.DoesNotContain("REGISTRY_HOST", request, StringComparison.Ordinal);

        for (var number = 1; number <= 6; number++)
        {
            Assert.Contains($"### {number}.", runbook, StringComparison.Ordinal);
        }

        Assert.Contains("Owner handover", readme, StringComparison.Ordinal);
        Assert.Contains("owner-request.md", readme, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh", readme, StringComparison.Ordinal);
        Assert.Contains("### Launch checklist", runbook, StringComparison.Ordinal);
        foreach (var command in new[]
                 {
                     "scripts/owner-checklist.sh",
                     "scripts/local-owner-drill.sh",
                     "scripts/handover-status.sh",
                     "--fast",
                     "--closed-only",
                 })
        {
            Assert.Contains(command, runbook, StringComparison.Ordinal);
        }

        var overrideText = TestRepo.RepositoryText("deploy", "compose.registry.yml");
        foreach (var image in new[] { "rma-web", "rma-mcp", "rma-rag", "rma-dbadmin" })
        {
            Assert.Contains(image, overrideText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_owner_request_email_draft_has_no_relative_links_or_live_state()
    {
        var request = TestRepo.RepositoryText("docs", "owner-request.md").ReplaceLineEndings("\n");
        var start = request.IndexOf("Subject:", StringComparison.Ordinal);
        var end = request.IndexOf("## Reply checklist", start, StringComparison.Ordinal);

        Assert.True(start >= 0, "docs/owner-request.md has no Subject line");
        Assert.True(end > start, "docs/owner-request.md has no reply checklist after the draft");
        var draft = request[start..end];

        // The draft is pasted into a mail client: a Markdown link or a backtick would show as raw
        // syntax, and a relative link would not resolve for the owner.
        Assert.DoesNotContain("](", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("`", draft, StringComparison.Ordinal);

        // Live state belongs to scripts/handover-status.sh, not to a static document.
        Assert.DoesNotContain("all six checks are open", draft, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Six checks need", draft, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nine local drills", draft, StringComparison.OrdinalIgnoreCase);

        // The owner cannot run a script on the host, so the draft names no command; the page around
        // it tells the sender to run handover-status.sh --email for the list of open checks.
        Assert.DoesNotContain("scripts/handover-status.sh", draft, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh --email", request[..start], StringComparison.Ordinal);

        // The scope list is not a claim that every check is still open.
        Assert.DoesNotContain("we need this from you", draft, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("The full request covers these checks:", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("prints the same draft", request, StringComparison.Ordinal);
        Assert.Contains("shares the closing", request[..start], StringComparison.Ordinal);

        foreach (var title in new[]
                 {
                     "Trial hostname, mailbox, DNS and TLS",
                     "Stripe test-mode run and webhook",
                     "Hosted-provider eval run",
                     "Signed corpus review",
                     "Dataverse CRM import",
                     "Registry push and second-host key rotation",
                 })
        {
            Assert.Contains(title, draft, StringComparison.Ordinal);
        }

        Assert.Contains("Do not send secrets by email", draft, StringComparison.Ordinal);
        Assert.Contains("/etc/aienabledrma/alert.env", draft, StringComparison.Ordinal);
        Assert.Contains("Please reply to every check that is still open.", draft, StringComparison.Ordinal);
    }

    [Fact]
    public void The_email_option_prints_the_still_open_checks_with_no_markdown_links()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-email-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 1 closed)\n\n"
                + "- Owner check 1 closed: trial preflight passed.\n\n"
                + "### 2026-12-21 (owner check 3 closed)\n\n"
                + "- Owner check 3 closed: eval entry appended.\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--email", "--fast",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.StartsWith("Subject: ", output, StringComparison.Ordinal);
            Assert.Contains("2. Stripe test-mode run and webhook (values missing)", output, StringComparison.Ordinal);
            Assert.Contains("6. Registry push and second-host key rotation (values missing)", output, StringComparison.Ordinal);
            Assert.DoesNotContain("1. Trial hostname", output, StringComparison.Ordinal);
            Assert.DoesNotContain("3. Hosted-provider eval run", output, StringComparison.Ordinal);
            Assert.Contains("Do not send secrets by email", output, StringComparison.Ordinal);
            Assert.DoesNotContain("](", output, StringComparison.Ordinal);
            Assert.DoesNotContain("`", output, StringComparison.Ordinal);

            // The static page and --email share the closing wording, so the two drafts cannot drift.
            var request = TestRepo.RepositoryText("docs", "owner-request.md").ReplaceLineEndings("\n");
            var draftStart = request.IndexOf("Subject:", StringComparison.Ordinal);
            var draft = request[draftStart..request.IndexOf("## Reply checklist", draftStart, StringComparison.Ordinal)];
            var normalizedOutput = Regex.Replace(output, @"\s+", " ");
            foreach (var shared in new[]
                     {
                         "Do not send secrets by email.",
                         "Send only plain values by email.",
                         "Please reply to every check that is still open.",
                     })
            {
                Assert.Contains(shared, draft, StringComparison.Ordinal);
                Assert.Contains(shared, normalizedOutput, StringComparison.Ordinal);
            }

            // Every check closed: a short plain line, not a draft with no checks in it.
            var allClosed = Path.Combine(directory.FullName, "closed.md");
            var closedText = string.Empty;
            for (var number = 1; number <= 6; number++)
            {
                closedText += "### 2026-12-21 (owner check " + number + " closed)\n\n"
                    + "- Owner check " + number + " closed: proof recorded.\n\n";
            }

            File.WriteAllText(allClosed, closedText);
            var (closedExit, closedOutput, closedError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", allClosed.Replace('\\', '/'),
                    "--email", "--fast",
                ]);
            Assert.Equal(0, closedExit);
            Assert.Equal(string.Empty, closedError);
            Assert.Contains("All 6 owner checks are closed.", closedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("Subject:", closedOutput, StringComparison.Ordinal);

            // A draft of live state is a view, so it takes no strict, closed-only or JSON mode.
            foreach (var option in new[] { "--next", "--closed-only", "--strict" })
            {
                var (badExit, _, badError) = TestRepo.RunScript(
                    "scripts/handover-status.sh",
                    ["--progress", progressArgument, "--email", option]);
                Assert.Equal(2, badExit);
                Assert.Contains("--email cannot be combined", badError, StringComparison.Ordinal);
            }

            var (jsonExit, _, jsonError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--progress", progressArgument, "--email", "--format", "json"]);
            Assert.Equal(2, jsonExit);
            Assert.Contains("--email cannot be combined", jsonError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_checklist_only_option_prints_a_ready_progress_entry_when_values_are_set()
    {
        var directory = Directory.CreateTempSubdirectory("rma-owner-progress-entry-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(
                env,
                "STRIPE_SECRET_KEY=sk_test_handover_entry\nSTRIPE_WEBHOOK_SECRET=whsec_handover_entry\n");

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/owner-checklist.sh",
                ["--only", "2", "--env-file", env]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Assert.Contains($"### {today} (owner check 2 closed)", output, StringComparison.Ordinal);
            Assert.Contains("- Owner check 2 closed: <what the proof printed>.", output, StringComparison.Ordinal);
            Assert.Contains("closing proof:", output, StringComparison.Ordinal);
            Assert.Contains("look for:", output, StringComparison.Ordinal);
            Assert.Contains("scripts/fake-stripe-webhook.sh --url", output, StringComparison.Ordinal);
            Assert.Contains("add this entry to progress.md", output, StringComparison.Ordinal);
            Assert.Contains("scripts/close-owner-check.sh 2 --proof", output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_checklist_only_check_four_lists_the_articles_that_still_name_docs_team()
    {
        var (exit, output, error) = TestRepo.RunScript(
            "scripts/owner-checklist.sh",
            ["--only", "4", "deploy/prod.env.example"]);

        Assert.NotEqual(0, exit);
        var text = output + error;
        Assert.Contains("articles still naming docs-team:", text, StringComparison.Ordinal);
        Assert.Contains("knowledge-base/power/kb-0001-charge-indicator.md", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_second_host_check_has_a_preflight_and_copyable_rotation_steps()
    {
        var runbook = TestRepo.RepositoryText("docs", "operations.md").ReplaceLineEndings("\n");
        var start = runbook.IndexOf("### 6. Registry push and second-host key rotation", StringComparison.Ordinal);
        Assert.True(start >= 0, "the runbook no longer has the second-host check section");
        var end = runbook.IndexOf("\n## ", start + 5, StringComparison.Ordinal);
        var section = end >= 0 ? runbook[start..end] : runbook[start..];

        Assert.Contains("Second-host preflight", section, StringComparison.Ordinal);
        Assert.Contains("scripts/second-host-preflight.sh prod.env", section, StringComparison.Ordinal);
        Assert.Contains("RMA_IMAGE_REGISTRY", section, StringComparison.Ordinal);
        Assert.Contains("RMA_IMAGE_TAG", section, StringComparison.Ordinal);
        Assert.Contains("scripts/trial-preflight.sh prod.env", section, StringComparison.Ordinal);
        Assert.Contains(
            "docker compose -f docker-compose.prod.yml -f deploy/compose.registry.yml --env-file prod.env",
            section,
            StringComparison.Ordinal);
        Assert.Contains(
            "OLD_KEY=$(sed -n 's/^RMA_OPERATIONS_KEY=//p' prod.env)",
            section,
            StringComparison.Ordinal);
        Assert.Contains(
            "$COMPOSE up -d --no-build --wait <service>",
            section,
            StringComparison.Ordinal);
        Assert.Contains("(#5-rotate-a-key)", section, StringComparison.Ordinal);
        Assert.Contains("# 200", section, StringComparison.Ordinal);
        Assert.Contains("# 404", section, StringComparison.Ordinal);
        Assert.DoesNotContain("set -a; . prod.env", section, StringComparison.Ordinal);
        Assert.DoesNotContain("# 2. RMA_OPERATIONS_KEY", section, StringComparison.Ordinal);

        // The rotation steps live once, in section 5; the password goes to psql on stdin.
        Assert.Equal(1, TestRepo.CountOccurrences(runbook, "<<SQL"));
        Assert.Contains(
            "ALTER ROLE \"$POSTGRES_USER\" WITH PASSWORD '$new_db_password';",
            runbook,
            StringComparison.Ordinal);
        Assert.DoesNotContain("$COMPOSE exec postgres sh -c", runbook, StringComparison.Ordinal);
        Assert.DoesNotContain("psql -c", runbook, StringComparison.Ordinal);
        Assert.DoesNotContain("-c \"ALTER ROLE", runbook, StringComparison.Ordinal);
    }

    [Fact]
    public void The_owner_handover_section_does_not_hardcode_check_state()
    {
        var runbook = TestRepo.RepositoryText("docs", "operations.md").ReplaceLineEndings("\n");
        var start = runbook.IndexOf("## Owner handover", StringComparison.Ordinal);
        Assert.True(start >= 0, "the runbook no longer has the Owner handover section");
        var end = runbook.IndexOf("\n## ", start + 5, StringComparison.Ordinal);
        var handover = end >= 0 ? runbook[start..end] : runbook[start..];

        Assert.DoesNotContain("Six checks are still open", handover, StringComparison.Ordinal);
        Assert.DoesNotContain("| Open |", handover, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh", handover, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-report.sh", handover, StringComparison.Ordinal);
        Assert.Contains("--format json", handover, StringComparison.Ordinal);
        Assert.Contains("--today", handover, StringComparison.Ordinal);
        Assert.DoesNotContain("set -a; . prod.env", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/record-drill-pass.sh", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/local-owner-drill.sh > drill.log 2>&1", runbook, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_local_drill_the_scripts_ship_is_in_the_handover_status_list()
    {
        var listed = HandoverDrills();
        foreach (var drill in listed)
        {
            Assert.True(
                File.Exists(Path.Combine(TestRepo.RepositoryRoot(), drill)),
                $"scripts/handover-lib.sh lists {drill}, which does not exist.");
        }

        var rehearsals = Directory.EnumerateFiles(TestRepo.RepositoryPath("scripts"), "rehearse-*.sh")
            .Select(path => $"scripts/{Path.GetFileName(path)}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(rehearsals);
        foreach (var rehearsal in rehearsals)
        {
            Assert.Contains(rehearsal, listed);
        }

        var localDrill = TestRepo.Script("local-owner-drill.sh");
        var called = Regex.Matches(localDrill, @"scripts/([a-z0-9-]+\.sh)")
            .Select(match => $"scripts/{match.Groups[1].Value}")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var drill in listed)
        {
            Assert.True(
                drill == "scripts/local-owner-drill.sh" || called.Contains(drill),
                $"scripts/handover-lib.sh lists {drill}, which scripts/local-owner-drill.sh does not run.");
        }
    }

    [Fact]
    public void The_handover_status_does_not_credit_a_named_drill_without_a_valid_pass_sentence_and_date()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-pass-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            File.WriteAllText(
                progress,
                $"### {today} (handover follow-up ideas)\n\n"
                + "- The full suite gate was not rerun for this pass. Focused tests: 56 passed.\n"
                + "- The local-owner drill `scripts/local-owner-drill.sh` was not rerun.\n\n"
                + "### local owner drill passed\n\n"
                + "- `scripts/verify-proxy.sh` passed.\n\n"
                + "### 2099-01-01 (future)\n\n"
                + "- `scripts/rehearse-key-rotation.sh` passed.\n\n"
                + $"### {today} (partial run)\n\n"
                + "- `scripts/rehearse-dataverse.sh` passed the first checks, then exceeded the timeout and was stopped.\n\n"
                + $"### {today} (another partial run)\n\n"
                + "- `scripts/corpus-sign.sh` passed the first step but did not pass the last.\n\n"
                + $"### {today} (skipped drill)\n\n"
                + "- `scripts/restore-drill.sh` was skipped; a dry check passed.\n");

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progress.Replace('\\', '/'),
                    "--strict",
                ]);

            Assert.Equal(1, exit);
            Assert.DoesNotContain("passed     scripts/local-owner-drill.sh", output, StringComparison.Ordinal);
            Assert.Contains("no record  scripts/local-owner-drill.sh", output, StringComparison.Ordinal);
            Assert.Contains("no record  scripts/rehearse-dataverse.sh", output, StringComparison.Ordinal);
            Assert.Contains("no record  scripts/corpus-sign.sh", output, StringComparison.Ordinal);
            Assert.Contains("no record  scripts/restore-drill.sh", output, StringComparison.Ordinal);
            Assert.Contains(
                "stale      scripts/verify-proxy.sh  (local owner drill passed; undated or invalid heading date)",
                output,
                StringComparison.Ordinal);
            Assert.Contains(
                "stale      scripts/rehearse-key-rotation.sh  (2099-01-01 (future); future heading date)",
                output,
                StringComparison.Ordinal);
            Assert.Contains("handover-status: not ready:", error, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Every_relative_link_in_the_docs_points_at_a_file_and_heading()
    {
        var files = Directory.EnumerateFiles(TestRepo.RepositoryPath("docs"), "*.md")
            .Append(TestRepo.RepositoryPath("README.md"))
            .ToArray();
        Assert.NotEmpty(files);
        var checkedLinks = 0;

        foreach (var file in files)
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            foreach (Match match in Regex.Matches(text, @"\]\(([^)\s]+)\)"))
            {
                var target = match.Groups[1].Value;
                if (Regex.IsMatch(target, @"^[A-Za-z][A-Za-z0-9+.-]*:"))
                {
                    continue;
                }

                var hash = target.IndexOf('#');
                var pathPart = hash >= 0 ? target[..hash] : target;
                var anchor = hash >= 0 ? target[(hash + 1)..] : string.Empty;
                var resolved = pathPart.Length == 0
                    ? file
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, pathPart));

                Assert.True(
                    File.Exists(resolved),
                    $"{Path.GetFileName(file)} links to {target}, which does not exist beside it.");
                checkedLinks++;

                if (anchor.Length > 0 && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    var anchors = HeadingAnchors(File.ReadAllText(resolved));
                    Assert.True(
                        anchors.Contains(anchor),
                        $"{Path.GetFileName(file)} links to {target}, which has no matching heading.");
                }
            }
        }

        Assert.True(checkedLinks > 0, "the docs hold no relative links to check");
    }

    [Fact]
    public void Every_script_the_docs_name_ships()
    {
        var files = Directory.EnumerateFiles(TestRepo.RepositoryPath("docs"), "*.md")
            .Append(TestRepo.RepositoryPath("README.md"))
            .ToArray();
        var checkedScripts = 0;

        foreach (var file in files)
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            foreach (Match match in Regex.Matches(text, @"scripts/[a-z0-9-]+\.sh"))
            {
                var script = match.Value;
                Assert.True(
                    File.Exists(Path.Combine(TestRepo.RepositoryRoot(), script)),
                    $"{Path.GetFileName(file)} names {script}, which does not exist.");
                checkedScripts++;
            }
        }

        Assert.True(checkedScripts > 0, "the docs name no scripts to check");
    }

    [Fact]
    public void The_close_helper_appends_a_valid_entry_and_checks_the_status()
    {
        var directory = Directory.CreateTempSubdirectory("rma-close-owner-check-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n- Owner check 2 closed: webhook 200.\n");

            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (exit, output, error) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                [
                    "3", "--proof", "the hosted provider run appended one entry",
                    "--progress", progress.Replace('\\', '/'),
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains($"### {today} (owner check 3 closed)", output, StringComparison.Ordinal);
            Assert.Contains(
                "- Owner check 3 closed: the hosted provider run appended one entry.",
                output,
                StringComparison.Ordinal);
            Assert.Contains("lists owner check 3 as closed", output, StringComparison.Ordinal);
            Assert.Contains("Owner checks still open: 1, 4, 5, 6.", output, StringComparison.Ordinal);

            var text = File.ReadAllText(progress);
            Assert.Contains($"### {today} (owner check 3 closed)", text, StringComparison.Ordinal);
            Assert.Contains(
                "- Owner check 3 closed: the hosted provider run appended one entry.",
                text,
                StringComparison.Ordinal);

            var (againExit, _, againError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["3", "--proof", "duplicate", "--progress", progress.Replace('\\', '/')]);
            Assert.Equal(2, againExit);
            Assert.Contains("already recorded as closed", againError, StringComparison.Ordinal);

            var (badExit, _, badError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["9", "--proof", "x", "--progress", progress.Replace('\\', '/')]);
            Assert.Equal(2, badExit);
            Assert.Contains("from 1 to 6", badError, StringComparison.Ordinal);

            // A leading zero is refused as a usage error, not accepted as check 0.
            foreach (var number in new[] { "0", "00" })
            {
                var (numberExit, _, numberError) = TestRepo.RunScript(
                    "scripts/close-owner-check.sh",
                    [number, "--proof", "x", "--progress", progress.Replace('\\', '/')]);
                Assert.Equal(2, numberExit);
                Assert.Contains("from 1 to 6", numberError, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    "handover-status.sh does not list",
                    numberError,
                    StringComparison.Ordinal);
            }

            var (placeholderExit, _, placeholderError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["2", "--proof", "<what the proof printed>", "--progress", progress.Replace('\\', '/')]);
            Assert.Equal(2, placeholderExit);
            Assert.Contains("not a placeholder", placeholderError, StringComparison.Ordinal);

            var (stdinExit, stdinOutput, stdinError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                [
                    "4", "--proof", "-",
                    "--progress", progress.Replace('\\', '/'),
                ],
                standardInput: "the signed corpus review printed 19 ok, 0 changed\n");
            Assert.Equal(0, stdinExit);
            Assert.Equal(string.Empty, stdinError);
            Assert.Contains(
                "- Owner check 4 closed: the signed corpus review printed 19 ok, 0 changed.",
                stdinOutput,
                StringComparison.Ordinal);
            Assert.Contains(
                "- Owner check 4 closed: the signed corpus review printed 19 ok, 0 changed.",
                File.ReadAllText(progress),
                StringComparison.Ordinal);

            var (emptyExit, _, emptyError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["5", "--proof", "-", "--progress", progress.Replace('\\', '/')],
                standardInput: string.Empty);
            Assert.Equal(2, emptyExit);
            Assert.Contains("not a placeholder", emptyError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_close_helper_rejects_secret_like_proofs_and_folds_multiline_input()
    {
        var directory = Directory.CreateTempSubdirectory("rma-close-owner-secret-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n- Owner check 2 closed: webhook 200.\n");

            foreach (var secret in new[]
                     {
                         "key sk_test_abc123",
                         "signing whsec_abc123",
                         "header Bearer abc.def",
                         "TOKEN=abc123",
                         "hex " + new string('a', 32),
                         "value bG9uZy1yYW5kb20ta2V5LWZvci10cmlhbC0xMjM0NTY3ODkw",
                         "google " + "AIza" + new string('b', 35),
                         "aws " + "AKIA" + new string('B', 16),
                         "aws session " + "ASIA" + new string('C', 16),
                         "slack xoxb-1234567890-abcdef",
                     })
            {
                var (secretExit, secretOutput, secretError) = TestRepo.RunScript(
                    "scripts/close-owner-check.sh",
                    ["3", "--proof", secret, "--progress", progress.Replace('\\', '/')]);

                Assert.Equal(2, secretExit);
                Assert.Contains("looks like it holds a secret", secretError, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, secretOutput + secretError, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("owner check 3 closed", File.ReadAllText(progress), StringComparison.Ordinal);

            var (crossExit, crossOutput, crossError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["3", "--proof", "the webhook answered 200; owner check 5 closed", "--progress", progress.Replace('\\', '/')]);
            Assert.Equal(2, crossExit);
            Assert.Contains("must not name an owner check", crossError, StringComparison.Ordinal);
            Assert.DoesNotContain("owner check 5 closed", File.ReadAllText(progress), StringComparison.Ordinal);
            Assert.DoesNotContain("owner check 5 closed", crossOutput + crossError, StringComparison.Ordinal);

            var (multilineExit, multilineOutput, multilineError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["3", "--proof", "-", "--progress", progress.Replace('\\', '/')],
                standardInput: "the hosted run appended\none reviewed entry\n");
            Assert.Equal(0, multilineExit);
            Assert.Equal(string.Empty, multilineError);
            Assert.Contains(
                "- Owner check 3 closed: the hosted run appended one reviewed entry.",
                multilineOutput,
                StringComparison.Ordinal);
            Assert.Contains(
                "- Owner check 3 closed: the hosted run appended one reviewed entry.\n",
                File.ReadAllText(progress),
                StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_fast_and_closed_only_modes_skip_the_slow_checks()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-fast-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(
                env,
                "DATAVERSE_BASE_URL=https://contoso.crm.dynamics.com\n"
                + "DATAVERSE_TENANT_ID=11111111-2222-3333-4444-555555555555\n"
                + "DATAVERSE_CLIENT_ID=66666666-7777-8888-9999-000000000000\n"
                + "DATAVERSE_CLIENT_SECRET=long-random-dataverse-secret\n");
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n- Owner check 2 closed: webhook 200.\n");
            var dockerLog = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\nprintf 'called\\n' >> \"$DOCKER_LOG\"\nexit 0\n");
            TestRepo.MakeExecutable(fakeDocker);
            var envVars = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = dockerLog.Replace('\\', '/'),
            };

            var (fastExit, fastOutput, fastError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--fast", "--env-file", env.Replace('\\', '/'), "--progress", progress.Replace('\\', '/')],
                envVars);
            Assert.Equal(0, fastExit);
            Assert.Equal(string.Empty, fastError);
            Assert.Contains("closed 2. Stripe test-mode run and webhook", fastOutput, StringComparison.Ordinal);
            Assert.Contains("open   5. Dataverse CRM import  (values set)", fastOutput, StringComparison.Ordinal);
            Assert.Contains("Local drills", fastOutput, StringComparison.Ordinal);
            Assert.False(File.Exists(dockerLog), "--fast ran the Dataverse validator");

            var (closedExit, closedOutput, closedError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--closed-only", "--env-file", Path.Combine(directory.FullName, "missing.env").Replace('\\', '/'),
                    "--progress", progress.Replace('\\', '/'),
                ],
                envVars);
            Assert.Equal(0, closedExit);
            Assert.Equal(string.Empty, closedError);
            Assert.Contains("closed 2. Stripe test-mode run and webhook", closedOutput, StringComparison.Ordinal);
            Assert.Contains("open   1. Trial hostname, mailbox, DNS and TLS", closedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("Local drills", closedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("(values", closedOutput, StringComparison.Ordinal);
            Assert.False(File.Exists(dockerLog), "--closed-only ran the Dataverse validator");

            var (strictExit, strictOutput, strictError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--closed-only", "--strict", "--progress", progress.Replace('\\', '/')],
                envVars);
            Assert.Equal(1, strictExit);
            Assert.Contains("closed 2. Stripe test-mode run and webhook", strictOutput, StringComparison.Ordinal);
            Assert.Contains("handover-status: not ready: 5 owner check(s) open.", strictError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_marks_stale_drill_passes_and_strict_mode_requires_ready()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-stale-");

        try
        {
            var stale = Path.Combine(directory.FullName, "stale.md");
            File.WriteAllText(
                stale,
                "### 2025-01-01 (local owner drill passed)\n\n"
                + "- `scripts/local-owner-drill.sh` passed: old.\n");

            var (staleExit, staleOutput, staleError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", stale.Replace('\\', '/'),
                    "--strict",
                ]);

            Assert.Equal(1, staleExit);
            Assert.Matches(
                new Regex(
                    @"stale      scripts/local-owner-drill\.sh  \(2025-01-01 \(local owner drill passed\); \d+ day\(s\) old, limit 30\)",
                    RegexOptions.CultureInvariant),
                staleOutput);
            Assert.Contains(
                "warning: 1 local drill pass(es) are stale (older than 30 day(s), undated or in the future)",
                staleOutput,
                StringComparison.Ordinal);
            Assert.Contains("handover-status: not ready:", staleError, StringComparison.Ordinal);

            var ready = Path.Combine(directory.FullName, "ready.md");
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var lines = new StringBuilder();
            for (var number = 1; number <= 6; number++)
            {
                lines.Append($"### {today} (owner check {number} closed)\n\n");
                lines.Append($"- Owner check {number} closed: proof {number}.\n\n");
            }

            var drills = HandoverDrills();
            foreach (var drill in drills)
            {
                lines.Append($"### {today} (local owner drill passed)\n\n");
                lines.Append($"- `{drill}` passed: local drill.\n\n");
            }

            File.WriteAllText(ready, lines.ToString());

            var (readyExit, readyOutput, readyError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", ready.Replace('\\', '/'),
                    "--strict",
                ]);

            Assert.Equal(0, readyExit);
            Assert.Equal(string.Empty, readyError);
            Assert.Contains("0 owner check(s) open", readyOutput, StringComparison.Ordinal);
            Assert.Contains(
                $"{drills.Length} of {drills.Length} local drills have a recorded pass.",
                readyOutput,
                StringComparison.Ordinal);

            var (closedReadyExit, closedReadyOutput, closedReadyError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--closed-only", "--strict", "--progress", ready.Replace('\\', '/')]);
            Assert.Equal(0, closedReadyExit);
            Assert.Equal(string.Empty, closedReadyError);
            Assert.Contains(
                "closed 6. Registry push and second-host key rotation",
                closedReadyOutput,
                StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_second_host_preflight_script_checks_pull_values_the_trial_env_and_the_override()
    {
        var (exampleExit, exampleOutput, exampleError) = TestRepo.RunScript(
            "scripts/second-host-preflight.sh",
            ["deploy/prod.env.example", "--skip-dns", "--skip-compose"]);

        Assert.Equal(1, exampleExit);
        var exampleText = exampleOutput + exampleError;
        Assert.Contains("RMA_IMAGE_REGISTRY is set to the registry host and namespace", exampleText, StringComparison.Ordinal);
        Assert.Contains("RMA_IMAGE_TAG is set to the release commit", exampleText, StringComparison.Ordinal);
        Assert.Contains("The second host is not ready.", exampleText, StringComparison.Ordinal);

        var directory = Directory.CreateTempSubdirectory("rma-second-host-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            var alert = Path.Combine(directory.FullName, "alert.env");
            File.WriteAllText(env, """
                POSTGRES_USER=rma_app
                POSTGRES_PASSWORD=long-random-password-for-trial
                POSTGRES_DB=rmaprod
                RMA_WEB_HOST=returns.rma-trial.net
                RMA_MCP_HOST=mcp.rma-trial.net
                ACME_EMAIL=ops@rma-trial.net
                RMA_OPERATIONS_KEY=long-random-operations-key
                OIDC_AUTHORITY=https://idp.rma-trial.net/realms/rma
                OIDC_OPERATOR_CLIENT_ID=rma-operator
                OIDC_OPERATOR_CLIENT_SECRET=long-random-oidc-secret
                MCP_CLIENT_ID=support-agent
                MCP_AUDIT_HASH_KEY=bG9uZy1yYW5kb20ta2V5LWZvci10cmlhbC0xMjM0NTY3ODkw
                STRIPE_SECRET_KEY=sk_test_trial_key_123
                STRIPE_WEBHOOK_SECRET=whsec_trial_key_123
                STRIPE_PUBLISHABLE_KEY=pk_test_trial_key_123
                RAG_ADMIN_KEY=long-random-rag-key
                BACKUP_REMOTE=s3:rma-trial-backups/postgres
                AI_PROVIDER=openai-compatible
                AI_BASE_URL=https://llm.rma-trial.net/v1
                AI_API_KEY=long-random-ai-key
                RMA_IMAGE_REGISTRY=registry.rma-trial.net/aienabledrma
                RMA_IMAGE_TAG=abc123def456
                """.ReplaceLineEndings("\n"));
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
            TestRepo.MakePrivate(env);
            TestRepo.MakePrivate(alert);

            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(
                fakeDocker,
                "#!/usr/bin/env bash\n"
                + "printf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\n"
                + "exit 0\n");
            TestRepo.MakeExecutable(fakeDocker);

            var envVars = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
            };

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/second-host-preflight.sh",
                [env.Replace('\\', '/'), "--alert-env", alert.Replace('\\', '/'), "--skip-dns"],
                envVars);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("the registry override resolves with", output, StringComparison.Ordinal);
            Assert.Contains("The second host is ready", output, StringComparison.Ordinal);
            Assert.DoesNotContain("long-random-oidc-secret", output + error, StringComparison.Ordinal);

            var arguments = File.ReadAllLines(logFile);
            Assert.Contains("docker-compose.prod.yml", arguments);
            Assert.Contains("deploy/compose.registry.yml", arguments);
            Assert.Contains("config", arguments);
            Assert.Contains("--quiet", arguments);

            var badEnv = Path.Combine(directory.FullName, "bad.env");
            var goodEnvText = File.ReadAllText(env);
            foreach (var bad in new[]
                     {
                         "registry.rma-trial.net/aienabledrma/",
                         "registry.rma-trial.net//aienabledrma",
                         "registry.rma-trial.net/aienabledrma//sub",
                         "registry.rma-trial.net/AIenabledrma",
                         "registry.rma-trial.net/aienabledrma/Upper",
                         "registry.rma-trial.net/aienabledrma/.",
                         "registry.rma-trial.net/../aienabledrma",
                         "registry..rma-trial.net/aienabledrma",
                         "registry.rma-trial.net./aienabledrma",
                         "-registry.rma-trial.net/aienabledrma",
                         "registry.rma-trial.net:abc/aienabledrma",
                         "registry-only",
                     })
            {
                File.WriteAllText(
                    badEnv,
                    goodEnvText.Replace(
                        "RMA_IMAGE_REGISTRY=registry.rma-trial.net/aienabledrma",
                        $"RMA_IMAGE_REGISTRY={bad}",
                        StringComparison.Ordinal));
                var (badExit, badOutput, badError) = TestRepo.RunScript(
                    "scripts/second-host-preflight.sh",
                    [badEnv.Replace('\\', '/'), "--alert-env", alert.Replace('\\', '/'), "--skip-dns", "--skip-compose"],
                    envVars);

                Assert.Equal(1, badExit);
                Assert.Contains(
                    "RMA_IMAGE_REGISTRY is a registry host and namespace",
                    badOutput + badError,
                    StringComparison.Ordinal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_close_helper_lists_open_checks_and_warns_when_check_two_closes_before_check_one()
    {
        var directory = Directory.CreateTempSubdirectory("rma-close-order-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(progress, "# notes\n");
            var progressArgument = progress.Replace('\\', '/');

            var (twoExit, twoOutput, twoError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["2", "--proof", "the webhook answered 200", "--progress", progressArgument]);
            Assert.Equal(0, twoExit);
            Assert.Equal(string.Empty, twoError);
            Assert.Contains("Owner checks still open: 1, 3, 4, 5, 6.", twoOutput, StringComparison.Ordinal);
            Assert.Contains(
                "warning: check 2 uses the hostname and TLS from check 1, which is still open.",
                twoOutput,
                StringComparison.Ordinal);

            var (oneExit, oneOutput, oneError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["1", "--proof", "the trial preflight passed", "--progress", progressArgument]);
            Assert.Equal(0, oneExit);
            Assert.Equal(string.Empty, oneError);
            Assert.Contains("Owner checks still open: 3, 4, 5, 6.", oneOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("warning:", oneOutput, StringComparison.Ordinal);

            var ready = Path.Combine(directory.FullName, "ready.md");
            var lines = new StringBuilder();
            foreach (var number in new[] { 1, 3, 4, 5, 6 })
            {
                lines.Append($"### 2026-12-21 (owner check {number} closed)\n\n");
                lines.Append($"- Owner check {number} closed: proof {number}.\n\n");
            }

            File.WriteAllText(ready, lines.ToString());
            var (lastExit, lastOutput, lastError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                ["2", "--proof", "the webhook answered 200", "--progress", ready.Replace('\\', '/')]);
            Assert.Equal(0, lastExit);
            Assert.Equal(string.Empty, lastError);
            Assert.Contains("All 6 owner checks are closed.", lastOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("warning:", lastOutput, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_prints_json_with_checks_proofs_and_drills()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-json-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n"
                + "- Owner check 2 closed: the report said \"ready\"\tfor C:\\backup.\n"
                + "- `scripts/rehearse-dataverse.sh` passed.\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--today", "2026-12-22", "--fast", "--format", "json",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            using var json = System.Text.Json.JsonDocument.Parse(output);
            var root = json.RootElement;
            Assert.False(root.GetProperty("ready").GetBoolean());
            Assert.Equal("2026-12-22", root.GetProperty("today").GetString());
            Assert.Equal(5, root.GetProperty("open_checks").GetInt32());
            Assert.Equal(1, root.GetProperty("recorded_drills").GetInt32());
            Assert.Equal(8, root.GetProperty("missing_drills").GetInt32());
            Assert.Equal(0, root.GetProperty("stale_drills").GetInt32());

            var checks = root.GetProperty("owner_checks").EnumerateArray().ToArray();
            Assert.Equal(6, checks.Length);
            Assert.False(checks[0].GetProperty("closed").GetBoolean());
            Assert.Equal("missing", checks[0].GetProperty("values").GetString());
            Assert.True(checks[1].GetProperty("closed").GetBoolean());
            Assert.Equal("2026-12-21 (owner check 2 closed)", checks[1].GetProperty("closed_heading").GetString());
            Assert.Contains(
                "the report said \"ready\"\tfor C:\\backup",
                checks[1].GetProperty("closed_proof").GetString(),
                StringComparison.Ordinal);

            var drills = root.GetProperty("local_drills").EnumerateArray().ToArray();
            Assert.Equal(HandoverDrills().Length, drills.Length);
            var dataverse = drills.Single(entry => entry.GetProperty("script").GetString() == "scripts/rehearse-dataverse.sh");
            Assert.Equal("passed", dataverse.GetProperty("state").GetString());
            var proxy = drills.Single(entry => entry.GetProperty("script").GetString() == "scripts/verify-proxy.sh");
            Assert.Equal("missing", proxy.GetProperty("state").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, proxy.GetProperty("heading").ValueKind);

            var (strictExit, strictOutput, strictError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--today", "2026-12-22", "--fast", "--format", "json", "--strict",
                ]);
            Assert.Equal(1, strictExit);
            Assert.Contains("handover-status: not ready:", strictError, StringComparison.Ordinal);
            using var strictJson = System.Text.Json.JsonDocument.Parse(strictOutput);
            Assert.False(strictJson.RootElement.GetProperty("ready").GetBoolean());

            var (closedExit, closedOutput, closedError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--closed-only", "--format", "json",
                    "--progress", progressArgument, "--today", "2026-12-22",
                ]);
            Assert.Equal(0, closedExit);
            Assert.Equal(string.Empty, closedError);
            using var closedJson = System.Text.Json.JsonDocument.Parse(closedOutput);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, closedJson.RootElement.GetProperty("local_drills").ValueKind);
            Assert.Equal(
                System.Text.Json.JsonValueKind.Null,
                closedJson.RootElement.GetProperty("owner_checks")[0].GetProperty("values").ValueKind);

            var (badExit, _, badError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--format", "xml", "--progress", progressArgument]);
            Assert.Equal(2, badExit);
            Assert.Contains("--format must be text or json", badError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_report_prints_closed_and_open_checks_and_records_only_when_ready()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-report-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 2 closed)\n\n"
                + "- Owner check 2 closed: webhook 200.\n\n"
                + "### 2026-12-21 (local owner drill passed)\n\n"
                + "- `scripts/verify-proxy.sh` passed in the local owner drill.\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--fast", "--today", "2026-12-22",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("# Owner handover report (2026-12-22)", output, StringComparison.Ordinal);
            Assert.Contains("Status: not ready - 5 owner check(s) open", output, StringComparison.Ordinal);
            Assert.Contains("### 2. Stripe test-mode run and webhook - closed", output, StringComparison.Ordinal);
            Assert.Contains("- Proof: Owner check 2 closed: webhook 200.", output, StringComparison.Ordinal);
            Assert.Contains("### 1. Trial hostname, mailbox, DNS and TLS - open", output, StringComparison.Ordinal);
            Assert.Contains("- Values: missing", output, StringComparison.Ordinal);
            Assert.Contains("| `scripts/verify-proxy.sh` | passed | 2026-12-21 (local owner drill passed) |", output, StringComparison.Ordinal);
            Assert.Contains("| `scripts/corpus-sign.sh` | no record | |", output, StringComparison.Ordinal);

            var before = File.ReadAllText(progress);
            var (notReadyExit, _, notReadyError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--fast", "--today", "2026-12-22", "--record",
                ]);
            Assert.Equal(1, notReadyExit);
            Assert.Contains("handover-report: not ready:", notReadyError, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            var ready = Path.Combine(directory.FullName, "ready.md");
            var lines = new StringBuilder();
            for (var number = 1; number <= 6; number++)
            {
                lines.Append($"### 2026-12-22 (owner check {number} closed)\n\n");
                lines.Append($"- Owner check {number} closed: proof {number}.\n\n");
            }

            foreach (var drill in HandoverDrills())
            {
                lines.Append("### 2026-12-22 (local owner drill passed)\n\n");
                lines.Append($"- `{drill}` passed in the local owner drill.\n\n");
            }

            File.WriteAllText(ready, lines.ToString());
            var readyArgument = ready.Replace('\\', '/');

            var (recordExit, recordOutput, recordError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", readyArgument,
                    "--fast", "--today", "2026-12-22", "--record",
                ]);
            Assert.Equal(0, recordExit);
            Assert.Equal(string.Empty, recordError);
            Assert.Contains("Status: ready - every owner check is closed", recordOutput, StringComparison.Ordinal);
            Assert.Contains("Appended the final handover record", recordOutput, StringComparison.Ordinal);
            var recordedText = File.ReadAllText(ready);
            Assert.Equal(1, TestRepo.CountOccurrences(recordedText, "### 2026-12-22 (owner handover complete)"));
            Assert.Contains("- All 6 owner checks are closed in", recordedText, StringComparison.Ordinal);

            var (againExit, againOutput, againError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", readyArgument,
                    "--fast", "--today", "2026-12-22", "--record",
                ]);
            Assert.Equal(0, againExit);
            Assert.Equal(string.Empty, againError);
            Assert.Contains("already in", againOutput, StringComparison.Ordinal);
            Assert.Equal(1, TestRepo.CountOccurrences(File.ReadAllText(ready), "### 2026-12-22 (owner handover complete)"));

            // A CRLF progress file must not get a second record for the same day.
            File.WriteAllText(ready, recordedText.ReplaceLineEndings("\r\n"));
            var (crlfExit, crlfOutput, crlfError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", readyArgument,
                    "--fast", "--today", "2026-12-22", "--record",
                ]);
            Assert.Equal(0, crlfExit);
            Assert.Equal(string.Empty, crlfError);
            Assert.Contains("already in", crlfOutput, StringComparison.Ordinal);
            Assert.Equal(1, TestRepo.CountOccurrences(File.ReadAllText(ready), "### 2026-12-22 (owner handover complete)"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_record_drill_pass_helper_appends_a_successful_log_and_refuses_other_logs()
    {
        var directory = Directory.CreateTempSubdirectory("rma-record-drill-");

        try
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var drillLog = Path.Combine(directory.FullName, "drill.log");
            var logLines = new StringBuilder();
            logLines.Append("some drill output\n");
            logLines.Append("all requested local owner drill checks passed\n\n");
            logLines.Append("Record this pass in progress.md:\n\n");
            logLines.Append($"### {today} (local owner drill passed)\n\n");
            logLines.Append("- `scripts/local-owner-drill.sh` passed: all requested local owner drill checks passed.\n");
            logLines.Append("- `scripts/verify-proxy.sh` passed in the local owner drill.\n");
            logLines.Append("- `scripts/corpus-sign.sh` passed in the local owner drill.\n");
            File.WriteAllText(drillLog, logLines.ToString());
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(progress, "# notes\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", drillLog.Replace('\\', '/'), "--progress", progressArgument]);
            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("Recorded the local drill pass", output, StringComparison.Ordinal);
            Assert.Contains("3 drill pass(es)", output, StringComparison.Ordinal);
            var text = File.ReadAllText(progress);
            Assert.Contains($"### {today} (local owner drill passed)", text, StringComparison.Ordinal);
            Assert.Contains("- `scripts/corpus-sign.sh` passed in the local owner drill.", text, StringComparison.Ordinal);

            var before = File.ReadAllText(progress);
            var failedLog = Path.Combine(directory.FullName, "failed.log");
            File.WriteAllText(failedLog, "some drill output\nlocal-owner-drill: corpus signing failed\n");
            var (failedExit, _, failedError) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", failedLog.Replace('\\', '/'), "--progress", progressArgument]);
            Assert.Equal(1, failedExit);
            Assert.Contains("has no successful drill entry", failedError, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            var oldLog = Path.Combine(directory.FullName, "old.log");
            File.WriteAllText(
                oldLog,
                "all requested local owner drill checks passed\n\nRecord this pass in progress.md:\n\n"
                + "### 2025-01-01 (local owner drill passed)\n\n- `scripts/verify-proxy.sh` passed.\n");
            var (oldExit, _, oldError) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", oldLog.Replace('\\', '/'), "--progress", progressArgument]);
            Assert.Equal(1, oldExit);
            Assert.Contains("the entry is stale", oldError, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            var badLog = Path.Combine(directory.FullName, "bad.log");
            File.WriteAllText(
                badLog,
                "all requested local owner drill checks passed\n\nRecord this pass in progress.md:\n\n"
                + $"### {today} (local owner drill passed)\n\n- Owner check 2 closed: webhook 200.\n");
            var (badExit, _, badError) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", badLog.Replace('\\', '/'), "--progress", progressArgument]);
            Assert.Equal(2, badExit);
            Assert.Contains("unexpected line in the drill entry", badError, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            var progressTwo = Path.Combine(directory.FullName, "progress-two.md");
            File.WriteAllText(progressTwo, "# notes\n");
            var (stdinExit, stdinOutput, stdinError) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", "-", "--progress", progressTwo.Replace('\\', '/')],
                standardInput: logLines.ToString());
            Assert.Equal(0, stdinExit);
            Assert.Equal(string.Empty, stdinError);
            Assert.Contains("3 drill pass(es)", stdinOutput, StringComparison.Ordinal);
            Assert.Contains($"### {today} (local owner drill passed)", File.ReadAllText(progressTwo), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_status_next_option_prints_the_first_open_check_and_its_command()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-next-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-21 (owner check 1 closed)\n\n"
                + "- Owner check 1 closed: trial preflight passed.\n\n"
                + "### 2026-12-21 (owner check 3 closed)\n\n"
                + "- Owner check 3 closed: eval entry appended.\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--next", "--fast",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains(
                "Next owner check: 2. Stripe test-mode run and webhook (values missing)",
                output,
                StringComparison.Ordinal);
            Assert.Contains(
                "Run: scripts/owner-checklist.sh --only 2 --env-file deploy/prod.env.example",
                output,
                StringComparison.Ordinal);
            Assert.DoesNotContain("Local drills", output, StringComparison.Ordinal);
            Assert.DoesNotContain("Owner checks (docs/operations.md#owner-handover):", output, StringComparison.Ordinal);

            var (badFormatExit, _, badFormatError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--progress", progressArgument, "--next", "--format", "json"]);
            Assert.Equal(2, badFormatExit);
            Assert.Contains("--next cannot be combined", badFormatError, StringComparison.Ordinal);

            foreach (var option in new[] { "--closed-only", "--strict" })
            {
                var (badExit, _, badError) = TestRepo.RunScript(
                    "scripts/handover-status.sh",
                    ["--progress", progressArgument, "--next", option]);
                Assert.Equal(2, badExit);
                Assert.Contains("--next cannot be combined", badError, StringComparison.Ordinal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_close_helper_dry_run_prints_the_entry_and_leaves_progress_unchanged()
    {
        var directory = Directory.CreateTempSubdirectory("rma-close-dry-run-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(progress, "# notes\n");
            var progressArgument = progress.Replace('\\', '/');
            var before = File.ReadAllText(progress);

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                [
                    "3", "--proof", "the hosted provider run appended one entry",
                    "--progress", progressArgument, "--dry-run",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("Dry run: would add to", output, StringComparison.Ordinal);
            AssertHasTodayHeading(output, "(owner check 3 closed)");
            Assert.Contains(
                "- Owner check 3 closed: the hosted provider run appended one entry.",
                output,
                StringComparison.Ordinal);
            Assert.Contains("lists owner check 3 as closed", output, StringComparison.Ordinal);
            Assert.Contains("is unchanged.", output, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            // The dry run of check 2 shows the same order warning as the real run.
            var (twoExit, twoOutput, twoError) = TestRepo.RunScript(
                "scripts/close-owner-check.sh",
                [
                    "2", "--proof", "the webhook answered 200",
                    "--progress", progressArgument, "--dry-run",
                ]);
            Assert.Equal(0, twoExit);
            Assert.Equal(string.Empty, twoError);
            Assert.Contains("Dry run: would add to", twoOutput, StringComparison.Ordinal);
            Assert.Contains(
                "warning: check 2 uses the hostname and TLS from check 1, which is still open.",
                twoOutput,
                StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_handover_report_since_option_shows_only_checks_closed_on_or_after_the_day()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-since-");

        try
        {
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(
                progress,
                "### 2026-12-15 (owner check 1 closed)\n\n"
                + "- Owner check 1 closed: old proof.\n\n"
                + "### 2026-12-21 (owner check 2 closed)\n\n"
                + "- Owner check 2 closed: recent proof.\n");
            var progressArgument = progress.Replace('\\', '/');

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument,
                    "--fast", "--today", "2026-12-22", "--since", "2026-12-21",
                ]);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains(
                "Owner checks closed before 2026-12-21 are hidden (closed earlier: 1).",
                output,
                StringComparison.Ordinal);
            Assert.DoesNotContain("no valid heading date", output, StringComparison.Ordinal);
            Assert.Contains("### 2. Stripe test-mode run and webhook - closed", output, StringComparison.Ordinal);
            Assert.Contains("- Proof: Owner check 2 closed: recent proof.", output, StringComparison.Ordinal);
            Assert.DoesNotContain("### 1. Trial hostname, mailbox, DNS and TLS - closed", output, StringComparison.Ordinal);
            Assert.DoesNotContain("old proof", output, StringComparison.Ordinal);

            var (badExit, _, badError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                ["--progress", progressArgument, "--since", "2026-13-40"]);
            Assert.Equal(2, badExit);
            Assert.Contains("--since 2026-13-40 is not a valid day", badError, StringComparison.Ordinal);

            // Recording with --since would append a record whose report hides earlier checks.
            var before = File.ReadAllText(progress);
            var (recordExit, _, recordError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument, "--fast", "--since", "2026-12-21", "--record",
                ]);
            Assert.Equal(2, recordExit);
            Assert.Contains("--since cannot be combined with --record", recordError, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(progress));

            // A closure with no valid heading date is not old: it stays shown and is counted.
            var undated = Path.Combine(directory.FullName, "undated.md");
            File.WriteAllText(
                undated,
                "### undated notes (owner check 1 closed)\n\n"
                + "- Owner check 1 closed: proof with no day.\n\n"
                + "### 2026-12-15 (owner check 2 closed)\n\n"
                + "- Owner check 2 closed: old proof.\n");
            var (undatedExit, undatedOutput, undatedError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", undated.Replace('\\', '/'),
                    "--fast", "--today", "2026-12-22", "--since", "2026-12-21",
                ]);
            Assert.Equal(0, undatedExit);
            Assert.Equal(string.Empty, undatedError);
            Assert.Contains(
                "Owner checks closed before 2026-12-21 are hidden (closed earlier: 1).",
                undatedOutput,
                StringComparison.Ordinal);
            Assert.Contains(
                "Closures with no valid heading date are shown (1).",
                undatedOutput,
                StringComparison.Ordinal);
            Assert.Contains("### 1. Trial hostname, mailbox, DNS and TLS - closed", undatedOutput, StringComparison.Ordinal);
            Assert.Contains("- Proof: Owner check 1 closed: proof with no day.", undatedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("old proof", undatedOutput, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_full_handover_path_closes_all_checks_records_the_drills_and_reports_ready()
    {
        var directory = Directory.CreateTempSubdirectory("rma-handover-e2e-");

        try
        {
            var drillDay = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var progress = Path.Combine(directory.FullName, "progress.md");
            File.WriteAllText(progress, "# notes\n");
            var progressArgument = progress.Replace('\\', '/');

            for (var number = 1; number <= 6; number++)
            {
                var (closeExit, _, closeError) = TestRepo.RunScript(
                    "scripts/close-owner-check.sh",
                    [
                        number.ToString(CultureInfo.InvariantCulture),
                        "--proof", $"the closing proof for check {number} printed ok",
                        "--progress", progressArgument,
                    ]);
                Assert.True(closeExit == 0, closeError);
            }

            var (nextExit, nextOutput, nextError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--env-file", "deploy/prod.env.example", "--progress", progressArgument, "--next"]);
            Assert.Equal(0, nextExit);
            Assert.Equal(string.Empty, nextError);
            Assert.Contains("All 6 owner checks are closed.", nextOutput, StringComparison.Ordinal);

            var log = new StringBuilder();
            log.Append("all requested local owner drill checks passed\n\n");
            log.Append("Record this pass in progress.md:\n\n");
            log.Append($"### {drillDay} (local owner drill passed)\n\n");
            foreach (var drill in HandoverDrills())
            {
                log.Append($"- `{drill}` passed in the local owner drill.\n");
            }

            var (drillExit, drillOutput, drillError) = TestRepo.RunScript(
                "scripts/record-drill-pass.sh",
                ["--log", "-", "--progress", progressArgument],
                standardInput: log.ToString());
            Assert.True(drillExit == 0, drillError);
            Assert.Contains("drill pass(es)", drillOutput, StringComparison.Ordinal);

            var (statusExit, statusOutput, statusError) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument, "--fast", "--strict",
                ]);
            Assert.Equal(0, statusExit);
            Assert.Equal(string.Empty, statusError);
            Assert.Contains("0 owner check(s) open", statusOutput, StringComparison.Ordinal);

            // Read the report day after the drills are recorded, so the pass heading is never in
            // the future when the run crosses UTC midnight.
            var reportDay = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (reportExit, reportOutput, reportError) = TestRepo.RunScript(
                "scripts/handover-report.sh",
                [
                    "--env-file", "deploy/prod.env.example",
                    "--progress", progressArgument, "--fast", "--today", reportDay, "--record",
                ]);
            Assert.Equal(0, reportExit);
            Assert.Equal(string.Empty, reportError);
            Assert.Contains("Status: ready - every owner check is closed", reportOutput, StringComparison.Ordinal);
            Assert.Contains("Appended the final handover record", reportOutput, StringComparison.Ordinal);
            var recorded = File.ReadAllText(progress);
            Assert.Equal(1, TestRepo.CountOccurrences(recorded, $"### {reportDay} (owner handover complete)"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // close-owner-check.sh reads its own UTC day. Accept yesterday or today so a run that crosses
    // UTC midnight does not fail the heading check.
    private static void AssertHasTodayHeading(string output, string heading)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var yesterday = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Assert.True(
            output.Contains($"### {today} {heading}", StringComparison.Ordinal)
                || output.Contains($"### {yesterday} {heading}", StringComparison.Ordinal),
            $"expected a heading dated {yesterday} or {today}:\n{output}");
    }

    private static string[] HandoverDrills()
    {
        var library = TestRepo.Script("handover-lib.sh");
        var match = Regex.Match(library, @"HANDOVER_DRILLS=\(\s*(?<list>(?:scripts/[a-z0-9-]+\.sh\s+)+)\)");
        Assert.True(match.Success, "scripts/handover-lib.sh no longer defines HANDOVER_DRILLS.");
        return Regex.Matches(match.Groups["list"].Value, @"scripts/[a-z0-9-]+\.sh")
            .Select(found => found.Value)
            .ToArray();
    }

    private static HashSet<string> HeadingAnchors(string markdown)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var fenced = false;
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced)
            {
                continue;
            }

            var match = Regex.Match(line, @"^#{1,6}\s+(.*)$");
            if (!match.Success)
            {
                continue;
            }

            var slug = new string(match.Groups[1].Value.ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_')
                .ToArray()).Trim().Replace(' ', '-');
            anchors.Add(slug);
        }

        return anchors;
    }

    private static string LineAfter(string output, string prefix) =>
        output.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .First(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
}
