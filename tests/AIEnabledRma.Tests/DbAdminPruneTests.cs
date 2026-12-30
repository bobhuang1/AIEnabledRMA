using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Tools.DbAdmin;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tests;

/// <summary>
/// `prune --check` is the read-only question the daily host timer asks, and `--apply` stays an
/// operator decision. Its flags are parsed here the way the tool parses them, because a mistyped
/// flag that fell through to "no table named, so all seven" would turn one table into the whole
/// audit trail the moment someone added --apply.
/// </summary>
public sealed class DbAdminPruneTests
{
    [Fact]
    public void No_flags_is_a_dry_run_over_all_tables_and_never_deletes()
    {
        var parsed = PruneArguments.Parse([]);

        Assert.Null(parsed.Error);
        Assert.False(parsed.Apply);
        Assert.False(parsed.Check);
        Assert.Equal(RetentionTargets.None, parsed.Targets);
    }

    [Fact]
    public void Check_and_table_flags_parse_in_any_order()
    {
        var parsed = PruneArguments.Parse(["--webhook-events", "--CHECK", "--review-items"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Check);
        Assert.False(parsed.Apply);
        Assert.Equal(RetentionTargets.WebhookEvents | RetentionTargets.ReviewItems, parsed.Targets);
    }

    [Fact]
    public void Applying_a_named_table_stays_an_explicit_apply()
    {
        var parsed = PruneArguments.Parse(["--apply", "--business-records"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Apply);
        Assert.False(parsed.Check);
        Assert.Equal(RetentionTargets.BusinessRecords, parsed.Targets);
    }

    [Fact]
    public void A_mistyped_flag_is_refused_before_it_can_prune_anything()
    {
        var parsed = PruneArguments.Parse(["--apply", "--mcp-call"]);

        Assert.NotNull(parsed.Error);
        Assert.Contains("does not understand '--mcp-call'", parsed.Error, StringComparison.Ordinal);
        Assert.Contains("--check", parsed.Error, StringComparison.Ordinal);

        // The count in the message is the table list's own length, so a table added without the
        // message cannot tell an operator that a prune over no named table is smaller than it is.
        Assert.Contains("--notification-outbox", parsed.Error, StringComparison.Ordinal);
        Assert.Contains(
            $"naming none prunes all {PruneArguments.TableFlagList.Split(", ").Length} tables",
            parsed.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Check_refuses_apply_and_reports_rows_with_a_non_zero_exit()
    {
        var both = PruneArguments.Parse(["--check", "--apply"]);

        Assert.NotNull(both.Error);
        Assert.Contains("--check cannot be combined with --apply", both.Error, StringComparison.Ordinal);

        Assert.Equal(0, PruneArguments.CheckExitCode(check: true, totalRows: 0));
        Assert.Equal(3, PruneArguments.CheckExitCode(check: true, totalRows: 3));
        Assert.NotEqual(1, PruneArguments.CheckExitCode(check: true, totalRows: 3));
        Assert.Equal(0, PruneArguments.CheckExitCode(check: false, totalRows: 3));
    }

    [Fact]
    public async Task Prune_check_exits_3_and_writes_no_sweep_run_while_apply_records_one()
    {
        // A live database: the claim is the exit code, the rows that remain, and the ledger row.
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var live = new LiveDatabase("rma_dbadmin_prune", db => db.Database.MigrateAsync(TestContext.Current.CancellationToken));
        await live.InitializeAsync();

        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;

            await using (var seed = live.CreateContext())
            {
                seed.WebhookEvents.AddRange(
                    new ProcessedWebhookEvent { EventId = "evt_old", Type = "payment_intent.succeeded", ReceivedAtUtc = now.AddDays(-91) },
                    new ProcessedWebhookEvent { EventId = "evt_fresh", Type = "payment_intent.succeeded", ReceivedAtUtc = now.AddDays(-89) });
                await seed.SaveChangesAsync(cancellationToken);
            }

            var ledger = new CapturingSweepLedger();
            var clock = new FakeClock(now);
            var output = new StringWriter();
            var error = new StringWriter();

            await using (var db = live.CreateContext())
            {
                var checkExit = await PruneRunner.RunAsync(db, ledger, clock, ["prune", "--check", "--webhook-events"], output, error, cancellationToken);
                Assert.Equal(PruneArguments.RowsPastWindowExitCode, checkExit);
                Assert.Empty(ledger.Runs);
                Assert.Contains("1 row(s)", output.ToString(), StringComparison.Ordinal);
                Assert.Contains("run prune --apply", error.ToString(), StringComparison.Ordinal);
                Assert.Equal(2, db.WebhookEvents.Count());
            }

            await using (var db = live.CreateContext())
            {
                var applyExit = await PruneRunner.RunAsync(db, ledger, clock, ["prune", "--apply", "--webhook-events"], output, error, cancellationToken);
                Assert.Equal(0, applyExit);
                var run = Assert.Single(ledger.Runs);
                Assert.True(run.Succeeded);
                Assert.Equal("applied", run.Detail);
                Assert.Equal(1, run.Filed);
                Assert.Equal(new[] { "evt_fresh" }, db.WebhookEvents.Select(delivery => delivery.EventId).ToArray());
            }

            await using (var db = live.CreateContext())
            {
                output.GetStringBuilder().Clear();
                var checkExit = await PruneRunner.RunAsync(db, ledger, clock, ["prune", "--check", "--webhook-events"], output, error, cancellationToken);
                Assert.Equal(0, checkExit);
                Assert.Single(ledger.Runs);
            }
        }
        finally
        {
            await live.DisposeAsync();
        }
    }

    [Fact]
    public void The_tool_usage_names_the_check_flag()
    {
        var program = TestRepo.RepositoryText("tools", "DbAdmin", "Program.cs");

        Assert.Contains("prune [--check] [--apply]", program, StringComparison.Ordinal);
        Assert.Contains("[--notification-outbox]", program, StringComparison.Ordinal);
    }

    private sealed class CapturingSweepLedger : ISweepLedger
    {
        public List<SweepRun> Runs { get; } = [];

        public Task RecordAsync(SweepRun run, CancellationToken cancellationToken)
        {
            Runs.Add(run);
            return Task.CompletedTask;
        }
    }
}
