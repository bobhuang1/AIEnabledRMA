using System.Data.Common;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan S2 and E3: an anonymous wizard request must not be able to pay for a full customer scan,
/// and a batch of serials resolves in one query with the same answers as one lookup per line.
/// </summary>
public sealed class AnonymousLookupBoundsTests : IAsyncLifetime
{
    private static readonly DateOnly Anchor = DateOnly.FromDateTime(DateTime.UtcNow);

    // Migrated and seeded once into a template, copied per test (plan E5).
    private readonly LiveDatabase _database = new("rma_lookup_bounds", MigrateAndSeedTemplate);

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    private static async Task MigrateAndSeedTemplate(RmaDbContext db)
    {
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        await DemoDataSeeder.SeedAsync(db, TestContext.Current.CancellationToken, Anchor);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task Without_the_opt_in_a_miss_never_falls_back_to_a_full_scan()
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new CommandCounter();
        await using var db = Context(counter);
        var repository = new CustomerRepository(db, Options.Create(new CustomerLookupOptions { AllowFullScanFallback = true }));

        var matches = await repository.SearchAsync(new CustomerSearchQuery { Name = "Qzxvq Wplkh" }, ct);

        Assert.Empty(matches);

        // The prefilter only: no COUNT(*) and no unfiltered read of the customer table.
        Assert.DoesNotContain(counter.Commands, c => c.Contains("count(*)", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(counter.Commands, c => c.Contains("FROM customers", StringComparison.OrdinalIgnoreCase)
            && !c.Contains("ILIKE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_agent_that_opts_in_still_gets_the_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new CommandCounter();
        await using var db = Context(counter);
        var repository = new CustomerRepository(db, Options.Create(new CustomerLookupOptions { AllowFullScanFallback = true }));

        await repository.SearchAsync(new CustomerSearchQuery { Name = "Qzxvq Wplkh", AllowFullScan = true }, ct);

        Assert.Contains(counter.Commands, c => c.Contains("count(*)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_batch_of_serials_matches_the_single_lookups_in_one_serial_query()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] identifiers = ["AX2-0001-0001", "ax2-0001-0005", "BX1-0003-0001", "NO-SUCH-SERIAL-0000"];

        await using var single = _database.CreateContext();
        var one = new DeviceRepository(single, Options.Create(new DeviceLookupOptions()));
        var expected = new List<DeviceLookupResult>();
        foreach (var identifier in identifiers)
        {
            expected.Add(await one.LookupExactAsync(identifier, Anchor, ct));
        }

        var counter = new CommandCounter();
        await using var batched = Context(counter);
        var many = await new DeviceRepository(batched, Options.Create(new DeviceLookupOptions()))
            .LookupExactManyAsync(identifiers, Anchor, ct);

        Assert.Equal(
            expected.Select(r => (r.Device?.Id, r.MatchedOn, r.MatchScore, r.IsInWarranty)),
            many.Select(r => (r.Device?.Id, r.MatchedOn, r.MatchScore, r.IsInWarranty)));

        // One serial query (split into its include queries) plus the alternate-identifier path for
        // the one unknown line only, not one serial query per line.
        // The serial predicate is repeated in the main query and in each split include query (product,
        // warranties, identifiers): four commands for the whole batch. One lookup per line would be
        // four per identifier.
        var serialQueries = counter.Commands.Count(c => c.Contains("upper(d.serial_number)", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(serialQueries, 1, 4);
        Assert.True(counter.Commands.Count <= 8, $"{counter.Commands.Count} commands for four identifiers");
    }

    private RmaDbContext Context(CommandCounter counter) =>
        new(new DbContextOptionsBuilder<RmaDbContext>()
            .UseNpgsql(_database.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(counter)
            .Options);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
