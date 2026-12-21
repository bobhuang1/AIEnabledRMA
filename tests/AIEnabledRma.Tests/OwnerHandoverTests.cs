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
        Assert.Contains("STRIPE_SECRET_KEY (test-mode key sk_test_...)", text, StringComparison.Ordinal);
        Assert.Contains("STRIPE_WEBHOOK_SECRET (webhook endpoint signing secret whsec_...)", text, StringComparison.Ordinal);
        Assert.Contains("STRIPE_PUBLISHABLE_KEY must be empty or start pk_test_ for test mode", text, StringComparison.Ordinal);
        Assert.True(
            text.IndexOf("STRIPE_SECRET_KEY (test-mode key sk_test_...)", StringComparison.Ordinal)
                < text.IndexOf("STRIPE_WEBHOOK_SECRET (webhook endpoint signing secret whsec_...)", StringComparison.Ordinal));
        Assert.Contains("RMA_EVAL_AI_BASE_URL (https endpoint ending in /v1)", text, StringComparison.Ordinal);
        Assert.Contains("RMA_EVAL_AI_MODEL (the provider model id)", text, StringComparison.Ordinal);
        Assert.Contains("RMA_EVAL_AI_API_KEY (the provider bearer key)", text, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_BASE_URL (https://<org>.crm.dynamics.com)", text, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_TENANT_ID (Entra tenant ID)", text, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_CLIENT_ID (app registration client ID)", text, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_CLIENT_SECRET (app registration client secret)", text, StringComparison.Ordinal);
        Assert.Contains("REGISTRY_HOST (registry DNS name, without https://)", text, StringComparison.Ordinal);
        Assert.Contains("REGISTRY_USER (registry user name)", text, StringComparison.Ordinal);
        Assert.Contains("REGISTRY_TOKEN (registry push token or password)", text, StringComparison.Ordinal);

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
        Assert.Contains("STRIPE_SECRET_KEY (test-mode key sk_test_...)", text, StringComparison.Ordinal);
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
                """);
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");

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
                """);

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

        foreach (var drill in new[]
                 {
                     "scripts/verify-proxy.sh",
                     "scripts/local-owner-drill.sh",
                     "scripts/rehearse-key-rotation.sh",
                     "scripts/rehearse-local-registry.sh",
                     "scripts/rehearse-dataverse.sh",
                     "scripts/rehearse-stripe-api.sh",
                     "scripts/release-rehearsal.sh",
                     "scripts/restore-drill.sh",
                     "scripts/corpus-sign.sh",
                 })
        {
            Assert.Contains($"passed     {drill}", output, StringComparison.Ordinal);
        }

        Assert.Contains(
            "6 owner check(s) open (0 with values set); 9 of 9 local drills have a recorded pass.",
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

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/handover-status.sh",
                ["--env-file", "deploy/prod.env.example", "--progress", progress]);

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
        Assert.DoesNotContain("sk_test_", request, StringComparison.Ordinal);
        Assert.DoesNotContain("DATAVERSE_BASE_URL", request, StringComparison.Ordinal);
        Assert.DoesNotContain("REGISTRY_HOST", request, StringComparison.Ordinal);

        for (var number = 1; number <= 6; number++)
        {
            Assert.Contains($"### {number}.", runbook, StringComparison.Ordinal);
        }

        Assert.Contains("RMA_WEB_HOST", runbook, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_BASE_URL", runbook, StringComparison.Ordinal);
        Assert.Contains("Owner handover", readme, StringComparison.Ordinal);
        Assert.Contains("owner-request.md", readme, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh", readme, StringComparison.Ordinal);
        Assert.Contains("### Launch checklist", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/owner-checklist.sh", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/local-owner-drill.sh", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/handover-status.sh", runbook, StringComparison.Ordinal);

        var overrideText = TestRepo.RepositoryText("deploy", "compose.registry.yml");
        foreach (var image in new[] { "rma-web", "rma-mcp", "rma-rag", "rma-dbadmin" })
        {
            Assert.Contains(image, overrideText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Every_operations_md_anchor_link_in_the_docs_points_at_a_heading()
    {
        var anchors = HeadingAnchors(TestRepo.RepositoryText("docs", "operations.md"));
        var files = Directory.EnumerateFiles(TestRepo.RepositoryPath("docs"), "*.md")
            .Append(TestRepo.RepositoryPath("README.md"));

        foreach (var file in files)
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            foreach (Match match in Regex.Matches(text, @"operations\.md#([A-Za-z0-9_-]+)"))
            {
                var anchor = match.Groups[1].Value;
                Assert.True(
                    anchors.Contains(anchor),
                    $"{Path.GetFileName(file)} links to operations.md#{anchor}, which has no heading");
            }
        }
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
