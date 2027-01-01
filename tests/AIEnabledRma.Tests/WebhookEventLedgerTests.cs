using System.Data.Common;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AIEnabledRma.Tests;

/// <summary>
/// The ledger the web host registers, against a real server: the property being claimed is that the
/// database's primary key decides which delivery is the first, and an in-memory double cannot show
/// that the unique constraint is there at all. The second property is the one that matters more: a
/// delivery is never recorded as handled unless what it asked for was filed in the same transaction.
/// </summary>
public sealed class WebhookEventLedgerTests
{
    private static readonly Func<RmaDbContext, Task> MigratedTemplate =
        db => db.Database.MigrateAsync(CancellationToken.None);

    private static async Task<LiveDatabase> NewDatabaseAsync()
    {
        var database = new LiveDatabase("rma_webhook", MigratedTemplate);
        await database.InitializeAsync();
        return database;
    }

    private static AIEnabledRma.Domain.Operations.ReviewItem Item(Guid id, DateTimeOffset at) => new()
    {
        Id = id,
        CreatedAtUtc = at,
        Source = ReviewSources.PaymentFailed,
        Reason = "Stripe:payment_intent.payment_failed",
        Explanation = "PaymentIntent pi_test for RMA-2026-00001.",
    };

    /// <summary>An item and the return its delivery names, which the ledger links before filing it.</summary>
    private static WebhookEffect Effect(Guid id, DateTimeOffset at, string? rmaNumber = null) =>
        new(Item(id, at), rmaNumber);

