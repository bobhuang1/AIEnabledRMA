using AIEnabledRma.Ai;
using FakeGateway = AIEnabledRma.Ai.FakePaymentGateway;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The bundled fake gateway is a real implementation of the payment boundary, and reconciliation
/// depends on its state transitions matching a provider's: a released authorisation cannot be
/// captured, and releasing twice is the same answer as releasing once.
/// </summary>
public sealed class FakePaymentGatewayTests
{
    private static FakeGateway Build() =>
        new(NullLogger<FakeGateway>.Instance);

    private static PaymentAuthorizationRequest Authorisation(string rmaNumber = "RMA-2026-00100") => new()
    {
        RmaNumber = rmaNumber,
        Amount = new Money(69m, "EUR"),
        Purpose = PaymentPurpose.Deposit,
        CaptureMode = PaymentCaptureMode.ManualLater,
        CustomerEmail = "customer@example.test",
        PaymentMethodToken = "pm_card_visa",
    };

    [Fact]
    public async Task Void_is_idempotent_and_capture_after_void_is_refused()
    {
        var gateway = Build();
        var receipt = await gateway.AuthorizeAsync(Authorisation(), CancellationToken.None);
        var transactionId = receipt.Value!.TransactionId;

        Assert.True((await gateway.VoidAsync(transactionId, CancellationToken.None)).IsSuccess);
        Assert.True((await gateway.VoidAsync(transactionId, CancellationToken.None)).IsSuccess);

        var capture = await gateway.CaptureAsync(transactionId, CancellationToken.None);

        Assert.True(capture.IsFailure);
        Assert.Equal("voided_authorization", capture.ErrorCode);
        Assert.Equal(PaymentStatus.Voided, (await gateway.GetAsync(transactionId, CancellationToken.None)).Value!.Status);
    }

    [Fact]
    public async Task Capture_is_idempotent_and_a_captured_authorisation_cannot_be_voided()
    {
        var gateway = Build();
        var receipt = await gateway.AuthorizeAsync(Authorisation(), CancellationToken.None);
        var transactionId = receipt.Value!.TransactionId;

        var first = await gateway.CaptureAsync(transactionId, CancellationToken.None);
        var second = await gateway.CaptureAsync(transactionId, CancellationToken.None);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(PaymentStatus.Captured, second.Value!.Status);

        var voided = await gateway.VoidAsync(transactionId, CancellationToken.None);

        Assert.True(voided.IsFailure);
        Assert.Equal("already_captured", voided.ErrorCode);
        Assert.Equal(PaymentStatus.Captured, (await gateway.GetAsync(transactionId, CancellationToken.None)).Value!.Status);
    }

    [Fact]
    public async Task Unknown_authorisations_are_refused_for_void_and_capture()
    {
        var gateway = Build();

        Assert.Equal("unknown_authorization", (await gateway.VoidAsync("fake_missing", CancellationToken.None)).ErrorCode);
        Assert.Equal("unknown_authorization", (await gateway.CaptureAsync("fake_missing", CancellationToken.None)).ErrorCode);
    }
}
