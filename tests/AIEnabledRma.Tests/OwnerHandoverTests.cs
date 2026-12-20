using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AIEnabledRma.Tests;

/// <summary>
/// The owner handover has to be usable without an owner account: one checklist, a copyable request,
/// a launch checklist, and helpers that prove what they can locally. These tests run the scripts
/// with synthetic values and never contact a real provider, registry or host.
/// </summary>
public sealed class OwnerHandoverTests
{
    [Fact]
    public void The_checklist_lists_all_six_checks_with_the_first_missing_value_and_one_command_each()
    {
        var (exit, output, error) = Run("scripts/owner-checklist.sh", ["deploy/prod.env.example"]);

        Assert.NotEqual(0, exit);
        var text = output + error;
        Assert.Equal(6, CountOccurrences(text, "first missing:"));
        Assert.Contains("0 of 6 owner checks have their values set; 6 still open.", text, StringComparison.Ordinal);
        Assert.Contains("command: scripts/trial-preflight.sh deploy/prod.env.example", text, StringComparison.Ordinal);
        Assert.Contains("scripts/fake-stripe-webhook.sh", text, StringComparison.Ordinal);
        Assert.Contains("scripts/record-measurement.sh triage", text, StringComparison.Ordinal);
        Assert.Contains("scripts/corpus-sign.sh", text, StringComparison.Ordinal);
        Assert.Contains("kb-cases --dataverse", text, StringComparison.Ordinal);
        Assert.Contains("scripts/push-images.sh", text, StringComparison.Ordinal);

        // It reports what is missing, not the placeholder secret values themselves.
        Assert.DoesNotContain("replace-with-a-long-random-password", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_live_replace-me", text, StringComparison.Ordinal);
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

            var envVars = new Dictionary<string, string>
            {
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

            var (exit, output, error) = Run("scripts/owner-checklist.sh", ["--env-file", env, "--alert-env", alert], envVars);

            var text = output + error;
            Assert.NotEqual(0, exit);
            Assert.Contains("5 of 6 owner checks have their values set; 1 still open.", text, StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(text, "first missing:"));
            Assert.Contains("a named reviewer (the articles still name docs-team)", text, StringComparison.Ordinal);
            Assert.DoesNotContain("long-random-dataverse-secret", text, StringComparison.Ordinal);
            Assert.DoesNotContain("long-random-registry-token", text, StringComparison.Ordinal);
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

        var (exit, output, error) = Run("scripts/push-images.sh", ["--dry-run"], env);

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
        var (rejectedExit, _, rejectedError) = Run("scripts/corpus-sign.sh", ["--by", "docs-team"]);
        Assert.NotEqual(0, rejectedExit);
        Assert.Contains("not a real reviewer name", rejectedError, StringComparison.Ordinal);

        var (exit, output, error) = Run("scripts/corpus-sign.sh", ["--by", "Real Reviewer Name"]);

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
            CopyDirectory(Path.Combine(RepositoryRoot(), "knowledge-base"), corpus);
            var envFile = Path.Combine(directory.FullName, "prod.env");
            File.WriteAllText(envFile, "POSTGRES_USER=rma_app\n");
            var logFile = Path.Combine(directory.FullName, "docker.log");
            var fakeDocker = Path.Combine(directory.FullName, "docker");
            File.WriteAllText(fakeDocker, "#!/usr/bin/env bash\nprintf '%s\\n' \"$@\" >> \"$DOCKER_LOG\"\nexit 0\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    fakeDocker,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = fakeDocker.Replace('\\', '/'),
                ["DOCKER_LOG"] = logFile.Replace('\\', '/'),
                ["MSYS_NO_PATHCONV"] = "1",
            };

            var (exit, output, error) = Run(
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
            Assert.Equal(19, CountOccurrences(log, "kb-mark-reviewed\n"));
            Assert.Equal(19, CountOccurrences(log, "Real Reviewer Name\n"));
            Assert.Equal(19, CountOccurrences(log, "--apply\n"));
            Assert.Equal(19, CountOccurrences(log, "--path\n"));
            Assert.Equal(19, CountOccurrences(log, ":/corpus\n"));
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
        var (exit, output, error) = Run(
            "scripts/fake-stripe-webhook.sh",
            [
                "--url", "http://127.0.0.1:18080/payments/stripe/webhook",
                "--secret", secret,
                "--event-id", "evt_test",
                "--timestamp", "1700000000",
                "--event-type", "payment_intent.payment_failed",
                "--dry-run",
            ]);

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
    public void The_owner_request_launch_checklist_and_registry_override_are_linked_and_complete()
    {
        var request = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "owner-request.md"));
        var runbook = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "operations.md"));
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));

        for (var number = 1; number <= 6; number++)
        {
            Assert.Contains($"## {number}.", request, StringComparison.Ordinal);
        }

        Assert.Contains("RMA_WEB_HOST", request, StringComparison.Ordinal);
        Assert.Contains("sk_test_", request, StringComparison.Ordinal);
        Assert.Contains("RMA_EVAL_AI_API_KEY", request, StringComparison.Ordinal);
        Assert.Contains("docs-team", request, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_BASE_URL", request, StringComparison.Ordinal);
        Assert.Contains("REGISTRY_HOST", request, StringComparison.Ordinal);
        Assert.Contains("Owner handover", readme, StringComparison.Ordinal);
        Assert.Contains("owner-request.md", readme, StringComparison.Ordinal);
        Assert.Contains("### Launch checklist", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/owner-checklist.sh", runbook, StringComparison.Ordinal);
        Assert.Contains("scripts/local-owner-drill.sh", runbook, StringComparison.Ordinal);

        var overrideText = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "compose.registry.yml"));
        foreach (var image in new[] { "rma-web", "rma-mcp", "rma-rag", "rma-dbadmin" })
        {
            Assert.Contains(image, overrideText, StringComparison.Ordinal);
        }
    }

    private static string LineAfter(string output, string prefix) =>
        output.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .First(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];

    private static void CopyDirectory(string source, string destination)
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

    private static int CountOccurrences(string text, string value)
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
                     "RMA_EVAL_AI_BASE_URL", "RMA_EVAL_AI_MODEL", "RMA_EVAL_AI_API_KEY",
                     "DATAVERSE_BASE_URL", "DATAVERSE_TENANT_ID", "DATAVERSE_CLIENT_ID", "DATAVERSE_CLIENT_SECRET",
                     "REGISTRY_HOST", "REGISTRY_USER", "REGISTRY_TOKEN", "REVIEWER",
                     "RMA_ALERT_WEBHOOK_URL", "GIT_REVISION",
                     "DBADMIN_CMD", "DOCKER", "DOCKER_LOG", "COMPOSE_FILE", "PROD_ENV_FILE",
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
