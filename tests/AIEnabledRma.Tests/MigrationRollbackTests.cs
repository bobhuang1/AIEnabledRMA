using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AIEnabledRma.Tests;

/// <summary>
/// The suite proved the migrations go up, not that the newest one can come down and go up again.
/// The request-id indexes added by <c>20261224012209_AddRequestIds</c> are the reason this matters:
/// a rollback that leaves an index or column behind, or a re-apply that fails against the old
/// schema, would only show during a rollback in production. This test uses a throwaway database
/// through <see cref="LiveDatabase"/>, so it skips when no PostgreSQL is reachable, like the other
/// live suites.
/// </summary>
public sealed class MigrationRollbackTests
{
    private const string LatestMigration = "20261224012209_AddRequestIds";

    [Fact]
    public async Task The_newest_migration_rolls_back_and_reapplies_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new LiveDatabase("rma_migration_rollback");
        await database.InitializeAsync();

        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(ct);

        var migrations = db.Database.GetMigrations().ToArray();
        var latest = migrations[^1];
        var previous = migrations[^2];

        Assert.True(
            latest == LatestMigration,
            $"The newest migration is now '{latest}'. Extend this test to roll back and re-apply it, then update LatestMigration.");
        Assert.Contains(latest, await db.Database.GetAppliedMigrationsAsync(ct));

        var migrator = db.GetService<IMigrator>();
        migrator.Migrate(previous);

        var appliedAfterDown = await db.Database.GetAppliedMigrationsAsync(ct);
        Assert.DoesNotContain(latest, appliedAfterDown);
        Assert.Contains(previous, appliedAfterDown);

        Assert.Equal(0, await ScalarAsync(db, """
            SELECT count(*)::int
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name IN ('triage_refusals', 'mcp_tool_calls')
              AND column_name = 'request_id'
            """, ct));
        Assert.Equal(0, await ScalarAsync(db, """
            SELECT count(*)::int
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND indexname IN ('ix_triage_refusals_request_id', 'ix_mcp_tool_calls_request_id')
            """, ct));

        // The rollback drops only the new column and index. The tables they sit on stay usable,
        // which is what lets the next migration apply cleanly.
        Assert.Equal(1, await ScalarAsync(db, """
            SELECT CASE WHEN to_regclass('public.triage_refusals') IS NULL THEN 0 ELSE 1 END
            """, ct));
        Assert.Equal(1, await ScalarAsync(db, """
            SELECT CASE WHEN to_regclass('public.mcp_tool_calls') IS NULL THEN 0 ELSE 1 END
            """, ct));

        await db.Database.MigrateAsync(ct);

        var appliedAgain = await db.Database.GetAppliedMigrationsAsync(ct);
        Assert.Contains(latest, appliedAgain);
        Assert.Equal(2, await ScalarAsync(db, """
            SELECT count(*)::int
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name IN ('triage_refusals', 'mcp_tool_calls')
              AND column_name = 'request_id'
            """, ct));
        Assert.Equal(2, await ScalarAsync(db, """
            SELECT count(*)::int
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND indexname IN ('ix_triage_refusals_request_id', 'ix_mcp_tool_calls_request_id')
            """, ct));
    }

    private static async Task<int> ScalarAsync(RmaDbContext db, string sql, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        }
        finally
        {
            await connection.CloseAsync();
        }
    }
}
