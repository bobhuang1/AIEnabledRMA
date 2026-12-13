using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AIEnabledRma.Mcp;

/// <summary>
/// Keeps the budget in PostgreSQL, so every replica of the transport spends the same allowance.
/// </summary>
/// <remarks>
/// The earlier counter was a dictionary in the singleton <see cref="CallBudget"/>. That is one
/// allowance per process, and a process is the one thing a deployment is free to duplicate: with two
/// replicas each caller gets two full allowances, then three, and the limit stops being a limit
/// while every replica's own numbers look correct. The rows of <c>mcp_call_stamps</c> are the
/// counter instead — they are already the shared thing this host has, the database, and the audit
/// trail lives in the same one.
///
/// Two details make it exact rather than approximate:
/// <list type="bullet">
/// <item>the caller's rows are locked with a transaction-scoped advisory lock before they are
/// counted, so two replicas answering the same caller at the same instant cannot both see room and
/// both take it. The lock is per caller, so separate agents do not queue behind each other;</item>
/// <item>the count, the insert and the refusal are inside one transaction, so a refusal leaves no
/// stamp behind. A refused call must not lengthen the window of the calls that follow it.</item>
/// </list>
///
/// A transaction per call is a real cost — one round trip plus a lock — but this counter guards data
/// disclosure, and a second round trip is cheaper than a budget that only exists per process. It is
/// also the same budget both transports use, so stdio and HTTP cannot drift apart.
/// </remarks>
public sealed class PostgresCallMeter(IServiceScopeFactory scopes) : ICallMeter
{
    public async Task<bool> TryTakeAsync(
        string caller,
        string kind,
        int limit,
        DateTimeOffset now,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RmaDbContext>();

        // The context is registered with EnableRetryOnFailure, and an explicit transaction has to
        // run inside the retrying strategy or EF refuses it outright.
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();

            // Two statements in one round trip, then the commit: the call used to spend a round
            // trip each on the lock, the purge, the count and the insert (plan E7).
            //
            // The lock stays a statement of its own. A statement's snapshot is taken when the
            // statement starts, so a count in the same statement as the lock could miss a stamp
            // another replica committed while this one waited for it. The second statement starts
            // after the lock is held and sees every committed stamp.
            await using var batch = new NpgsqlBatch(connection, (NpgsqlTransaction)transaction.GetDbTransaction());

            // hashtext is stable for the life of the database, and this lock is scoped to the
            // transaction: two calls for one caller serialise, different callers do not.
            var lockCaller = new NpgsqlBatchCommand("SELECT pg_advisory_xact_lock(hashtext($1))");
            lockCaller.Parameters.Add(new NpgsqlParameter { Value = caller });
            batch.BatchCommands.Add(lockCaller);

            // Ageing out here, rather than on a timer, means no background job has to run for the
            // window to move. The purge and the count share a snapshot, so the count reads only the
            // stamps inside the window rather than relying on the purge having run. A refusal inserts
            // nothing, so it cannot lengthen the window of the calls that follow; the expired rows it
            // purges would have been purged by the next call anyway.
            var take = new NpgsqlBatchCommand("""
                WITH purged AS (
                    DELETE FROM mcp_call_stamps WHERE caller = $1 AND kind = $2 AND at_utc <= $3
                ),
                taken AS (
                    INSERT INTO mcp_call_stamps (id, caller, kind, at_utc)
                    SELECT gen_random_uuid(), $1, $2, $4
                    WHERE (SELECT count(*) FROM mcp_call_stamps
                           WHERE caller = $1 AND kind = $2 AND at_utc > $3) < $5
                    RETURNING 1
                )
                SELECT count(*) FROM taken
                """);
            take.Parameters.Add(new NpgsqlParameter { Value = caller });
            take.Parameters.Add(new NpgsqlParameter { Value = kind });
            take.Parameters.Add(new NpgsqlParameter { Value = now - window });
            take.Parameters.Add(new NpgsqlParameter { Value = now });
            take.Parameters.Add(new NpgsqlParameter { Value = (long)limit });
            batch.BatchCommands.Add(take);

            long inserted;
            await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
            {
                // The lock's own (void) row first, then the count of stamps taken: 0 or 1.
                await reader.NextResultAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                inserted = reader.GetInt64(0);
            }

            await transaction.CommitAsync(cancellationToken);
            return inserted == 1;
        });
    }
}
