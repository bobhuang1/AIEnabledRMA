using System.Collections.Concurrent;
using AIEnabledRma.Domain.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AIEnabledRma.Data;

/// <summary>
/// The chooser offers table. A row is one visitor's offered accounts and typed identifiers, keyed
/// by the opaque offer value, so any web instance can read what another one showed.
/// </summary>
public sealed class EfWizardOfferStore(RmaDbContext db) : IWizardOfferStore
{
    public async Task SaveAsync(
        string key,
        string payloadJson,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Expired offers are removed on the write path that adds one: the table holds only offers
        // a visitor can still submit, so it stays bounded without a separate sweep.
        await db.WizardOffers
            .Where(offer => offer.ExpiresAtUtc <= now)
            .ExecuteDeleteAsync(cancellationToken);

        db.WizardOffers.Add(new WizardOffer
        {
            Key = key,
            Payload = payloadJson,
            ExpiresAtUtc = expiresAtUtc,
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    public Task<string?> GetAsync(string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.WizardOffers
            .AsNoTracking()
            .Where(offer => offer.Key == key && offer.ExpiresAtUtc > now)
            .Select(offer => offer.Payload)
            .FirstOrDefaultAsync(cancellationToken);
}

/// <summary>
/// The shared fixed-window counter. The upsert is one PostgreSQL statement, so two instances
/// counting the same address at once cannot both read the old value and overwrite each other.
/// </summary>
/// <remarks>
/// When the database cannot answer, the store counts in this process instead of failing the
/// request: the limiter exists to stop abuse, and refusing every customer because the counter
/// table is unreachable would turn a database incident into a site-wide outage. Each instance
/// then enforces the same limit on its own slice of traffic, which is the weaker guarantee the
/// in-memory limiter always gave.
/// </remarks>
public sealed class SharedRateLimitStore(
    IServiceScopeFactory scopes,
    ILogger<SharedRateLimitStore> logger) : IRateLimitStore
{
    private const string CountOnce = """
        INSERT INTO rate_limit_windows (key, window_start_utc, count)
        VALUES (@key, @now, 1)
        ON CONFLICT (key) DO UPDATE SET
            count = CASE
                WHEN rate_limit_windows.window_start_utc <= @cutoff THEN 1
                ELSE rate_limit_windows.count + 1
            END,
            window_start_utc = CASE
                WHEN rate_limit_windows.window_start_utc <= @cutoff THEN @now
                ELSE rate_limit_windows.window_start_utc
            END
        RETURNING count
        """;

    private readonly ConcurrentDictionary<string, LocalWindow> _local = new(StringComparer.Ordinal);

    public async Task<int> CountAndIncrementAsync(
        string key,
        DateTimeOffset now,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RmaDbContext>();
            var connectionString = db.Database.GetConnectionString()
                ?? throw new InvalidOperationException("ConnectionStrings:Rma is not configured.");

            var builder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = 3,
                CommandTimeout = 3,
            };

            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            await using (var cleanup = connection.CreateCommand())
            {
                cleanup.CommandText =
                    "DELETE FROM rate_limit_windows WHERE window_start_utc < @old";
                cleanup.Parameters.AddWithValue("old", now - TimeSpan.FromDays(1));
                await cleanup.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = CountOnce;
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("cutoff", now - window);

            var result = await command.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogDebug(
                failure,
                "The shared rate-limit counter is unavailable; counting {Key} in this process instead.",
                key);

            return CountLocally(key, now, window);
        }
    }

    private int CountLocally(string key, DateTimeOffset now, TimeSpan window)
    {
        var entry = _local.GetOrAdd(key, _ => new LocalWindow());

        lock (entry)
        {
            if (entry.Count == 0 || now - entry.Start >= window)
            {
                entry.Start = now;
                entry.Count = 1;
            }
            else
            {
                entry.Count++;
            }

            return entry.Count;
        }
    }

    private sealed class LocalWindow
    {
        public DateTimeOffset Start { get; set; }

        public int Count { get; set; }
    }
}
