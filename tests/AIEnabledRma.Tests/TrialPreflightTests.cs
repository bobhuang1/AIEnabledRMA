namespace AIEnabledRma.Tests;

/// <summary>
/// Trial launch preflight: the owner-dependent values are checked before a slow image build, and a
/// local HTTPS proxy test runs the committed Caddyfile with an internal certificate so the front
/// door path is proven without a public hostname or ACME account.
/// </summary>
public sealed class TrialPreflightTests
{
    [Fact]
    public void The_preflight_accepts_a_complete_real_trial_env()
    {
        var directory = Directory.CreateTempSubdirectory("rma-preflight-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            var alert = Path.Combine(directory.FullName, "alert.env");
            WriteRealEnv(env);
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
            TestRepo.MakePrivate(alert);

            var (exit, output, error) = RunPreflight("--env-file", env, "--alert-env", alert, "--skip-dns", "--skip-compose");

            Assert.Equal(0, exit);
            Assert.Contains("The trial env is ready", output, StringComparison.Ordinal);
            Assert.Equal(string.Empty, error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_preflight_rejects_the_example_hosts_placeholders_and_missing_alert_receiver()
    {
        var directory = Directory.CreateTempSubdirectory("rma-preflight-");

        try
        {
            var alert = Path.Combine(directory.FullName, "alert.env");
            var (exampleExit, exampleOutput, exampleError) = RunPreflight(
                "--env-file",
                TestRepo.RepositoryPath("deploy", "prod.env.example"),
                "--alert-env",
                alert,
                "--skip-dns",
                "--skip-compose");

            var exampleText = exampleOutput + exampleError;
            Assert.NotEqual(0, exampleExit);
            Assert.Contains("RMA_WEB_HOST and RMA_MCP_HOST are real, distinct hostnames", exampleText, StringComparison.Ordinal);
            Assert.Contains("ACME_EMAIL is a real mailbox", exampleText, StringComparison.Ordinal);
            Assert.Contains("POSTGRES_PASSWORD is not a placeholder", exampleText, StringComparison.Ordinal);
            Assert.Contains("RMA_ALERT_WEBHOOK_URL is a real https receiver", exampleText, StringComparison.Ordinal);

            var env = Path.Combine(directory.FullName, "prod.env");
            WriteRealEnv(env);
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.example.com/rma\n");

            var (alertExit, alertOutput, alertError) = RunPreflight(
                "--env-file", env, "--alert-env", alert, "--skip-dns", "--skip-compose");

            Assert.NotEqual(0, alertExit);
            Assert.Contains("published example host", alertOutput + alertError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_preflight_rejects_an_unknown_provider_a_placeholder_audit_key_and_a_missing_backup_destination()
    {
        var directory = Directory.CreateTempSubdirectory("rma-preflight-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            var alert = Path.Combine(directory.FullName, "alert.env");
            WriteRealEnv(env);
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
            var placeholderAuditKey = Convert.ToBase64String(
                System.Text.Encoding.UTF8.GetBytes("replace-with-a-long-random-key-placeholder"));
            File.AppendAllText(
                env,
                $"\nAI_PROVIDER=mystery-model\nMCP_AUDIT_HASH_KEY={placeholderAuditKey}\n"
                + "BACKUP_REMOTE=replace-with-a-destination-outside-this-host\n");

            var (exit, output, error) = RunPreflight("--env-file", env, "--alert-env", alert, "--skip-dns", "--skip-compose");
            var text = output + error;

            Assert.NotEqual(0, exit);
            Assert.Contains("AI_PROVIDER is a known provider", text, StringComparison.Ordinal);
            Assert.Contains("MCP_AUDIT_HASH_KEY", text, StringComparison.Ordinal);
            Assert.Contains("BACKUP_REMOTE is not a placeholder", text, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_local_https_proxy_test_runs_the_committed_caddyfile_and_ci_runs_it()
    {
        var script = TestRepo.RepositoryText("scripts", "verify-proxy.sh");
        var workflow = TestRepo.RepositoryText(".github", "workflows", "ci.yml");

        Assert.Contains("RMA_WEB_HOST=localhost", script, StringComparison.Ordinal);
        Assert.Contains("RMA_MCP_HOST=mcp.localhost", script, StringComparison.Ordinal);
        Assert.Contains("deploy/Caddyfile", script, StringComparison.Ordinal);
        Assert.Contains("--cacert", script, StringComparison.Ordinal);
        Assert.Contains("--resolve", script, StringComparison.Ordinal);
        Assert.Contains("https://localhost:${port}/health/ready", script, StringComparison.Ordinal);
        Assert.Contains("https://mcp.localhost:${port}/health", script, StringComparison.Ordinal);
        Assert.Contains("caddy:2.10-alpine@sha256:", script, StringComparison.Ordinal);
        Assert.Contains("$(hostpath \"$root_cert\")", script, StringComparison.Ordinal);
        Assert.Contains("last docker cp error:", script, StringComparison.Ordinal);

        Assert.Contains("run: ./scripts/verify-proxy.sh", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_preflight_refuses_an_env_file_that_is_tracked_or_accessible_to_other_users()
    {
        var directory = Directory.CreateTempSubdirectory("rma-preflight-perms-");

        try
        {
            var env = Path.Combine(directory.FullName, "prod.env");
            var alert = Path.Combine(directory.FullName, "alert.env");
            WriteRealEnv(env);
            File.WriteAllText(alert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
            TestRepo.MakePrivate(alert);
            var envArgument = env.Replace('\\', '/');
            var alertArgument = alert.Replace('\\', '/');

            var (initExit, _, initError) = TestRepo.RunCommand(
                "git", ["-c", "init.defaultBranch=main", "init", "-q"], directory.FullName);
            Assert.True(initExit == 0, $"git init failed: {initError}");
            var (addExit, _, addError) = TestRepo.RunCommand("git", ["add", "prod.env"], directory.FullName);
            Assert.True(addExit == 0, $"git add failed: {addError}");

            var (trackedExit, trackedOutput, trackedError) = RunPreflight(
                "--env-file", envArgument, "--alert-env", alertArgument, "--skip-dns", "--skip-compose");

            Assert.Equal(1, trackedExit);
            var trackedText = trackedOutput + trackedError;
            Assert.Contains($"FAIL  {envArgument} is not tracked by git", trackedText, StringComparison.Ordinal);
            Assert.Contains("The trial is not ready.", trackedText, StringComparison.Ordinal);

            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var modeDirectory = Directory.CreateTempSubdirectory("rma-preflight-mode-");

            try
            {
                var untrackedEnv = Path.Combine(modeDirectory.FullName, "prod.env");
                var untrackedAlert = Path.Combine(modeDirectory.FullName, "alert.env");
                WriteRealEnv(untrackedEnv);
                File.WriteAllText(untrackedAlert, "RMA_ALERT_WEBHOOK_URL=https://alerts.rma-internal.net/rma\n");
                var envPrivate = untrackedEnv.Replace('\\', '/');
                var alertArgumentPath = untrackedAlert.Replace('\\', '/');

                // The alert env file is readable by other users.
                var (alertExit, alertOutput, alertError) = RunPreflight(
                    "--env-file", envPrivate, "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                Assert.Equal(1, alertExit);
                Assert.Contains(
                    $"FAIL  {alertArgumentPath} is not accessible to other users",
                    alertOutput + alertError,
                    StringComparison.Ordinal);

                // The env file is readable by other users.
                File.SetUnixFileMode(
                    untrackedEnv,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                TestRepo.MakePrivate(untrackedAlert);
                var (envExit, envOutput, envError) = RunPreflight(
                    "--env-file", envPrivate, "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                Assert.Equal(1, envExit);
                Assert.Contains(
                    $"FAIL  {envPrivate} is not accessible to other users",
                    envOutput + envError,
                    StringComparison.Ordinal);

                // Both files private: the file checks pass.
                TestRepo.MakePrivate(untrackedEnv);
                var (cleanExit, cleanOutput, cleanError) = RunPreflight(
                    "--env-file", envPrivate, "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                Assert.Equal(0, cleanExit);
                Assert.Contains("The trial env is ready", cleanOutput, StringComparison.Ordinal);
                Assert.Equal(string.Empty, cleanError);

                // A symlink to a private env file keeps the target's permissions.
                var link = Path.Combine(modeDirectory.FullName, "link.env");
                File.CreateSymbolicLink(link, untrackedEnv);
                var (linkExit, linkOutput, linkError) = RunPreflight(
                    "--env-file", link.Replace('\\', '/'), "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                Assert.Equal(0, linkExit);
                Assert.Contains("The trial env is ready", linkOutput, StringComparison.Ordinal);
                Assert.Equal(string.Empty, linkError);

                // Backup credentials beside rclone.conf: an other-readable rclone.conf is refused.
                var backupDirectory = Directory.CreateTempSubdirectory("rma-preflight-backup-");
                try
                {
                    var rclone = Path.Combine(backupDirectory.FullName, "rclone.conf");
                    File.WriteAllText(rclone, "[offsite]\ntype = local\n");
                    File.SetUnixFileMode(rclone, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    File.AppendAllText(untrackedEnv, $"\nRCLONE_CONFIG_DIR={backupDirectory.FullName.Replace('\\', '/')}\n");
                    var (looseExit, looseOutput, looseError) = RunPreflight(
                        "--env-file", envPrivate, "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                    Assert.Equal(1, looseExit);
                    Assert.Contains("rclone.conf is not accessible to other users", looseOutput + looseError, StringComparison.Ordinal);

                    TestRepo.MakePrivate(rclone);
                    var (fixedExit, fixedOutput, fixedError) = RunPreflight(
                        "--env-file", envPrivate, "--alert-env", alertArgumentPath, "--skip-dns", "--skip-compose");
                    Assert.Equal(0, fixedExit);
                    Assert.Contains("The trial env is ready", fixedOutput, StringComparison.Ordinal);
                    Assert.Equal(string.Empty, fixedError);
                }
                finally
                {
                    backupDirectory.Delete(recursive: true);
                }
            }
            finally
            {
                modeDirectory.Delete(recursive: true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void WriteRealEnv(string path)
    {
        File.WriteAllText(path, """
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
        TestRepo.MakePrivate(path);
    }

    private static (int ExitCode, string Output, string Error) RunPreflight(params string[] arguments) =>
        TestRepo.RunScript("scripts/trial-preflight.sh", arguments);
}
