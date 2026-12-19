using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Operations;

namespace AIEnabledRma.Tests;

/// <summary>
/// A committed pack of real-shape Stripe payloads for capture, void, refund and dispute, plus the
/// secret-rotation rule: a delivery signed with either the current or the previous secret is
/// accepted, and one signed with neither is refused.
/// </summary>
public sealed class StripeContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "stripe-contracts", name))
            .ReplaceLineEndings("\n");

    [Fact]
    public void A_capture_delivery_is_recorded_and_files_no_review_item()
    {
        var payload = Fixture("capture.json");

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out var delivery, out var effect));
        Assert.Equal("evt_contract_capture", delivery.EventId);
        Assert.Equal("payment_intent.succeeded", delivery.Type);
        Assert.Null(effect);
    }

    [Fact]
    public void A_void_delivery_files_a_failed_payment_item_for_the_return()
    {
        var payload = Fixture("void.json");

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out var delivery, out var effect));
        Assert.Equal("evt_contract_void", delivery.EventId);
        Assert.NotNull(effect);
        Assert.Equal(ReviewSources.PaymentFailed, effect!.Item.Source);
        Assert.Equal("RMA-2026-00043", effect.RmaNumber);
    }

    [Fact]
    public void A_refund_delivery_files_a_refunded_item_with_money()
    {
        var payload = Fixture("refund.json");

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));
        Assert.NotNull(effect);
        Assert.Equal(ReviewSources.PaymentRefunded, effect!.Item.Source);
        Assert.Equal(69m, effect.Item.ProviderAmount);
        Assert.Equal("USD", effect.Item.ProviderCurrencyCode);
        Assert.Equal("re_contract_refund", effect.Item.ProviderId);
        Assert.Equal("succeeded", effect.Item.ProviderState);
        Assert.Equal("RMA-2026-00044", effect.RmaNumber);
    }

    [Fact]
    public void A_dispute_delivery_files_a_disputed_item_with_money()
    {
        var payload = Fixture("dispute.json");

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));
        Assert.NotNull(effect);
        Assert.Equal(ReviewSources.PaymentDisputed, effect!.Item.Source);
        Assert.Equal(69m, effect.Item.ProviderAmount);
        Assert.Equal("USD", effect.Item.ProviderCurrencyCode);
        Assert.Equal("dp_contract_dispute", effect.Item.ProviderId);
        Assert.Equal("needs_response", effect.Item.ProviderState);
        Assert.Contains("dp_contract_dispute", effect.Item.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_signature_is_accepted_under_the_current_or_previous_secret_only()
    {
        var payload = Fixture("refund.json");
        var timestamp = Now.ToUnixTimeSeconds();
        var signedWithCurrent = $"t={timestamp},v1={StripeWebhookSignature.Sign(payload, timestamp, "whsec_current")}";
        var signedWithPrevious = $"t={timestamp},v1={StripeWebhookSignature.Sign(payload, timestamp, "whsec_previous")}";
        var signedWithOldest = $"t={timestamp},v1={StripeWebhookSignature.Sign(payload, timestamp, "whsec_retired")}";

        string?[] configured = ["whsec_current", "whsec_previous", null];

        Assert.True(StripeWebhookSignature.IsValid(payload, signedWithCurrent, configured, Now, 300));
        Assert.True(StripeWebhookSignature.IsValid(payload, signedWithPrevious, configured, Now, 300));
        Assert.False(StripeWebhookSignature.IsValid(payload, signedWithOldest, configured, Now, 300));
    }
}