    private static async Task<RmaRequest> SeedReturnAsync(
        LiveDatabase database,
        string rmaNumber,
        DateTimeOffset at,
        CancellationToken ct)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            FirstName = "Synthetic",
            LastName = "Customer",
            Email = "synthetic@example.test",
            PhoneNumber = "+10000000000",
            CreatedAtUtc = at,
        };
        var request = new RmaRequest
        {
            Id = Guid.NewGuid(),
            RmaNumber = rmaNumber,
            CustomerId = customer.Id,
            Status = RmaRequestStatus.Approved,
            Kind = RmaRequestKind.PaidRepair,
            CreatedAtUtc = at,
            UpdatedAtUtc = at,
        };

        await using var setup = database.CreateContext();
        setup.Customers.Add(customer);
        setup.RmaRequests.Add(request);
        await setup.SaveChangesAsync(ct);

        return request;
    }

    /// <summary>
    /// The ledger's contract starts with the argument: a null delivery is refused as a caller error,
    /// not dereferenced inside the transaction. Without the guard the failure arrives as a
    /// <see cref="NullReferenceException"/> from the first property read, which says "a bug" instead
    /// of "you passed nothing", and it arrives only after a transaction has been opened.
    /// </summary>
    [Fact]
    public async Task A_null_delivery_is_refused_before_anything_is_opened()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            await Assert.ThrowsAsync<ArgumentNullException>(
                () => ledger.TryAcceptAsync(null!, null, ct));
        }
    }

    [Fact]
    public async Task The_same_delivery_is_recorded_once()
    {
        await using var database = await NewDatabaseAsync();

        var at = DateTimeOffset.UtcNow;

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_same", Type = "payment_intent.canceled", ReceivedAtUtc = at },
                Effect(Guid.NewGuid(), at),
                TestContext.Current.CancellationToken));

            // The retry files nothing: the first delivery's item is the only one that should exist.
            Assert.False(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_same", Type = "payment_intent.canceled", ReceivedAtUtc = at },
                Effect(Guid.NewGuid(), at),
                TestContext.Current.CancellationToken));

            // A refused delivery must not poison the context: the next distinct event has to be filed.
            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_other", Type = "payment_intent.payment_failed", ReceivedAtUtc = at },
                Effect(Guid.NewGuid(), at),
                TestContext.Current.CancellationToken));
        }

        await using (var check = database.CreateContext())
        {
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal(2, await check.WebhookEvents.CountAsync(ct));
            Assert.Equal(2, await check.ReviewItems.CountAsync(ct));
        }
    }

    [Fact]
    public async Task A_cancelled_duplicate_delivery_does_not_report_the_event_as_handled()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var delivery = new ProcessedWebhookEvent
        {
            EventId = "evt_duplicate_cancel",
            Type = "payment_intent.canceled",
            ReceivedAtUtc = at,
        };

        await using (var first = database.CreateContext())
        {
            Assert.True(await new EfWebhookEventLedger(first).TryAcceptAsync(
                delivery,
                Effect(Guid.NewGuid(), at),
                ct));
        }

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interceptor = new CancelAfterDuplicateInsert(cancelled);

        await using (var duplicate = database.CreateContext(interceptor))
        {
            var ledger = new EfWebhookEventLedger(duplicate);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ledger.TryAcceptAsync(delivery, Effect(Guid.NewGuid(), at), cancelled.Token));
        }

        await using var check = database.CreateContext();
        Assert.Equal(1, await check.WebhookEvents.CountAsync(ct));
        Assert.Equal(1, await check.ReviewItems.CountAsync(ct));
    }

    /// <summary>
    /// A blank number is answered without a lookup, and the absence of the query is the observation:
    /// the answer and the row filed are the same either way, so only the round trip distinguishes the
    /// guard from carrying on to a key that cannot match.
    /// </summary>
    [Fact]
    public async Task A_blank_number_is_answered_without_a_lookup()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;

        var at = DateTimeOffset.UtcNow;
        var watcher = new CommandWatcher();

        await using (var db = database.CreateContext(watcher))
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_blank",
                    Type = "payment_intent.payment_failed",
                    ReceivedAtUtc = at,
                },
                Effect(Guid.NewGuid(), at, rmaNumber: "   "),
                ct));
        }

        Assert.DoesNotContain(
            watcher.Commands,
            sql => sql.Contains("rma_requests", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Two events about one refund have different event ids, so the primary key on the delivery does
    /// not recognise the repeat. The provider's refund id does: the second delivery updates the first
    /// item's state instead of filing a second case.
    /// </summary>
    [Fact]
    public async Task Two_deliveries_for_one_refund_file_one_item_and_update_its_state()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_refund_pending", Type = "charge.refunded", ReceivedAtUtc = at },
                Refund(firstId, at, "re_dup", "pending"),
                ct));

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_refund_succeeded", Type = "charge.refunded", ReceivedAtUtc = at },
                Refund(secondId, at, "re_dup", "succeeded"),
                ct));
        }

        await using (var check = database.CreateContext())
        {
            Assert.Equal(2, await check.WebhookEvents.CountAsync(ct));
            var item = await check.ReviewItems.SingleAsync(ct);

            Assert.Equal(firstId, item.Id);
            Assert.Equal("re_dup", item.ProviderId);
            Assert.Equal("succeeded", item.ProviderState);
            Assert.Equal(69m, item.ProviderAmount);
            Assert.Equal("USD", item.ProviderCurrencyCode);
        }
    }

    /// <summary>
    /// The closure of a dispute is a new event for the same dispute id. It updates the open item's
    /// state and can add the return link the first delivery did not carry.
    /// </summary>
    [Fact]
    public async Task A_dispute_closure_updates_the_existing_item_and_links_its_return()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var firstId = Guid.NewGuid();
        var request = await SeedReturnAsync(database, "RMA-2026-70002", at, ct);

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_dispute_open", Type = "charge.dispute.created", ReceivedAtUtc = at },
                Dispute(firstId, at, "dp_dup", "needs_response", "Stripe:charge.dispute.created", rmaNumber: null),
                ct));

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent { EventId = "evt_dispute_closed", Type = "charge.dispute.closed", ReceivedAtUtc = at },
                Dispute(Guid.NewGuid(), at, "dp_dup", "won", "Stripe:charge.dispute.closed", "RMA-2026-70002"),
                ct));
        }

        await using (var check = database.CreateContext())
        {
            Assert.Equal(2, await check.WebhookEvents.CountAsync(ct));
            var item = await check.ReviewItems.SingleAsync(ct);

            Assert.Equal(firstId, item.Id);
            Assert.Equal("dp_dup", item.ProviderId);
            Assert.Equal("won", item.ProviderState);
            Assert.Equal("Stripe:charge.dispute.closed", item.Reason);
            Assert.Equal(request.Id, item.RmaRequestId);
            Assert.Equal(request.CustomerId, item.CustomerId);
        }
    }

    private static WebhookEffect ProviderEffect(
        Guid id,
        DateTimeOffset at,
        string providerId,
        decimal? amount,
        string? currency,
        string? explanation,
        string? rmaNumber = null,
        string state = "pending",
        string source = ReviewSources.PaymentRefunded,
        string reason = "Stripe:charge.refunded") =>
        new(
            new ReviewItem
            {
                Id = id,
                CreatedAtUtc = at,
                Source = source,
                Reason = reason,
                Explanation = explanation,
                ProviderAmount = amount,
                ProviderCurrencyCode = currency,
                ProviderId = providerId,
                ProviderState = state,
            },
            rmaNumber);

    private static WebhookEffect Refund(Guid id, DateTimeOffset at, string providerId, string state) =>
        ProviderEffect(
            id,
            at,
            providerId,
            69m,
            "USD",
            $"Refund {providerId} on charge ch_dup for pi_dup for an unknown return 69.00 USD.",
            state: state);

    private static WebhookEffect Dispute(
        Guid id,
        DateTimeOffset at,
        string providerId,
        string state,
        string reason,
        string? rmaNumber) =>
        ProviderEffect(
            id,
            at,
            providerId,
            69m,
            "USD",
            $"Dispute {providerId} on pi_dup for {rmaNumber ?? "an unknown return"} 69.00 USD.",
            rmaNumber,
            state,
            ReviewSources.PaymentDisputed,
            reason);

    private static async Task AcceptPairAsync(
        EfWebhookEventLedger ledger,
        string providerId,
        DateTimeOffset at,
        WebhookEffect first,
        WebhookEffect second,
        CancellationToken ct,
        string firstType = "charge.refunded",
        string secondType = "charge.refunded")
    {
        Assert.True(await ledger.TryAcceptAsync(
            new ProcessedWebhookEvent
            {
                EventId = $"evt_{providerId}_first",
                Type = firstType,
                ReceivedAtUtc = at,
            },
            first,
            ct));

        Assert.True(await ledger.TryAcceptAsync(
            new ProcessedWebhookEvent
            {
                EventId = $"evt_{providerId}_second",
                Type = secondType,
                ReceivedAtUtc = at.AddSeconds(1),
            },
            second,
            ct));
    }

    private sealed class CancelAfterDuplicateInsert(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (result == 0
                && command.CommandText.Contains("webhook_events", StringComparison.OrdinalIgnoreCase))
            {
                cancellation.Cancel();
            }

            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Records the text of every command the context sends, so a test can assert none did.</summary>
    private sealed class CommandWatcher : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// The item a failed payment files has to be openable from the queue. The delivery names the
    /// return in the provider's metadata, and the ledger resolves it in the same transaction, so the
    /// row points at the return instead of only quoting its number in a sentence.
    /// </summary>
    [Fact]
    public async Task A_delivery_naming_a_return_links_the_item_to_it()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var request = await SeedReturnAsync(database, "RMA-2026-70001", at, ct);

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_link",
                    Type = "payment_intent.payment_failed",
                    ReceivedAtUtc = at,
                },
                Effect(Guid.NewGuid(), at, "RMA-2026-70001"),
                ct));
        }

        await using (var check = database.CreateContext())
        {
            var item = await check.ReviewItems.SingleAsync(ct);

            Assert.Equal(request.Id, item.RmaRequestId);
            Assert.Equal(request.CustomerId, item.CustomerId);
        }
    }

    /// <summary>
    /// A number that matches nothing leaves the item unlinked rather than unmade: the payment still
    /// failed, and dropping the delivery over the link would trade a visible payment for a tidy
    /// foreign key.
    /// </summary>
    [Fact]
    public async Task A_delivery_naming_a_return_that_does_not_exist_is_still_filed()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_link_missing",
                    Type = "payment_intent.payment_failed",
                    ReceivedAtUtc = at,
                },
                Effect(Guid.NewGuid(), at, "RMA-2026-79999"),
                ct));
        }

        await using (var check = database.CreateContext())
        {
            var item = await check.ReviewItems.SingleAsync(ct);

            Assert.Null(item.RmaRequestId);
            Assert.Null(item.CustomerId);
        }
    }

    /// <summary>
    /// The failure this contract exists for. Recorded first and filed second, a delivery whose filing
    /// failed — a deadlock, a restart, a context that will not save — leaves a row saying "handled"
    /// and no review item, and Stripe's retry is answered as a repeat. The payment is then never seen
    /// by a person, which is a worse outcome than the duplicate the ledger prevents.
    /// </summary>
    [Fact]
    public async Task A_delivery_whose_item_could_not_be_filed_is_not_recorded()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var taken = Guid.NewGuid();

        await using (var setup = database.CreateContext())
        {
            // An item that already owns this id, so the effect below cannot be inserted.
            setup.ReviewItems.Add(Item(taken, at));
            await setup.SaveChangesAsync(ct);
        }

        var delivery = new ProcessedWebhookEvent
        {
            EventId = "evt_effect_fails",
            Type = "payment_intent.payment_failed",
            ReceivedAtUtc = at,
        };

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            await Assert.ThrowsAnyAsync<Exception>(() => ledger.TryAcceptAsync(delivery, Effect(taken, at), ct));
        }

        await using (var check = database.CreateContext())
        {
            Assert.Equal(0, await check.WebhookEvents.CountAsync(ct));
        }

        // The retry is answered as a first delivery, exactly as Stripe needs it to be, and its item
        // is filed.
        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(delivery, Effect(Guid.NewGuid(), at), ct));
        }

        await using (var check = database.CreateContext())
        {
            Assert.Equal(1, await check.WebhookEvents.CountAsync(ct));
            Assert.Equal(2, await check.ReviewItems.CountAsync(ct));
        }
    }

    [Fact]
    public async Task A_blank_provider_id_files_the_item_without_taking_the_provider_lock()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;

        var watcher = new CommandWatcher();

        await using (var db = database.CreateContext(watcher))
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_blank_provider",
                    Type = "payment_intent.payment_failed",
                    ReceivedAtUtc = at,
                },
                ProviderEffect(Guid.NewGuid(), at, "   ", amount: null, currency: null, explanation: "No provider id."),
                ct));
        }

        // A blank provider id cannot name a second delivery of one provider object: the branch files
        // the item and returns before the advisory lock and the provider lookup.
        Assert.DoesNotContain(
            watcher.Commands,
            sql => sql.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            watcher.Commands,
            sql => sql.Contains("review_items", StringComparison.OrdinalIgnoreCase)
                   && sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase));

        await using var check = database.CreateContext();
        Assert.Equal(1, await check.ReviewItems.CountAsync(ct));
    }

    [Fact]
    public async Task A_provider_item_takes_the_provider_lock_before_it_looks_for_an_existing_item()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;

        var watcher = new CommandWatcher();

        await using (var db = database.CreateContext(watcher))
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_provider_lock",
                    Type = "charge.refunded",
                    ReceivedAtUtc = at,
                },
                ProviderEffect(Guid.NewGuid(), at, "re_lock", 69m, "USD", "Refund event."),
                ct));
        }

        var lockIndex = watcher.Commands.FindIndex(
            sql => sql.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase));
        var lookupIndex = watcher.Commands.FindIndex(
            sql => sql.Contains("review_items", StringComparison.OrdinalIgnoreCase)
                   && sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase));

        Assert.True(lockIndex >= 0, "the provider item was filed without taking the advisory lock");
        Assert.True(lookupIndex > lockIndex, "the existing item was looked up before the provider lock was taken");

        await using var check = database.CreateContext();
        Assert.Equal(1, await check.ReviewItems.CountAsync(ct));
    }

    [Fact]
    public async Task A_first_provider_item_naming_a_return_is_linked_to_it()
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var request = await SeedReturnAsync(database, "RMA-2026-70003", at, ct);

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            Assert.True(await ledger.TryAcceptAsync(
                new ProcessedWebhookEvent
                {
                    EventId = "evt_provider_link",
                    Type = "charge.refunded",
                    ReceivedAtUtc = at,
                },
                ProviderEffect(Guid.NewGuid(), at, "re_first_link", 69m, "USD", "Refund for return.", "RMA-2026-70003"),
                ct));
        }

        await using (var check = database.CreateContext())
        {
            var item = await check.ReviewItems.SingleAsync(ct);

            Assert.Equal(request.Id, item.RmaRequestId);
            Assert.Equal(request.CustomerId, item.CustomerId);
        }
    }

    [Theory]
    [InlineData("re_money_update", 50, "EUR", 50, "EUR")]
    [InlineData("re_money_missing_amount", null, "EUR", 69, "USD")]
    [InlineData("re_money_blank_currency", 50, "   ", 69, "USD")]
    [InlineData("re_money_empty_currency", 50, "", 69, "USD")]
    [InlineData("re_money_null_currency", 50, null, 69, "USD")]
    public async Task A_provider_merge_updates_money_only_when_the_delivery_carries_both_halves(
        string providerId,
        int? secondAmount,
        string? secondCurrency,
        int expectedAmount,
        string expectedCurrency)
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            await AcceptPairAsync(
                ledger,
                providerId,
                at,
                ProviderEffect(Guid.NewGuid(), at, providerId, 69m, "USD", "First refund event."),
                ProviderEffect(
                    Guid.NewGuid(),
                    at.AddSeconds(1),
                    providerId,
                    (decimal?)secondAmount,
                    secondCurrency,
                    "Second refund event.",
                    state: "succeeded"),
                ct);
        }

        await using var check = database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(item => item.ProviderId == providerId, ct);

        Assert.Equal((decimal?)expectedAmount, item.ProviderAmount);
        Assert.Equal(expectedCurrency, item.ProviderCurrencyCode);
        Assert.Equal("succeeded", item.ProviderState);
    }

    [Theory]
    [InlineData("dp_explanation_linked_update", "RMA-2026-70004", "RMA-2026-70004", "First linked explanation.", "Second linked explanation.", "Second linked explanation.")]
    [InlineData("dp_explanation_unlinked_update", null, null, "First unlinked explanation.", "Second unlinked explanation.", "Second unlinked explanation.")]
    [InlineData("dp_explanation_linked_keeps_null_number", "RMA-2026-70004", null, "Keep linked explanation.", "Must not replace linked explanation.", "Keep linked explanation.")]
    [InlineData("dp_explanation_linked_keeps_empty_number", "RMA-2026-70004", "", "Keep linked explanation.", "Must not replace linked explanation.", "Keep linked explanation.")]
    [InlineData("dp_explanation_unlinked_keeps_null", null, null, "Original explanation.", null, "Original explanation.")]
    [InlineData("dp_explanation_unlinked_keeps_empty", null, null, "Original explanation.", "", "Original explanation.")]
    [InlineData("dp_explanation_unlinked_keeps_whitespace", null, null, "Original explanation.", "   ", "Original explanation.")]
    public async Task A_provider_merge_updates_the_explanation_only_when_the_link_rule_allows_it(
        string providerId,
        string? firstRma,
        string? secondRma,
        string? firstExplanation,
        string? secondExplanation,
        string expectedExplanation)
    {
        await using var database = await NewDatabaseAsync();

        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        var request = await SeedReturnAsync(database, "RMA-2026-70004", at, ct);

        await using (var db = database.CreateContext())
        {
            var ledger = new EfWebhookEventLedger(db);

            await AcceptPairAsync(
                ledger,
                providerId,
                at,
                ProviderEffect(
                    Guid.NewGuid(),
                    at,
                    providerId,
                    69m,
                    "USD",
                    firstExplanation,
                    firstRma,
                    "needs_response",
                    ReviewSources.PaymentDisputed,
                    "Stripe:charge.dispute.created"),
                ProviderEffect(
                    Guid.NewGuid(),
                    at.AddSeconds(1),
                    providerId,
                    69m,
                    "USD",
                    secondExplanation,
                    secondRma,
                    "won",
                    ReviewSources.PaymentDisputed,
                    "Stripe:charge.dispute.closed"),
                ct,
                "charge.dispute.created",
                "charge.dispute.closed");
        }

        await using var check = database.CreateContext();
        var item = await check.ReviewItems.SingleAsync(item => item.ProviderId == providerId, ct);

        Assert.Equal(expectedExplanation, item.Explanation);

        if (firstRma is null)
        {
            Assert.Null(item.RmaRequestId);
            Assert.Null(item.CustomerId);
        }
        else
        {
            Assert.Equal(request.Id, item.RmaRequestId);
            Assert.Equal(request.CustomerId, item.CustomerId);
        }
    }
}
