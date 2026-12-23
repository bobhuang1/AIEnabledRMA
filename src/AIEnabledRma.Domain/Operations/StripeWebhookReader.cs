using System.Text.Json;

namespace AIEnabledRma.Domain.Operations;

/// <summary>
/// Reads a verified Stripe event into the delivery the ledger records and, when the event needs a
/// person, the review item it files.
/// </summary>
/// <remarks>
/// Failed and cancelled intents are authorisations that did not complete. Refunds, disputes and
/// their closure are money that moved or may move back after a charge existed, so they are filed
/// with the provider's amount and currency as well as the reason. Any other event is still
/// recorded — the ledger is a record of deliveries — and files nothing.
/// </remarks>
public static class StripeWebhookReader
{
    public const string PaymentFailedType = "payment_intent.payment_failed";
    public const string PaymentCanceledType = "payment_intent.canceled";
    public const string ChargeRefundedType = "charge.refunded";
    public const string DisputeCreatedType = "charge.dispute.created";
    public const string DisputeClosedType = "charge.dispute.closed";

    /// <summary>
    /// Reads <paramref name="payload"/>. Returns false when the document is not a shape this host
    /// can act on: invalid JSON, not an object, no event id, or an event that needs a person whose
    /// data object is missing the fields that describe it.
    /// </summary>
    public static bool TryRead(
        string payload,
        DateTimeOffset now,
        out ProcessedWebhookEvent delivery,
        out WebhookEffect? effect)
    {
        delivery = null!;
        effect = null;

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var type = root.GetProperty("type").GetString();
            var eventId = root.TryGetProperty("id", out var eventIdElement) ? eventIdElement.GetString() : null;

            // A duplicate cannot be recognised without the provider's event id, and acting twice
            // on one delivery is worse than answering Stripe with a refusal it can replay.
            if (string.IsNullOrWhiteSpace(eventId))
            {
                return false;
            }

            delivery = new ProcessedWebhookEvent
            {
                EventId = eventId,
                Type = type ?? "unknown",
                ReceivedAtUtc = now,
            };

            if (type is PaymentFailedType or PaymentCanceledType)
            {
                var intent = root.GetProperty("data").GetProperty("object");
                var intentId = intent.GetProperty("id").GetString();
                var rmaNumber = RmaNumberIn(intent);

                var item = new ReviewItem
                {
                    Id = Guid.NewGuid(),
                    CreatedAtUtc = now,
                    Source = ReviewSources.PaymentFailed,
                    Reason = "Stripe:" + type,
                    // The id and the return are in the sentence because the ledger links the item,
                    // and a reader of the queue sees the number even when no return matches it.
                    Explanation = $"PaymentIntent {intentId} for {rmaNumber ?? "an unknown return"}.",
                };

                effect = new WebhookEffect(item, rmaNumber);
                return true;
            }

            if (type is ChargeRefundedType or DisputeCreatedType or DisputeClosedType)
            {
                var target = root.GetProperty("data").GetProperty("object");
                var targetId = TargetIdOf(target);
                var intentId = target.TryGetProperty("payment_intent", out var intentElement)
                    && intentElement.ValueKind == JsonValueKind.String
                        ? intentElement.GetString()
                        : null;
                var rmaNumber = RmaNumberIn(target);
                var refund = type == ChargeRefundedType;
                (string? Id, string? State) refundObject = refund ? RefundOf(target) : (null, null);
                var providerId = refund ? refundObject.Id : targetId;
                var providerState = refund ? refundObject.State : StringProperty(target, "status");

                var amountMinor = refund
                    ? TryGetMinorUnits(target, "amount_refunded")
                    : TryGetMinorUnits(target, "amount");
                var currency = target.TryGetProperty("currency", out var currencyElement)
                    && currencyElement.ValueKind == JsonValueKind.String
                        ? currencyElement.GetString()
                        : null;

                // An object with only an id describes nothing an operator can act on: there is no
                // intent, no return and no money to show. A refund also needs the provider's refund id,
                // because the charge id is the same for every refund on that charge and would collapse
                // separate partial refunds into one item.
                if (string.IsNullOrWhiteSpace(targetId)
                    || string.IsNullOrWhiteSpace(providerId)
                    || (string.IsNullOrWhiteSpace(intentId)
                        && string.IsNullOrWhiteSpace(rmaNumber)
                        && amountMinor is null
                        && string.IsNullOrWhiteSpace(currency)))
                {
                    delivery = null!;
                    return false;
                }

                decimal? amount = null;
                string? currencyCode = null;

                if (amountMinor is { } minor && !string.IsNullOrWhiteSpace(currency))
                {
                    amount = FromMinorUnits(minor, currency.ToUpperInvariant());
                    currencyCode = currency.ToUpperInvariant();
                }

                var moneyText = amount is { } value && currencyCode is not null
                    ? $" {value:0.00} {currencyCode}"
                    : string.Empty;

                var item = new ReviewItem
                {
                    Id = Guid.NewGuid(),
                    CreatedAtUtc = now,
                    Source = refund ? ReviewSources.PaymentRefunded : ReviewSources.PaymentDisputed,
                    Reason = "Stripe:" + type,
                    Explanation =
                        (refund
                            ? $"Refund {providerId} on charge {targetId} for "
                            : $"Dispute {targetId} on ")
                        + $"{intentId ?? "an unknown PaymentIntent"} for "
                        + $"{rmaNumber ?? "an unknown return"}{moneyText}.",
                    ProviderAmount = amount,
                    ProviderCurrencyCode = currencyCode,
                    ProviderId = providerId,
                    ProviderState = providerState,
                };

                effect = new WebhookEffect(item, rmaNumber);
                return true;
            }

            return true;
        }
        catch (Exception failure) when (failure is JsonException
            or InvalidOperationException or KeyNotFoundException)
        {
            delivery = null!;
            effect = null;
            return false;
        }
    }

    /// <summary>The identifier a dispute or refund row carries; both objects have an <c>id</c>.</summary>
    private static string? TargetIdOf(JsonElement target) =>
        target.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    /// <summary>
    /// Finds the refund object behind a <c>charge.refunded</c> event. The event's data object is the
    /// charge, so the refund id is in its <c>refunds.data</c> list; when a charge carries several
    /// refunds, the newest one is the refund this event is about.
    /// </summary>
    private static (string? Id, string? State) RefundOf(JsonElement charge)
    {
        if (string.Equals(StringProperty(charge, "object"), "refund", StringComparison.Ordinal))
        {
            return (TargetIdOf(charge), StringProperty(charge, "status"));
        }

        if (charge.TryGetProperty("refunds", out var refunds))
        {
            if (refunds.ValueKind == JsonValueKind.Object
                && refunds.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array)
            {
                var found = LatestRefund(data);
                if (found is not null)
                {
                    return (TargetIdOf(found.Value), StringProperty(found.Value, "status"));
                }
            }
            else if (refunds.ValueKind == JsonValueKind.Array)
            {
                var found = LatestRefund(refunds);
                if (found is not null)
                {
                    return (TargetIdOf(found.Value), StringProperty(found.Value, "status"));
                }
            }
            else if (refunds.ValueKind == JsonValueKind.Object)
            {
                return (TargetIdOf(refunds), StringProperty(refunds, "status"));
            }
        }

        if (charge.TryGetProperty("refund", out var single))
        {
            if (single.ValueKind == JsonValueKind.String)
            {
                return (single.GetString(), null);
            }

            if (single.ValueKind == JsonValueKind.Object)
            {
                return (TargetIdOf(single), StringProperty(single, "status"));
            }
        }

        return (null, null);
    }

    private static JsonElement? LatestRefund(JsonElement refunds)
    {
        JsonElement? newest = null;
        long? newestCreated = null;

        foreach (var candidate in refunds.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(TargetIdOf(candidate)))
            {
                continue;
            }

            var created = TryGetMinorUnits(candidate, "created");
            if (newest is null
                || (created is { } stamp && (newestCreated is null || stamp >= newestCreated))
                || (created is null && newestCreated is null))
            {
                newest = candidate;
                newestCreated = created;
            }
        }

        return newest;
    }

    private static string? StringProperty(JsonElement target, string name) =>
        target.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? RmaNumberIn(JsonElement target) =>
        target.TryGetProperty("metadata", out var metadata)
        && metadata.ValueKind == JsonValueKind.Object
        && metadata.TryGetProperty("rma_number", out var number)
        && number.ValueKind == JsonValueKind.String
            ? number.GetString()
            : null;

    private static long? TryGetMinorUnits(JsonElement target, string name) =>
        target.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var minor)
            ? minor
            : null;

    /// <summary>The zero-decimal currencies Stripe accepts, which carry no minor unit.</summary>
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF",
    };

    private static decimal FromMinorUnits(long minor, string currency) =>
        ZeroDecimalCurrencies.Contains(currency) ? minor : minor / 100m;
}
