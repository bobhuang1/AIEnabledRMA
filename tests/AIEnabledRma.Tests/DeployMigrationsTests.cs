namespace AIEnabledRma.Tests;

/// <summary>
/// The deploy path builds, migrates with the one-shot service and only then starts containers;
/// the pack mounts persistent data-protection keys for the web host.
/// </summary>
public sealed class DeployMigrationsTests
{
    [Fact]
    public void The_default_deploy_backs_up_migrates_waits_for_health_and_rolls_back_on_failure()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", "prod-up.sh"))
            .ReplaceLineEndings("\n");

        var build = script.IndexOf("--profile ops build", StringComparison.Ordinal);
        var backup = script.IndexOf("./scripts/backup.sh backup", StringComparison.Ordinal);
        var migrate = script.IndexOf("--profile ops run --rm migrate", StringComparison.Ordinal);
        var up = script.IndexOf("set -- up -d --no-build --wait", StringComparison.Ordinal);
        var rollback = script.IndexOf("PROD_ENV_FILE=\"$env_file\" ./scripts/prod-rollback.sh", StringComparison.Ordinal);

        Assert.True(build >= 0, "prod-up.sh does not build the images on the default path.");
        Assert.True(backup > build, "prod-up.sh does not back up before migrations.");
        Assert.True(migrate > backup, "prod-up.sh does not run the migrate service after the backup.");
        Assert.True(up > migrate, "prod-up.sh starts the pack before running migrations.");
        Assert.True(rollback > up, "prod-up.sh does not roll back when the new containers fail health.");
        Assert.Contains("SKIP_PRE_MIGRATION_BACKUP", script, StringComparison.Ordinal);
        Assert.DoesNotContain("exec docker compose", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_migrate_service_is_ops_only_and_the_web_host_has_persistent_keys()
    {
        var pack = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker-compose.prod.yml"))
            .ReplaceLineEndings("\n");

        Assert.Contains("  migrate:\n", pack, StringComparison.Ordinal);
        Assert.Contains("command: [\"migrate\"]", pack, StringComparison.Ordinal);
        Assert.Contains("profiles: [\"ops\"]", pack, StringComparison.Ordinal);
        Assert.Contains("DataProtection__KeyPath: /var/lib/rma/keys", pack, StringComparison.Ordinal);
        Assert.Contains("dataprotection:/var/lib/rma/keys", pack, StringComparison.Ordinal);
        Assert.Contains("  dataprotection:\n", pack, StringComparison.Ordinal);
    }

    [Fact]
    public void Migrate_checks_for_pending_migrations_after_applying_them()
    {
        var program = File.ReadAllText(Path.Combine(RepositoryRoot(), "tools", "DbAdmin", "Program.cs"))
            .ReplaceLineEndings("\n");

        var applied = program.IndexOf("await db.Database.MigrateAsync();", StringComparison.Ordinal);
        var pending = program.IndexOf("GetPendingMigrationsAsync()", applied, StringComparison.Ordinal);

        Assert.True(applied >= 0, "DbAdmin migrate does not apply migrations.");
        Assert.True(pending > applied, "DbAdmin migrate does not check for pending migrations after applying them.");
        Assert.Contains("return 1;", program[pending..(pending + 400)], StringComparison.Ordinal);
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
