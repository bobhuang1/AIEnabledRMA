using AIEnabledRma.Domain.Operations;

namespace AIEnabledRma.Tests;

/// <summary>
/// The signed Stripe event reader: failed and cancelled intents, refunds and disputes, and the
/// payloads that must be refused instead of filing a bad item.
/// </summary>
public sealed class StripeWebhookReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_refund_files_an_item_with_the_refunded_amount_and_source()
    {
        const string payload = """
            {"id":"evt_refund_1","type":"charge.refunded","data":{"object":{"id":"ch_1","payment_intent":"pi_1","amount_refunded":6900,"currency":"usd","refunds":{"object":"list","data":[{"id":"re_1","object":"refund","status":"succeeded"}]},"metadata":{"rma_number":"RMA-2026-00001"}}}}
            """;

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out var delivery, out var effect));

        Assert.Equal("evt_refund_1", delivery.EventId);
        Assert.Equal(StripeWebhookReader.ChargeRefundedType, delivery.Type);
        Assert.NotNull(effect);
        Assert.Equal("RMA-2026-00001", effect!.RmaNumber);

        var item = effect.Item;
        Assert.Equal(ReviewSources.PaymentRefunded, item.Source);
        Assert.Equal("Stripe:charge.refunded", item.Reason);
        Assert.Equal(69m, item.ProviderAmount);
        Assert.Equal("USD", item.ProviderCurrencyCode);
        Assert.Equal("re_1", item.ProviderId);
        Assert.Equal("succeeded", item.ProviderState);
        Assert.Contains("Refund re_1", item.Explanation, StringComparison.Ordinal);
        Assert.Contains("ch_1", item.Explanation, StringComparison.Ordinal);
        Assert.Contains("pi_1", item.Explanation, StringComparison.Ordinal);
        Assert.Contains("RMA-2026-00001", item.Explanation, StringComparison.Ordinal);
        Assert.Contains("69.00 USD", item.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refund_uses_the_newest_refund_when_the_charge_has_several()
    {
        const string payload = """
            {"id":"evt_refund_2","type":"charge.refunded","data":{"object":{"id":"ch_partial","payment_intent":"pi_2","amount_refunded":5000,"currency":"usd","refunds":{"object":"list","data":[{"id":"re_old","object":"refund","status":"succeeded","created":100},{"id":"re_new","object":"refund","status":"pending","created":200}]}}}}
            """;

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));

        Assert.NotNull(effect);
        Assert.Equal("re_new", effect!.Item.ProviderId);
        Assert.Equal("pending", effect.Item.ProviderState);
        Assert.Equal(50m, effect.Item.ProviderAmount);
    }

    [Theory]
    [InlineData("charge.dispute.created", "dp_1", "needs_response")]
    [InlineData("charge.dispute.closed", "dp_2", "won")]
    public void A_dispute_and_its_closure_file_a_disputed_item_with_the_provider_amount(string type, string id, string state)
    {
        var payload = "{\"id\":\"evt_dispute\",\"type\":\"" + type
            + "\",\"data\":{\"object\":{\"id\":\"" + id
            + "\",\"payment_intent\":\"pi_2\",\"amount\":5000,\"currency\":\"jpy\",\"status\":\"" + state
            + "\",\"metadata\":{\"rma_number\":\"RMA-2026-00002\"}}}}";

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));

        Assert.NotNull(effect);
        var item = effect!.Item;
        Assert.Equal(ReviewSources.PaymentDisputed, item.Source);
        Assert.Equal("Stripe:" + type, item.Reason);
        // JPY has no minor unit, so 5000 minor units are 5000 yen, not 50.
        Assert.Equal(5000m, item.ProviderAmount);
        Assert.Equal("JPY", item.ProviderCurrencyCode);
        Assert.Equal(id, item.ProviderId);
        Assert.Equal(state, item.ProviderState);
        Assert.Contains(id, item.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refund_without_an_amount_still_files_and_records_no_money()
    {
        const string payload = """
            {"id":"evt_refund_no_amount","type":"charge.refunded","data":{"object":{"id":"ch_2","payment_intent":"pi_3","refunds":{"object":"list","data":[{"id":"re_2","object":"refund","status":"succeeded"}]}}}}
            """;

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));

        Assert.NotNull(effect);
        Assert.Equal(ReviewSources.PaymentRefunded, effect!.Item.Source);
        Assert.Null(effect.Item.ProviderAmount);
        Assert.Null(effect.Item.ProviderCurrencyCode);
        Assert.Equal("re_2", effect.Item.ProviderId);
        Assert.Null(effect.RmaNumber);
    }

    [Theory]
    [InlineData("payment_intent.payment_failed", ReviewSources.PaymentFailed)]
    [InlineData("payment_intent.canceled", ReviewSources.PaymentFailed)]
    public void A_failed_or_cancelled_intent_keeps_the_payment_failed_source(string type, string source)
    {
        var payload = "{\"id\":\"evt_failed\",\"type\":\"" + type
            + "\",\"data\":{\"object\":{\"id\":\"pi_9\",\"metadata\":{\"rma_number\":\"RMA-2026-00003\"}}}}";

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));

        Assert.NotNull(effect);
        Assert.Equal(source, effect!.Item.Source);
        Assert.Equal("RMA-2026-00003", effect.RmaNumber);
        Assert.Null(effect.Item.ProviderAmount);
    }

    [Fact]
    public void An_unrelated_event_is_accepted_and_files_nothing()
    {
        const string payload = """
            {"id":"evt_other","type":"payment_intent.succeeded","data":{"object":{"id":"pi_4"}}}
            """;

        Assert.True(StripeWebhookReader.TryRead(payload, Now, out var delivery, out var effect));

        Assert.Equal("evt_other", delivery.EventId);
        Assert.Equal("payment_intent.succeeded", delivery.Type);
        Assert.Null(effect);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"type":"payment_intent.canceled"}""")]
    [InlineData("""{"id":"evt_1","type":"charge.refunded"}""")]
    [InlineData("""{"id":"evt_2","type":"charge.dispute.created","data":{"object":{"id":"dp"}}}""")]
    [InlineData("""{"id":"evt_3","type":"charge.refunded","data":{"object":{"id":"ch_1","payment_intent":"pi_1","amount_refunded":100,"currency":"usd"}}}""")]
    public void A_payload_without_the_fields_it_needs_is_refused(string payload)
    {
        Assert.False(StripeWebhookReader.TryRead(payload, Now, out _, out var effect));
        Assert.Null(effect);
    }
}
