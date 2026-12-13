using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Common;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIEnabledRma.Tests;

/// <summary>
/// Reconciliation against the bundled fake gateway, which is a real implementation of the payment
/// boundary: it holds authorisations, captures and voids in memory. That lets a test move the money
/// at the provider and leave the application's row untouched, which is the state a webhook that was
/// never delivered leaves behind — and the case nothing else in this repository can produce.
/// </summary>
public sealed class PaymentReconciliationTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);

    // Migrated once into a template and copied per test (plan E5): the copy keeps a database per
    // test, so no test reads another's rows, without paying for the migration each time.
    private readonly LiveDatabase _database = new("rma_reconcile", MigrateTemplate);

    private readonly AIEnabledRma.Ai.FakePaymentGateway _gateway =
        new(NullLogger<AIEnabledRma.Ai.FakePaymentGateway>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    private static Task MigrateTemplate(RmaDbContext db) =>
        db.Database.MigrateAsync(Ct);

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task A_capture_the_provider_holds_and_this_database_never_heard_of_is_filed_for_review()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));

        // The money moved at the provider. No webhook arrived, so the row still says Approved.
        var captured = await _gateway.CaptureAsync(transactionId, Ct);
        Assert.True(captured.IsSuccess);

        var report = await ReconcileAsync();

        Assert.Equal(1, report.Checked);
        Assert.Equal(0, report.Agreed);
        Assert.Empty(report.Unanswered);

        var disagreement = Assert.Single(report.Disagreements);
        Assert.Equal(transactionId, disagreement.TransactionId);
        Assert.Equal(PaymentStatus.Captured, disagreement.Provider);
        Assert.Equal(PaymentStatus.Authorized, disagreement.Expected);

        await using var check = _database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(Ct);

        Assert.Equal(ReviewSources.PaymentMismatch, item.Source);
        Assert.Equal("PaymentMismatch:Captured", item.Reason);
        Assert.Contains(transactionId, item.Explanation!, StringComparison.Ordinal);
        Assert.Contains("webhook", item.Explanation!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReviewStatuses.Open, item.Status);

        // The run looks; it does not move the return. A reconciliation that rewrote statuses would
        // be a second, unlogged operator.
        var stored = await check.RmaRequests.SingleAsync(Ct);
        Assert.Equal(RmaRequestStatus.Approved, stored.Status);
    }

    [Fact]
    public async Task An_authorisation_that_still_matches_the_provider_files_nothing()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.AwaitingShipment, transactionId, Now.AddDays(-3));

        var report = await ReconcileAsync();

        Assert.Equal(1, report.Checked);
        Assert.Equal(1, report.Agreed);
        Assert.Empty(report.Disagreements);

        await using var check = _database.CreateContext();
        Assert.Equal(0, await check.ReviewItems.CountAsync(Ct));
    }

    [Fact]
    public async Task A_return_the_provider_has_voided_is_filed_while_the_row_still_looks_active()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.AwaitingShipment, transactionId, Now.AddHours(-9));

        Assert.True((await _gateway.VoidAsync(transactionId, Ct)).IsSuccess);

        var report = await ReconcileAsync();

        var disagreement = Assert.Single(report.Disagreements);
        Assert.Equal(PaymentStatus.Voided, disagreement.Provider);
        Assert.Equal(PaymentStatus.Authorized, disagreement.Expected);

        await using var check = _database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(Ct);
        Assert.Equal("PaymentMismatch:Voided", item.Reason);
    }

    /// <summary>
    /// Both sides say the money was captured and the sums differ. Comparing the state alone calls
    /// this a match, which is the failure this test exists for: the two sides can agree about the
    /// word while disagreeing about the amount, and the amount is what the customer paid.
    /// </summary>
    [Fact]
    public async Task A_capture_for_a_different_amount_is_a_disagreement_even_though_both_say_captured()
    {
        var transactionId = await AuthoriseAsync();

        // The return was re-priced after the authorisation, so it now describes a charge the
        // provider never heard about. It is in repair, so both sides call the money captured and the
        // only thing left to disagree about is the sum.
        await SeedAsync(RmaRequestStatus.InRepair, transactionId, Now.AddHours(-7), deposit: 70m);

        Assert.True((await _gateway.CaptureAsync(transactionId, Ct)).IsSuccess);

        var report = await ReconcileAsync();

        Assert.Equal(0, report.Agreed);

        var disagreement = Assert.Single(report.Disagreements);
        Assert.Equal(PaymentStatus.Captured, disagreement.Provider);
        Assert.Equal(PaymentStatus.Captured, disagreement.Expected);
        Assert.Equal(new Money(70m, "EUR"), disagreement.ExpectedAmount);
        Assert.Equal(new Money(69m, "EUR"), disagreement.ProviderAmount);

        await using var check = _database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(Ct);

        // The sentence is about the money: repeating "Captured" twice would say nothing.
        Assert.Contains("70.00 EUR", item.Explanation!, StringComparison.Ordinal);
        Assert.Contains("69.00 EUR", item.Explanation!, StringComparison.Ordinal);

        // And the sums are fields on the item, because they are what the operator's row shows: a
        // sentence is something they would have to parse, and a status-only row reads clean exactly
        // here, where both sides say Captured and the money is wrong.
        Assert.Equal(new Money(70m, "EUR"), item.ExpectedMoney);
        Assert.Equal(new Money(69m, "EUR"), item.ProviderMoney);

        // The sentence has to be about the half that is wrong. Both sides say Captured; repeating the
        // state here would describe an agreement and leave the operator to find the difference.
        Assert.DoesNotContain("expects", item.Explanation!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("where", item.Explanation!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The other half of that sentence: when the states differ as well as the money, it names both
    /// states and the transaction, or an operator cannot tell which side to look at.
    /// </summary>
    [Fact]
    public async Task A_drift_in_the_state_names_both_states_and_the_transaction()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));

        Assert.True((await _gateway.CaptureAsync(transactionId, Ct)).IsSuccess);

        await ReconcileAsync();

        await using var check = _database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(Ct);

        Assert.Contains($"reports Captured holding {new Money(69m, "EUR")}", item.Explanation!, StringComparison.Ordinal);
        Assert.Contains(transactionId, item.Explanation!, StringComparison.Ordinal);
        Assert.Contains("is Approved here", item.Explanation!, StringComparison.Ordinal);
        Assert.Contains("expects Authorized", item.Explanation!, StringComparison.Ordinal);
    }

    /// <summary>
    /// A window of zero is not "check everything": the cutoff would be the moment of the run, and every
    /// row written a second earlier would be asked about on every pass. The guard is the only thing
    /// that says so, and a run without it still returns a report full of numbers.
    /// </summary>
    [Fact]
    public async Task A_window_that_is_not_positive_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReconcileAsync(TimeSpan.Zero));
    }

    /// <summary>
    /// A take of zero reads a report over nothing and looks like a quiet night.
    /// </summary>
    [Fact]
    public async Task A_take_of_zero_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReconcileAsync(take: 0));
    }

    /// <summary>
    /// Deduplication is about a payment-mismatch item for this return, not about the return's id
    /// appearing anywhere in the queue: an open item from another concern must not stop the drift
    /// from being filed, or the lost delivery is never shown to anybody.
    /// </summary>
    [Fact]
    public async Task An_open_item_from_another_source_does_not_count_as_already_filed()
    {
        var transactionId = await AuthoriseAsync();
        var seeded = await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));

        Assert.True((await _gateway.CaptureAsync(transactionId, Ct)).IsSuccess);

        await using (var seed = _database.CreateContext())
        {
            seed.ReviewItems.Add(new ReviewItem
            {
                Id = Guid.NewGuid(),
                CreatedAtUtc = Now.AddHours(-1),
                Source = ReviewSources.StartRefused,
                Reason = "start-human-review",
                RmaRequestId = seeded.Id,
            });

            await seed.SaveChangesAsync(Ct);
        }

        await ReconcileAsync();

        await using var check = _database.CreateContext();

        // The unrelated item and the one this run files: two, not one.
        Assert.Equal(2, await check.ReviewItems.CountAsync(Ct));
    }

    /// <summary>
    /// The operator's log is part of the report: a filed mismatch that appears only in the queue is
    /// invisible to whoever reads the nightly run, and the line is what names the transaction.
    /// </summary>
    [Fact]
    public async Task A_filed_disagreement_is_logged_with_the_transaction_and_the_return()
    {
        var transactionId = await AuthoriseAsync();
        var seeded = await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));

        Assert.True((await _gateway.CaptureAsync(transactionId, Ct)).IsSuccess);

        var log = new RecordingLogger();

        await ReconcileAsync(logger: log);

        var warning = Assert.Single(log.Warnings);
        Assert.Contains(transactionId, warning, StringComparison.Ordinal);
        Assert.Contains(seeded.RmaNumber, warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same number in two currencies is not the same money, and a comparison that only looks at
    /// <c>Amount</c> cannot see the difference.
    /// </summary>
    [Fact]
    public async Task A_charge_in_another_currency_is_a_disagreement_at_the_same_number()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7), currency: "USD");

        var report = await ReconcileAsync();

        var disagreement = Assert.Single(report.Disagreements);
        Assert.Equal(PaymentStatus.Authorized, disagreement.Expected);
        Assert.Equal(PaymentStatus.Authorized, disagreement.Provider);
        Assert.Equal(new Money(69m, "USD"), disagreement.ExpectedAmount);
        Assert.Equal(new Money(69m, "EUR"), disagreement.ProviderAmount);
    }

    [Fact]
    public async Task A_transaction_the_provider_cannot_answer_for_is_reported_and_not_filed()
    {
        // Nothing was ever authorised under this id: the gateway refuses to answer, which is not a
        // disagreement and must not put a review item in the queue.
        await SeedAsync(RmaRequestStatus.Approved, "pi_never_seen", Now.AddDays(-2));

        var report = await ReconcileAsync();

        Assert.Equal(1, report.Checked);
        Assert.Empty(report.Disagreements);

        // The entry has to say which return and which transaction: an unanswered question with no
        // subject is a line in a log nobody can act on.
        var unanswered = Assert.Single(report.Unanswered);
        Assert.Contains("RMA-2026-", unanswered, StringComparison.Ordinal);
        Assert.Contains("pi_never_seen", unanswered, StringComparison.Ordinal);

        await using var check = _database.CreateContext();
        Assert.Equal(0, await check.ReviewItems.CountAsync(Ct));
    }

    [Fact]
    public async Task A_row_written_inside_the_window_is_not_asked_about()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddMinutes(-5));

        var report = await ReconcileAsync();

        // A delivery that arrived writes the row, so a row nobody has touched is the shape of one
        // that never arrived. Recent rows are somebody else's business.
        Assert.Equal(0, report.Checked);
        Assert.Empty(report.Disagreements);
    }

    [Fact]
    public async Task A_second_run_does_not_file_the_same_disagreement_again()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));
        await _gateway.CaptureAsync(transactionId, Ct);

        await ReconcileAsync();

        var second = await ReconcileAsync();

        // Still reported — the drift has not gone away — but not filed twice: an overnight run would
        // otherwise bury the queue in identical items.
        Assert.Single(second.Disagreements);

        await using var check = _database.CreateContext();
        Assert.Equal(1, await check.ReviewItems.CountAsync(Ct));
    }

    [Fact]
    public async Task A_resolved_item_allows_the_drift_to_be_filed_again()
    {
        var transactionId = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, transactionId, Now.AddHours(-7));
        await _gateway.CaptureAsync(transactionId, Ct);

        await ReconcileAsync();

        await using (var resolve = _database.CreateContext())
        {
            var item = await resolve.ReviewItems.SingleAsync(Ct);
            item.Status = ReviewStatuses.Resolved;
            item.ResolvedBy = "operator-demo";
            item.ResolvedAtUtc = Now;
            item.Resolution = "checked the dashboard, capture is expected";
            await resolve.SaveChangesAsync(Ct);
        }

        await ReconcileAsync();

        await using var check = _database.CreateContext();
        Assert.Equal(2, await check.ReviewItems.CountAsync(Ct));
    }

    /// <summary>
    /// The summary line is the only record a quiet run leaves. A filed item speaks for itself, but a
    /// run that found nothing writes no item and no warning, so a log that says nothing and a run
    /// that did nothing read the same from the operator's side.
    /// </summary>
    [Fact]
    public async Task The_summary_line_counts_what_the_run_looked_at()
    {
        var agreed = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.AwaitingShipment, agreed, Now.AddDays(-3));

        var drifted = await AuthoriseAsync();
        await SeedAsync(RmaRequestStatus.Approved, drifted, Now.AddHours(-7));
        Assert.True((await _gateway.CaptureAsync(drifted, Ct)).IsSuccess);

        var log = new RecordingLogger();

        await ReconcileAsync(logger: log);

        Assert.Equal(
            "Payment reconciliation: 2 checked, 1 agreed, 1 disagreed, 0 unanswered",
            Assert.Single(log.Information));
    }

    private async Task<string> AuthoriseAsync()
    {
        var receipt = await _gateway.AuthorizeAsync(
            new PaymentAuthorizationRequest
            {
                RmaNumber = "RMA-2026-" + Guid.NewGuid().ToString("N")[..5],
                Amount = new Money(69m, "EUR"),
                Purpose = PaymentPurpose.Deposit,
                CaptureMode = PaymentCaptureMode.ManualLater,
                CustomerEmail = "customer@example.test",
            },
            Ct);

        Assert.True(receipt.IsSuccess);

        return receipt.Value!.TransactionId;
    }

    private async Task<(Guid Id, string RmaNumber)> SeedAsync(
        RmaRequestStatus status,
        string transactionId,
        DateTimeOffset updatedAtUtc,
        decimal deposit = 69m,
        string currency = "EUR")
    {
        await using var db = _database.CreateContext();

        var request = new RmaRequest
        {
            Id = Guid.NewGuid(),
            RmaNumber = "RMA-2026-" + Guid.NewGuid().ToString("N")[..5],
            Status = status,
            Kind = RmaRequestKind.PaidRepair,
            CreatedAtUtc = updatedAtUtc,
            UpdatedAtUtc = updatedAtUtc,
            PaymentTransactionId = transactionId,
            DepositAmount = deposit,
            CurrencyCode = currency,
        };

        db.RmaRequests.Add(request);

        await db.SaveChangesAsync(Ct);

        return (request.Id, request.RmaNumber);
    }

    private async Task<PaymentReconciliationReport> ReconcileAsync(
        TimeSpan? staleAfter = null,
        int? take = null,
        ILogger<PaymentReconciler>? logger = null)
    {
        await using var db = _database.CreateContext();

        var reconciler = new PaymentReconciler(
            new RmaRepository(db),
            _gateway,
            new EfOperationsRepository(db),
            new DirectReviewQueue(db),
            new FakeClock(Now),
            logger ?? NullLogger<PaymentReconciler>.Instance);

        return await reconciler.RunAsync(
            staleAfter ?? PaymentReconciler.DefaultStaleAfter,
            take ?? PaymentReconciler.DefaultTake,
            Ct);
    }

    /// <summary>Keeps the warnings a run wrote, so the line can be asserted rather than assumed.</summary>
    private sealed class RecordingLogger : ILogger<PaymentReconciler>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Information { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
            {
                Information.Add(formatter(state, exception));
            }

            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>
    /// Files straight into the context the run is already using. The production queue opens its own
    /// scope, which a test has no host to provide; what matters here is that the item is written.
    /// </summary>
    private sealed class DirectReviewQueue(RmaDbContext db) : IReviewQueue
    {
        public async Task AddAsync(ReviewItem item, CancellationToken cancellationToken)
        {
            db.ReviewItems.Add(item);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
