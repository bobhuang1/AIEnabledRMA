using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Common;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The operator's actions on a return, branch by branch, against in-memory doubles.
/// </summary>
/// <remarks>
/// <para>
/// The operations mutation shard reported 79 of its 141 mutants surviving, and the reason was that
/// this service had no test of its own: <c>RequestConcurrencyTests</c> exercises it through PostgreSQL
/// on the two money transitions, and everything else — every refusal, every message an operator reads,
/// whether the attempt was audited, whether a timestamp was written — was reached only by accident, if
/// at all. A mutant that flips <c>false</c> to <c>true</c> in a refusal, or empties the sentence beside
/// it, survived because no assertion named either.
/// </para>
/// <para>
/// These are deliberately not live-database tests. What a mutant pays is the filter its shard runs, and
/// the filter is already 149 s; 30 tests that each created a database would add a minute to every one
/// of the shard's 141 mutants. The concurrency token itself stays where it can only be proved — against
/// real rows — in <c>RequestConcurrencyTests</c>; here the unit of work is told to fail on a chosen save,
/// which is what a row that moved underneath the read looks like to the service.
/// </para>
/// <para>
/// The message texts are repeated here rather than read from the type. They are private constants
/// because the wording is the product: an operator reads them and decides what to do next, so a test
/// that asserted <c>result.Succeeded == false</c> alone would let a blank message through, which is the
/// exact mutant (<c>String mutation -&gt; ""</c>) this file exists to kill.
/// </para>
/// </remarks>
public sealed class OperatorServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The clock after the action, so a write of <c>UpdatedAtUtc</c> is visible rather than coincident.</summary>
    private static readonly DateTimeOffset Later = Now.AddHours(1);

    private const string ConflictMessage =
        "Another person changed this return while you were working on it, so nothing was saved. "
        + "Reload the return and check its current state before trying again.";

    private const string ConflictReviewMessage =
        "Another person changed this item while you were looking at it, so nothing was saved. "
        + "Reload the queue and check its current state before trying again.";

    private const string ConflictDetail = "refused: the return changed since it was read";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Receiving_a_return_awaiting_shipment_moves_it_to_received_and_audits_the_operator()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.AwaitingShipment));

        var result = await harness.Service.MarkReceivedAsync(harness.Rma.Requests[0].Id, "operator-one", Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("Marked as received.", result.Message);

        var request = harness.Rma.Requests[0];

        Assert.Equal(RmaRequestStatus.Received, request.Status);

        // The row is written by the save that follows, and its timestamp is what the dashboard sorts on:
        // a success that skipped it leaves the return looking untouched since it was created.
        Assert.Equal(Later, request.UpdatedAtUtc);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.True(action.Succeeded);
        Assert.Equal("receive", action.Action);
        Assert.Equal("operator-one", action.Operator);
        Assert.Equal(request.RmaNumber, action.Target);
        Assert.Null(action.Detail);
        Assert.Equal(Later, action.AtUtc);

        Assert.True(harness.UnitOfWork.Saves == 1, $"the action was saved {harness.UnitOfWork.Saves} times, not once");

        // "ok" rather than "refused": the log line is what an operator support call is answered from.
        Assert.Contains(harness.Logger.Entries, entry => entry.Level == LogLevel.Information && entry.Message.EndsWith(": ok", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RmaRequestStatus.Received)]
    [InlineData(RmaRequestStatus.Approved)]
    [InlineData(RmaRequestStatus.Cancelled)]
    public async Task Receiving_a_return_in_another_status_is_refused_and_names_the_status(RmaRequestStatus status)
    {
        var harness = new Harness().With(Request(status));

        var result = await harness.Service.MarkReceivedAsync(harness.Rma.Requests[0].Id, "operator-one", Ct);

        Assert.False(result.Succeeded, "a return that is not awaiting shipment was marked received");
        Assert.Equal($"Only a return awaiting shipment can be received (it is {status}).", result.Message);

        Assert.Equal(status, harness.Rma.Requests[0].Status);
        Assert.Equal(Now, harness.Rma.Requests[0].UpdatedAtUtc);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);

        Assert.Contains(harness.Logger.Entries, entry => entry.Message.EndsWith(": refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missing_return_is_refused_and_the_attempt_is_audited()
    {
        var harness = new Harness();
        var missing = Guid.NewGuid();

        var result = await harness.Service.MarkReceivedAsync(missing, "operator-one", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Return not found.", result.Message);

        // The attempt is the only thing there is to record, and it is recorded as a refusal against the
        // id the operator typed rather than against a return that could not be found.
        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);
        Assert.Equal(missing.ToString(), action.Target);
        Assert.True(harness.UnitOfWork.Saves == 1, $"the refusal was saved {harness.UnitOfWork.Saves} times, not once");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task A_blank_operator_name_is_refused_before_anything_is_read(string? operatorName)
    {
        var harness = new Harness().With(Request(RmaRequestStatus.AwaitingShipment));

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => harness.Service.MarkReceivedAsync(harness.Rma.Requests[0].Id, operatorName!, Ct));

        // Nothing recorded, because there is nobody to attribute it to.
        Assert.Empty(harness.Operations.Actions);
        Assert.Equal(0, harness.UnitOfWork.Saves);
    }

    [Fact]
    public async Task Capturing_without_an_inspection_note_is_refused()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, transactionId: "pi_1", deposit: 69m));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "  ", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Record what the inspection found before capturing.", result.Message);
        Assert.Empty(harness.Payments.Captures);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task Capturing_before_the_item_is_received_is_refused()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.AwaitingShipment, transactionId: "pi_1", deposit: 69m));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(
            "Capture happens after the item is received and inspected (it is AwaitingShipment).",
            result.Message);

        Assert.Equal(RmaRequestStatus.AwaitingShipment, harness.Rma.Requests[0].Status);
        Assert.Empty(harness.Payments.Captures);
    }

    /// <summary>
    /// Both halves of the guard, and the zero end of it: no transaction means nothing was authorised,
    /// and an amount of zero means the authorisation is for nothing. A guard that asked for both at
    /// once would capture when only one is wrong.
    /// </summary>
    [Theory]
    [InlineData(null, 69)]
    [InlineData("", 69)]
    [InlineData("pi_1", 0)]
    [InlineData("pi_1", -5)]
    [InlineData(null, 0)]
    public async Task Capturing_a_return_with_no_authorised_fee_is_refused(string? transactionId, decimal deposit)
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, transactionId, deposit));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("This return has no authorised repair fee to capture.", result.Message);
        Assert.Empty(harness.Payments.Captures);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
    }

    [Fact]
    public async Task A_capture_the_provider_refuses_reports_the_providers_reason()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));
        harness.Payments.CaptureResult = Result<PaymentReceipt>.Failure("card_declined", "The issuer declined the capture.");

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded, "a capture the provider refused was reported as a success");
        Assert.Equal("The issuer declined the capture.", result.Message);

        // Still Received: nothing was captured, so nothing may say the repair started.
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
        Assert.Equal(Now, harness.Rma.Requests[0].UpdatedAtUtc);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
        Assert.Contains(harness.Logger.Entries, entry => entry.Message.EndsWith(": refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_capture_the_provider_refuses_without_a_reason_says_so()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));
        harness.Payments.CaptureResult = Result<PaymentReceipt>.Failure("card_declined", null!);

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);

        // An empty message on a failed capture is an operator with nothing to act on.
        Assert.Equal("The payment provider refused the capture.", result.Message);
    }

    [Fact]
    public async Task Capturing_moves_the_return_to_repair_and_names_the_amount()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded);
        Assert.Equal($"Captured {69m:0.00} EUR; moved to repair.", result.Message);

        var request = harness.Rma.Requests[0];

        Assert.Equal(RmaRequestStatus.InRepair, request.Status);
        Assert.Equal(Later, request.UpdatedAtUtc);
        Assert.Equal(["pi_1"], harness.Payments.Captures);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.True(action.Succeeded);
        Assert.Equal("capture", action.Action);
        Assert.Equal("screen replaced", action.Detail);
        Assert.Equal(69m, action.Amount);
        Assert.Equal("EUR", action.CurrencyCode);

        Assert.Contains(harness.Logger.Entries, entry => entry.Message.EndsWith(": ok", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_currency_specific_limit_applies_instead_of_the_fallback()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 800m, "JPY"));
        harness.Money.MaxCaptureAmounts["JPY"] = 1000m;

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(["pi_1"], harness.Payments.Captures);
    }

    [Fact]
    public async Task A_capture_above_the_limit_with_a_different_approver_succeeds_and_records_the_approval()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 600m));

        var result = await harness.Service.CaptureAsync(
            harness.Rma.Requests[0].Id, "operator-one", "screen replaced", "supervisor-two", Ct);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(["pi_1"], harness.Payments.Captures);

        var action = Assert.Single(harness.Operations.Actions);
        Assert.Equal(600m, action.Amount);
        Assert.Equal("EUR", action.CurrencyCode);
        Assert.Contains("approved by supervisor-two", action.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_capture_above_the_limit_cannot_be_approved_by_the_same_person()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 600m));

        var result = await harness.Service.CaptureAsync(
            harness.Rma.Requests[0].Id, "operator-one", "screen replaced", " Operator-One ", Ct);

        Assert.False(result.Succeeded);
        Assert.Contains("needs a different person to approve it", result.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Payments.Captures);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task A_capture_above_the_approved_limit_is_refused_even_with_an_approver()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 6000m));

        var result = await harness.Service.CaptureAsync(
            harness.Rma.Requests[0].Id, "operator-one", "screen replaced", "supervisor-two", Ct);

        Assert.False(result.Succeeded);
        Assert.Contains("above the approved capture limit of 5000.00 EUR", result.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Payments.Captures);
    }

    [Fact]
    public async Task A_capture_past_the_daily_limit_is_refused_before_the_provider()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 400m));
        harness.Operations.Actions.Add(new OperatorAction
        {
            Id = Guid.NewGuid(),
            AtUtc = Later.AddMinutes(-5),
            Operator = "operator-one",
            Action = "capture",
            Target = "RMA-2026-00000",
            Succeeded = true,
            Amount = 1800m,
            CurrencyCode = "EUR",
        });

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);
        Assert.Contains("daily capture limit of 2000.00 EUR", result.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Payments.Captures);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
    }

    [Fact]
    public async Task Capturing_above_the_operator_limit_is_refused_before_the_provider_and_audited()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 600m));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);
        Assert.Contains("capture limit", result.Message, StringComparison.Ordinal);
        Assert.Contains("500.00", result.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Payments.Captures);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task A_capture_exactly_at_the_limit_is_allowed()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 500m));

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(["pi_1"], harness.Payments.Captures);
    }

    [Fact]
    public async Task A_successful_capture_notifies_the_opted_in_customer()
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            FirstName = "Jane",
            LastName = "Smith",
            Email = "jane@example.com",
            PhoneNumber = "555-0100",
            EmailOptIn = true,
        };
        var request = Request(RmaRequestStatus.Received, "pi_1", 69m);
        request.CustomerId = customer.Id;
        var harness = new Harness { Customers = { ById = customer } }.With(request);

        var result = await harness.Service.CaptureAsync(request.Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded, result.Message);
        var stored = Assert.Single(harness.Outbox.Enqueued);
        Assert.Equal(CustomerNotifications.StatusChangedKey(request.RmaNumber, RmaRequestStatus.InRepair), stored.Key);
        var sent = stored.Notification;
        Assert.Equal("jane@example.com", sent.RecipientEmail);
        Assert.Contains(request.RmaNumber, sent.Subject, StringComparison.Ordinal);
        Assert.Contains("in repair", sent.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("InRepair", sent.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_opted_out_customer_is_not_notified()
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            FirstName = "Jane",
            LastName = "Smith",
            Email = "jane@example.com",
            PhoneNumber = "555-0100",
            EmailOptIn = false,
        };
        var request = Request(RmaRequestStatus.Received, "pi_1", 69m);
        request.CustomerId = customer.Id;
        var harness = new Harness { Customers = { ById = customer } }.With(request);

        var result = await harness.Service.CaptureAsync(request.Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded, result.Message);
        Assert.Empty(harness.Outbox.Enqueued);
    }

    [Fact]
    public async Task A_notification_failure_does_not_undo_a_successful_capture_and_is_logged()
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            FirstName = "Jane",
            LastName = "Smith",
            Email = "jane@example.com",
            PhoneNumber = "555-0100",
        };
        var request = Request(RmaRequestStatus.Received, "pi_1", 69m);
        request.CustomerId = customer.Id;
        var harness = new Harness { Customers = { ById = customer } };
        harness.Outbox.Failure = new InvalidOperationException("outbox down");
        harness.With(request);

        var result = await harness.Service.CaptureAsync(request.Id, "operator-one", "screen replaced", Ct);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(RmaRequestStatus.InRepair, request.Status);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("Could not store the status notification", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Voiding_without_a_reason_is_refused()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", " ", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Give a reason for voiding.", result.Message);
        Assert.Empty(harness.Payments.Voids);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
    }

    /// <summary>
    /// Every status the guard names. The guard is one chained pattern, so a mutant can drop a single
    /// disjunct and still refuse the ones either side of it: only a case per status shows the drop.
    /// </summary>
    [Theory]
    [InlineData(RmaRequestStatus.InRepair)]
    [InlineData(RmaRequestStatus.Repaired)]
    [InlineData(RmaRequestStatus.ShippedToCustomer)]
    [InlineData(RmaRequestStatus.Closed)]
    [InlineData(RmaRequestStatus.Cancelled)]
    public async Task Voiding_a_return_that_has_moved_on_is_refused_and_names_its_status(RmaRequestStatus status)
    {
        var harness = new Harness().With(Request(status, "pi_1", 69m));

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", "customer withdrew", Ct);

        Assert.False(result.Succeeded, $"a return in {status} was voided");
        Assert.Equal($"A return in {status} cannot be voided.", result.Message);
        Assert.Equal(status, harness.Rma.Requests[0].Status);
        Assert.Empty(harness.Payments.Voids);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task Voiding_a_return_with_no_authorisation_skips_the_provider_and_cancels_it()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received));

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", "customer withdrew", Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("Authorisation voided and return cancelled.", result.Message);

        // Nothing was authorised, so there is nothing to release; asking a provider to void a
        // transaction that does not exist is how a cancellation becomes a failed cancellation.
        Assert.Empty(harness.Payments.Voids);

        var request = harness.Rma.Requests[0];

        Assert.Equal(RmaRequestStatus.Cancelled, request.Status);
        Assert.Equal("Voided by an operator: customer withdrew", request.CancellationReason);
        Assert.Equal(Later, request.UpdatedAtUtc);
    }

    [Fact]
    public async Task A_void_the_provider_refuses_reports_the_providers_reason()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));
        harness.Payments.VoidResult = Result.Failure("unknown_authorization", "That authorisation could not be found.");

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", "customer withdrew", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("That authorisation could not be found.", result.Message);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
        Assert.Null(harness.Rma.Requests[0].CancellationReason);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task A_void_the_provider_refuses_without_a_reason_says_so()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));
        harness.Payments.VoidResult = Result.Failure("unknown_authorization", null!);

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", "customer withdrew", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("The payment provider refused the void.", result.Message);
    }

    [Fact]
    public async Task Voiding_releases_the_authorisation_and_records_the_reason()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));

        var result = await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", "customer withdrew", Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("Authorisation voided and return cancelled.", result.Message);
        Assert.Equal(["pi_1"], harness.Payments.Voids);

        var request = harness.Rma.Requests[0];

        Assert.Equal(RmaRequestStatus.Cancelled, request.Status);
        Assert.StartsWith("Voided by an operator: ", request.CancellationReason, StringComparison.Ordinal);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.True(action.Succeeded);
        Assert.Equal("void", action.Action);
    }

    /// <summary>
    /// The cancellation reason is a column with a bound, and the operator's words are cut rather than
    /// the save failing. Exactly at the bound is the case a boundary mutant gets wrong.
    /// </summary>
    [Theory]
    [InlineData(450, 400)]
    [InlineData(400, 400)]
    [InlineData(399, 399)]
    public async Task A_void_reason_is_cut_to_the_column(int reasonLength, int storedLength)
    {
        var reason = new string('x', reasonLength);
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));

        await harness.Service.VoidAsync(harness.Rma.Requests[0].Id, "operator-one", reason, Ct);

        Assert.Equal("Voided by an operator: " + new string('x', storedLength), harness.Rma.Requests[0].CancellationReason);
    }

    [Fact]
    public async Task Resolving_an_unknown_item_is_refused_and_the_attempt_is_audited()
    {
        var harness = new Harness();
        var missing = Guid.NewGuid();

        var result = await harness.Service.ResolveReviewItemAsync(missing, "operator-one", "refunded by hand", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Review item not found.", result.Message);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);
        Assert.Equal("resolve-review", action.Action);
        Assert.Equal(missing.ToString(), action.Target);
        Assert.True(harness.UnitOfWork.Saves == 1, $"the refusal was saved {harness.UnitOfWork.Saves} times, not once");
    }

    [Fact]
    public async Task Resolving_without_a_resolution_is_refused()
    {
        var item = Item();
        var harness = new Harness().With(item);

        var result = await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", "   ", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Record how the item was resolved.", result.Message);
        Assert.Equal(ReviewStatuses.Open, item.Status);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task Resolving_an_item_that_is_not_open_is_refused()
    {
        var item = Item();
        item.Status = ReviewStatuses.Resolved;
        var harness = new Harness().With(item);

        var result = await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", "refunded by hand", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("This item is already resolved.", result.Message);
        Assert.Equal(ReviewStatuses.Resolved, item.Status);
        Assert.False(Assert.Single(harness.Operations.Actions).Succeeded);
    }

    [Fact]
    public async Task Resolving_an_open_item_records_who_resolved_it_and_when()
    {
        var item = Item();
        var harness = new Harness().With(item);

        var result = await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", "refunded by hand", Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("Resolved.", result.Message);

        Assert.Equal(ReviewStatuses.Resolved, item.Status);
        Assert.Equal("operator-one", item.ResolvedBy);
        Assert.Equal(Later, item.ResolvedAtUtc);
        Assert.Equal("refunded by hand", item.Resolution);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.True(action.Succeeded);
        Assert.Equal("operator-one", action.Operator);
        Assert.Equal("refunded by hand", action.Detail);
    }

    [Theory]
    [InlineData(2500, 2000)]
    [InlineData(2000, 2000)]
    [InlineData(1999, 1999)]
    public async Task A_resolution_is_cut_to_the_column(int resolutionLength, int storedLength)
    {
        var item = Item();
        var harness = new Harness().With(item);

        await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", new string('r', resolutionLength), Ct);

        Assert.Equal(new string('r', storedLength), item.Resolution);
    }

    /// <summary>
    /// The other operator got there first. The resolution and the audit row were rolled back together,
    /// so the attempt is recorded again as the refusal it was — and the detail keeps the operator's own
    /// words beside the reason, because "refused" alone does not say what was attempted.
    /// </summary>
    [Fact]
    public async Task Another_writer_changing_the_item_refuses_the_resolution_and_audits_the_refusal()
    {
        var item = Item();
        var harness = new Harness().With(item);
        harness.UnitOfWork.ConflictsAtSave = 1;

        var result = await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", "refunded by hand", Ct);

        Assert.False(result.Succeeded, "the losing resolution was reported as a success");
        Assert.Equal(ConflictReviewMessage, result.Message);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);
        Assert.Equal("refunded by hand " + ConflictDetail, action.Detail);

        Assert.True(harness.UnitOfWork.Saves == 2, $"the refusal was saved {harness.UnitOfWork.Saves} times, not twice");

        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("refused, the item changed since it was read", StringComparison.Ordinal)
                     && entry.Message.Contains(item.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_refusal_detail_keeps_the_attempt_and_the_conflict_within_the_column()
    {
        var item = Item();
        var harness = new Harness().With(item);
        harness.UnitOfWork.ConflictsAtSave = 1;

        await harness.Service.ResolveReviewItemAsync(item.Id, "operator-one", new string('r', 2000), Ct);

        var detail = Assert.Single(harness.Operations.Actions).Detail;

        // The column keeps the operator's words and cuts the reason appended after them: 2000 r's and
        // nothing else, rather than a 2039-character value the column would refuse to store.
        Assert.Equal(new string('r', 2000), detail);
    }

    /// <summary>
    /// The same refusal on a return rather than a review item, where the action carries no detail of
    /// its own: what the operator reads is the conflict alone.
    /// </summary>
    [Fact]
    public async Task Another_writer_changing_the_return_refuses_the_action_and_audits_the_refusal()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.AwaitingShipment));
        harness.UnitOfWork.ConflictsAtSave = 1;

        var result = await harness.Service.MarkReceivedAsync(harness.Rma.Requests[0].Id, "operator-one", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ConflictMessage, result.Message);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);
        Assert.Equal(ConflictDetail, action.Detail);
        Assert.True(harness.UnitOfWork.Saves == 2, $"the refusal was saved {harness.UnitOfWork.Saves} times, not twice");

        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("refused, the return changed since it was read", StringComparison.Ordinal));
    }

    /// <summary>
    /// A money transition that lost the row lock, which is the case the lock exists for: the provider
    /// must not have been asked, and the refusal has to be on the record.
    /// </summary>
    [Fact]
    public async Task A_money_transition_that_lost_the_lock_is_refused_before_the_provider_and_audited()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));
        harness.Rma.GuardedTransitionCommits = false;

        var result = await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", "screen replaced", Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ConflictMessage, result.Message);

        // The promise the operator is given — nothing moved — is only true if nothing was asked.
        Assert.Empty(harness.Payments.Captures);
        Assert.Equal(RmaRequestStatus.Received, harness.Rma.Requests[0].Status);
        Assert.Equal(Now, harness.Rma.Requests[0].UpdatedAtUtc);

        var action = Assert.Single(harness.Operations.Actions);

        Assert.False(action.Succeeded);
        Assert.Equal("screen replaced " + ConflictDetail, action.Detail);
        Assert.True(harness.UnitOfWork.Saves == 1, $"the refusal was saved {harness.UnitOfWork.Saves} times, not once");

        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("refused before the payment provider was called", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2001, 2000)]
    [InlineData(2000, 2000)]
    public async Task An_inspection_note_is_cut_to_the_audit_column(int noteLength, int storedLength)
    {
        var harness = new Harness().With(Request(RmaRequestStatus.Received, "pi_1", 69m));

        await harness.Service.CaptureAsync(harness.Rma.Requests[0].Id, "operator-one", new string('n', noteLength), Ct);

        Assert.Equal(new string('n', storedLength), Assert.Single(harness.Operations.Actions).Detail);
    }

    [Fact]
    public async Task An_operator_name_too_long_for_the_column_is_cut()
    {
        var harness = new Harness().With(Request(RmaRequestStatus.AwaitingShipment));

        await harness.Service.MarkReceivedAsync(harness.Rma.Requests[0].Id, new string('o', 300), Ct);

        Assert.Equal(256, Assert.Single(harness.Operations.Actions).Operator.Length);
    }

    /// <summary>
    /// The reason code carries the provider state and nothing else: read case-insensitively, a reason
    /// that only differs by case would decode to a state the provider never reported.
    /// </summary>
    [Theory]
    [InlineData("PaymentMismatch:Captured", PaymentStatus.Captured)]
    [InlineData("PaymentMismatch:Authorized", PaymentStatus.Authorized)]
    [InlineData("PaymentMismatch:Voided", PaymentStatus.Voided)]
    [InlineData("PaymentMismatch:Failed", PaymentStatus.Failed)]
    public void A_mismatch_reason_names_the_provider_state(string reason, PaymentStatus expected)
    {
        Assert.Equal(expected, PaymentMismatchReason.ProviderStatusIn(reason));

        var item = Item();
        item.Reason = reason;

        Assert.Equal(expected, item.ProviderStatus);
    }

    [Theory]
    [InlineData("PaymentMismatch:captured")]
    [InlineData("PaymentMismatch:nonsense")]
    [InlineData("PaymentMismatch:")]
    [InlineData("authorisation refused")]
    [InlineData("")]
    public void A_reason_that_is_not_a_mismatch_code_names_no_provider_state(string reason)
    {
        Assert.Null(PaymentMismatchReason.ProviderStatusIn(reason));

        var item = Item();
        item.Reason = reason;

        Assert.Null(item.ProviderStatus);
    }

    [Fact]
    public void The_mismatch_code_is_the_prefix_and_the_state_together()
    {
        Assert.Equal("PaymentMismatch:Captured", PaymentMismatchReason.For(PaymentStatus.Captured));
        Assert.Equal("PaymentMismatch:Failed", PaymentMismatchReason.For(PaymentStatus.Failed));
    }

    private static RmaRequest Request(
        RmaRequestStatus status,
        string? transactionId = null,
        decimal deposit = 0m,
        string currency = "EUR") => new()
    {
        Id = Guid.NewGuid(),
        RmaNumber = "RMA-2026-00001",
        Status = status,
        Kind = RmaRequestKind.Warranty,
        CreatedAtUtc = Now,
        UpdatedAtUtc = Now,
        CurrencyCode = currency,
        PaymentTransactionId = transactionId,
        DepositAmount = deposit,
    };

    private static ReviewItem Item() => new()
    {
        Id = Guid.NewGuid(),
        CreatedAtUtc = Now,
        Source = ReviewSources.StartRefused,
        Reason = "the policy asked for a human",
    };

    /// <summary>
    /// One service and the doubles behind it, with the clock already moved past the seeded rows so a
    /// timestamp the service writes is distinguishable from the one it read.
    /// </summary>
    private sealed class Harness
    {
        public FakeClock Clock { get; } = new(Later);

        public FakeRmaRepository Rma { get; } = new();

        public FakeOperationsRepository Operations { get; } = new();

        public FakePaymentGateway Payments { get; } = new();

        public RecordingUnitOfWork UnitOfWork { get; } = new();

        public RecordingLogger<OperatorService> Logger { get; } = new();

        public FakeCustomerRepository Customers { get; } = new();

        public RecordingNotificationOutbox Outbox { get; } = new();

        public OperatorMoneyOptions Money { get; } = new();

        public decimal CaptureLimit
        {
            get => Money.MaxCaptureAmount;
            set => Money.MaxCaptureAmount = value;
        }

        public OperatorService Service => new(
            Rma,
            Operations,
            Payments,
            UnitOfWork,
            Clock,
            Logger,
            Options.Create(Money),
            Customers,
            Outbox);

        public Harness With(RmaRequest request)
        {
            Rma.Requests.Add(request);
            return this;
        }

        public Harness With(ReviewItem item)
        {
            Operations.Items[item.Id] = item;
            return this;
        }
    }

    /// <summary>
    /// The review queue as the service uses it: items it can read, and the audit rows it adds.
    /// </summary>
    private sealed class FakeOperationsRepository : IOperationsRepository
    {
        public Dictionary<Guid, ReviewItem> Items { get; } = [];

        public List<OperatorAction> Actions { get; } = [];

        public void AddAction(OperatorAction action) => Actions.Add(action);

        public Task<ReviewItem?> GetReviewItemAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Items.TryGetValue(id, out var item) ? item : null);

        public Task<IReadOnlyList<ReviewItem>> OpenReviewItemsAsync(int take, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewItem>>([.. Items.Values]);

        public Task<int> CountOpenReviewItemsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Items.Values.Count(item => item.Status == ReviewStatuses.Open));

        public Task<NotificationOutboxHealth> NotificationOutboxHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationOutboxHealth(0, null));

        public Task<SweepRun?> LastSweepAsync(string source, CancellationToken cancellationToken) =>
            Task.FromResult<SweepRun?>(null);

        public Task<IReadOnlyList<RmaRequest>> RequestsInStatusAsync(
            IReadOnlyCollection<RmaRequestStatus> statuses,
            int take,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RmaRequest>>([]);

        public Task<IReadOnlyList<OperatorAction>> RecentActionsAsync(int take, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OperatorAction>>([.. Actions]);

        public Task<IReadOnlyList<NotificationOutboxMessage>> FailedNotificationsAsync(
            int take,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NotificationOutboxMessage>>([]);

        public Task<decimal> CapturedTodayAsync(
            string operatorName,
            string currencyCode,
            DateTimeOffset sinceUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(Actions
                .Where(action => action.Action == "capture"
                    && action.Succeeded
                    && action.Operator == operatorName
                    && action.CurrencyCode == currencyCode
                    && action.AtUtc >= sinceUtc)
                .Sum(action => action.Amount ?? 0m));
    }

    /// <summary>
    /// A save that can be told to lose the row race, which is what a stale read looks like to the
    /// service: the second save in the conflict path has to succeed, or the refusal never lands.
    /// </summary>
    private sealed class RecordingUnitOfWork : IUnitOfWork
    {
        /// <summary>The 1-based save that throws, or -1 for none.</summary>
        public int ConflictsAtSave { get; set; } = -1;

        public int Saves { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
        {
            Saves++;

            if (Saves == ConflictsAtSave)
            {
                throw new ConcurrencyConflictException("the row changed since it was read");
            }

            return Task.FromResult(1);
        }
    }

    /// <summary>Keeps what the service logged, at the level it logged it.</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
