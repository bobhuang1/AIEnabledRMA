using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Common;
using AIEnabledRma.Domain.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Ai;

/// <summary>Stripe settings (plan D5). Keys come from the environment or a secret store only.</summary>
public sealed class StripeOptions
{
    public const string SectionName = "Payments:Stripe";

    /// <summary><c>sk_test_...</c> outside Production; the host refuses a live key there.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Signing secret of the webhook endpoint (<c>whsec_...</c>).</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>
    /// The previous signing secret, accepted while a webhook secret rotates. Set this to the old
    /// secret, update the endpoint to the new one, then remove the old value after Stripe stops
    /// signing with it. Both secrets are never required: an empty value is ignored.
    /// </summary>
    public string? WebhookPreviousSecret { get; set; }

    /// <summary>
    /// Public key for the Stripe Elements card form (<c>pk_test_...</c> or <c>pk_live_...</c>). The
    /// payment page shows the card form only when the gateway is Stripe and this key is configured.
    /// </summary>
    public string? PublishableKey { get; set; }

    public string BaseUrl { get; set; } = "https://api.stripe.com/";

    /// <summary>Oldest webhook timestamp accepted, against replay.</summary>
    public int WebhookToleranceSeconds { get; set; } = 300;
}

/// <summary>
/// <see cref="IPaymentGateway"/> over Stripe PaymentIntents, through the REST API.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>A repair fee is authorised with <c>capture_method=manual</c>, matching "authorised now, captured once
///   the item is received and inspected"; an immediate charge uses automatic capture.</item>
///   <item>Every call carries an idempotency key derived from the RMA and the operation, so a retried request
///   (a double-clicked button, a network retry) can never authorise or capture twice.</item>
///   <item>A payment that needs further customer action (3-D Secure) is not completed here: it is cancelled and
///   reported as a failure, which the workflow sends to human review.</item>
/// </list>
/// </remarks>
public sealed class StripePaymentGateway(
    HttpClient http,
    IOptions<StripeOptions> options,
    ILogger<StripePaymentGateway> logger) : IPaymentGateway
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF",
    };

    private const string UnreadableResponse = "The payment provider returned an unreadable response.";

    public string ProviderName => "stripe";

    public Task<bool> IsPaymentRequiredAsync(PaymentRequestContext context, CancellationToken cancellationToken) =>
        Task.FromResult(context.Total.IsPositive);

    public async Task<Result<PaymentReceipt>> AuthorizeAsync(PaymentAuthorizationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.Amount.IsPositive)
        {
            return Failed("authorize", "invalid_amount", "Payment amount must be positive.");
        }

        if (string.IsNullOrWhiteSpace(request.PaymentMethodToken))
        {
            return Failed("authorize", "missing_payment_method", "No payment method was supplied.");
        }

        var minor = ToMinorUnits(request.Amount);
        var form = new List<KeyValuePair<string, string>>
        {
            new("amount", minor.ToString(CultureInfo.InvariantCulture)),
            new("currency", request.Amount.CurrencyCode.ToLowerInvariant()),
            new("payment_method", request.PaymentMethodToken),
            new("confirm", "true"),
            new("capture_method", request.CaptureMode == PaymentCaptureMode.ManualLater ? "manual" : "automatic"),
            new("payment_method_types[]", "card"),
            new("description", $"Return {request.RmaNumber}"),
            new("metadata[rma_number]", request.RmaNumber),
            new("metadata[purpose]", request.Purpose.ToString()),
        };

        // The payment method is part of the key. A customer whose card was declined must be able
        // to retry with another card; without it, Stripe replays the first failure for a day.
        var key = $"rma:{request.RmaNumber}:authorize:{request.Purpose}:{minor}:{request.Amount.CurrencyCode}:{PaymentMethodFingerprint(request.PaymentMethodToken)}";
        var (ok, body, error) = await PostAsync("v1/payment_intents", form, key, cancellationToken);
        if (!ok)
        {
            return Failed("authorize", "stripe_error", error);
        }

        // The parsed document holds pooled buffers; disposing it returns them now, not at the next GC.
        using var owned = body!;

        try
        {
            var intent = owned.RootElement;
            if (!intent.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                return Failed("authorize", "stripe_error", UnreadableResponse);
            }

            var id = idElement.GetString()!;
            var status = intent.TryGetProperty("status", out var statusElement)
                && statusElement.ValueKind == JsonValueKind.String
                    ? statusElement.GetString()
                    : null;

            if (string.IsNullOrWhiteSpace(status))
            {
                return Failed("authorize", "stripe_error", UnreadableResponse);
            }

            switch (status)
            {
                case "requires_capture":
                    return Result<PaymentReceipt>.Success(Receipt(id, request, PaymentStatus.Authorized));
                case "succeeded":
                    return Result<PaymentReceipt>.Success(Receipt(id, request, PaymentStatus.Captured));
                default:
                    // requires_action (3-D Secure) and the rest: not something this flow can finish.
                    logger.LogWarning("Stripe PaymentIntent {Id} for {Rma} ended in {Status}; cancelling.", id, request.RmaNumber, status);
                    await PostAsync($"v1/payment_intents/{Uri.EscapeDataString(id)}/cancel", [], $"cancel:{id}", cancellationToken);
                    return Failed("declined", "payment_not_completed", $"The payment needs further action ({status}). A specialist will contact you.");
            }
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            logger.LogWarning(ex, "Stripe authorize returned an unreadable response.");
            return Failed("authorize", "stripe_error", UnreadableResponse);
        }
    }

    public async Task<Result<PaymentReceipt>> CaptureAsync(string authorizationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationId);

        var (ok, body, error) = await PostAsync(
            $"v1/payment_intents/{Uri.EscapeDataString(authorizationId)}/capture", [], $"capture:{authorizationId}", cancellationToken);
        if (!ok)
        {
            return Failed("capture", "stripe_error", error);
        }

        // The parsed document holds pooled buffers; disposing it returns them now, not at the next GC.
        using var owned = body!;

        try
        {
            var intent = owned.RootElement;
            var currency = intent.GetProperty("currency").GetString();
            if (string.IsNullOrWhiteSpace(currency))
            {
                return Failed("capture", "stripe_error", UnreadableResponse);
            }

            var amount = FromMinorUnits(intent.GetProperty("amount_received").GetInt64(), currency.ToUpperInvariant());

            return Result<PaymentReceipt>.Success(new PaymentReceipt
            {
                TransactionId = authorizationId,
                Purpose = PurposeOf(intent),
                Amount = amount,
                Status = PaymentStatus.Captured,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            logger.LogWarning(ex, "Stripe capture returned an unreadable response.");
            return Failed("capture", "stripe_error", UnreadableResponse);
        }
    }

    /// <summary>
    /// Reads the intent back. This is the only call here that changes nothing, and the only one that
    /// can find a delivery Stripe sent and this application never received.
    /// </summary>
    public async Task<Result<PaymentReceipt>> GetAsync(string transactionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);

        var (ok, body, error) = await GetJsonAsync(
            $"v1/payment_intents/{Uri.EscapeDataString(transactionId)}", cancellationToken);
        if (!ok)
        {
            return Failed("lookup", "stripe_error", error);
        }

        // The parsed document holds pooled buffers; disposing it returns them now, not at the next GC.
        using var owned = body!;

        try
        {
            var intent = owned.RootElement;
            var currency = intent.GetProperty("currency").GetString();
            var status = intent.GetProperty("status").GetString();
            if (string.IsNullOrWhiteSpace(currency) || string.IsNullOrWhiteSpace(status))
            {
                return Failed("lookup", "stripe_error", UnreadableResponse);
            }

            return Result<PaymentReceipt>.Success(new PaymentReceipt
            {
                TransactionId = transactionId,
                Purpose = PurposeOf(intent),
                Amount = FromMinorUnits(intent.GetProperty("amount").GetInt64(), currency.ToUpperInvariant()),
                Status = status switch
                {
                    "succeeded" => PaymentStatus.Captured,
                    "requires_capture" => PaymentStatus.Authorized,
                    "canceled" => PaymentStatus.Voided,
                    // requires_action, processing, requires_payment_method: an intent that will not
                    // settle on its own, which reconciliation reports rather than repairs.
                    _ => PaymentStatus.Failed,
                },
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception ex) when (IsMalformedBody(ex))
        {
            logger.LogWarning(ex, "Stripe lookup returned an unreadable response.");
            return Failed("lookup", "stripe_error", UnreadableResponse);
        }
    }

    public async Task<Result> VoidAsync(string authorizationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationId);

        var (ok, _, error) = await PostAsync(
            $"v1/payment_intents/{Uri.EscapeDataString(authorizationId)}/cancel",
            [new("cancellation_reason", "requested_by_customer")],
            $"cancel:{authorizationId}",
            cancellationToken);

        if (ok)
        {
            return Result.Success();
        }

        RmaMetrics.RecordPaymentFailure("void");
        return Result.Failure("stripe_error", error);
    }

    public static long ToMinorUnits(Money amount) =>
        ZeroDecimalCurrencies.Contains(amount.CurrencyCode)
            ? (long)decimal.Round(amount.Amount, 0, MidpointRounding.AwayFromZero)
            : (long)decimal.Round(amount.Amount * 100m, 0, MidpointRounding.AwayFromZero);

    public static Money FromMinorUnits(long minor, string currency) =>
        new(ZeroDecimalCurrencies.Contains(currency) ? minor : minor / 100m, currency);

    private static PaymentPurpose PurposeOf(JsonElement intent) =>
        Enum.TryParse<PaymentPurpose>(
            intent.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("purpose", out var p) ? p.GetString() : null,
            out var purpose) ? purpose : PaymentPurpose.Deposit;

    /// <summary>
    /// A refusal the caller sees, and the same refusal counted. The review queue records the ones
    /// the workflow filed; a payment the provider would not take is the number that also catches
    /// the calls no return ever heard about.
    /// </summary>
    private static Result<PaymentReceipt> Failed(string stage, string code, string message)
    {
        RmaMetrics.RecordPaymentFailure(stage);
        return Result<PaymentReceipt>.Failure(code, message);
    }

    private static PaymentReceipt Receipt(string id, PaymentAuthorizationRequest request, PaymentStatus status) => new()
    {
        TransactionId = id,
        Purpose = request.Purpose,
        Amount = request.Amount,
        Status = status,
        CreatedAtUtc = DateTimeOffset.UtcNow,
    };

    private static string PaymentMethodFingerprint(string paymentMethodToken)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(paymentMethodToken.Trim()));
        return Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }

    private static bool IsMalformedBody(Exception exception) =>
        exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException;

    private async Task<(bool Ok, JsonDocument? Body, string Error)> GetJsonAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.SecretKey);
        return await SendAsync(request, path, cancellationToken);
    }

    private async Task<(bool Ok, JsonDocument? Body, string Error)> PostAsync(
        string path,
        IReadOnlyList<KeyValuePair<string, string>> form,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.SecretKey);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await SendAsync(request, path, cancellationToken);
    }

    /// <summary>
    /// One HTTP call with its transport and parse failures turned into a refusal. A network fault
    /// or a malformed body is a payment that did not complete, not a server error for the caller.
    /// Caller cancellation still propagates as cancellation.
    /// </summary>
    private async Task<(bool Ok, JsonDocument? Body, string Error)> SendAsync(
        HttpRequestMessage request,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return (true, JsonDocument.Parse(text), string.Empty);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Stripe {Path} returned an unreadable response.", path);
                    return (false, null, UnreadableResponse);
                }
            }

            logger.LogWarning("Stripe {Path} failed with {Status}.", path, (int)response.StatusCode);
            return (false, null, ErrorMessage(text));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Stripe {Path} timed out.", path);
            return (false, null, "The payment provider timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            logger.LogWarning(ex, "Stripe {Path} could not be reached.", path);
            return (false, null, "The payment provider could not be reached.");
        }
    }

    /// <summary>
    /// Stripe's message, shown to an operator or turned into a refusal. It never contains the card
    /// number, and a body that is not the documented shape falls back to one sentence rather than
    /// throwing out of a reconciliation run.
    /// </summary>
    private static string ErrorMessage(string text)
    {
        try
        {
            using var error = JsonDocument.Parse(text);
            return error.RootElement.GetProperty("error").TryGetProperty("message", out var message)
                ? message.GetString() ?? "The payment provider refused the request."
                : "The payment provider refused the request.";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "The payment provider refused the request.";
        }
    }
}

/// <summary>Verifies the <c>Stripe-Signature</c> header of a webhook delivery.</summary>
public static class StripeWebhookSignature
{
    /// <summary>
    /// True when one of the header's <c>v1</c> signatures is the HMAC-SHA256 of
    /// <c>{t}.{payload}</c> under <paramref name="secret"/>, and <c>t</c> is within the tolerance.
    /// </summary>
    /// <summary>
    /// True when any configured secret verifies the signature, so a rotation can accept the old
    /// secret and the new one at the same time.
    /// </summary>
    public static bool IsValid(
        string payload,
        string? header,
        IEnumerable<string?> secrets,
        DateTimeOffset now,
        int toleranceSeconds)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        return secrets.Any(secret => !string.IsNullOrWhiteSpace(secret)
            && IsValid(payload, header, secret, now, toleranceSeconds));
    }

    public static bool IsValid(string payload, string? header, string secret, DateTimeOffset now, int toleranceSeconds)
    {
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        long? timestamp = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2)
            {
                continue;
            }

            if (kv[0].Trim() == "t" && long.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
            {
                timestamp = t;
            }
            else if (kv[0].Trim() == "v1")
            {
                signatures.Add(kv[1].Trim());
            }
        }

        if (timestamp is null || signatures.Count == 0
            || Math.Abs(now.ToUnixTimeSeconds() - timestamp.Value) > toleranceSeconds)
        {
            return false;
        }

        var expected = Sign(payload, timestamp.Value, secret);
        return signatures.Any(s =>
            s.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s), Encoding.ASCII.GetBytes(expected)));
    }

    public static string Sign(string payload, long timestamp, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{payload}")));
    }
}

public static class PaymentGatewayServiceCollectionExtensions
{
    /// <summary>The value of <c>Payments:Provider</c> that selects Stripe.</summary>
    public const string StripeProvider = "stripe";

    public static bool UsesStripe(IConfiguration configuration) =>
        string.Equals(configuration["Payments:Provider"], StripeProvider, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stripe when <c>Payments:Provider=stripe</c> (D5), otherwise the bundled fake gateway under its
    /// own Development-only rule. A Stripe live key is accepted only in Production; everywhere else
    /// test-mode keys only, so a developer machine or a staging site can never move real money.
    /// </summary>
    public static IServiceCollection AddPaymentGateway(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment,
        bool isProduction)
    {
        if (!UsesStripe(configuration))
        {
            return services.AddFakePaymentGateway(configuration, isDevelopment);
        }

        var stripe = configuration.GetSection(StripeOptions.SectionName).Get<StripeOptions>() ?? new StripeOptions();
        if (string.IsNullOrWhiteSpace(stripe.SecretKey) || string.IsNullOrWhiteSpace(stripe.WebhookSecret))
        {
            throw new InvalidOperationException(
                "Payments:Provider is 'stripe' but Payments:Stripe:SecretKey or WebhookSecret is missing. Supply them from the environment.");
        }

        if (!isProduction && !stripe.SecretKey.StartsWith("sk_test_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only Stripe test-mode keys (sk_test_...) are allowed outside Production.");
        }

        services.AddOptions<StripeOptions>().Bind(configuration.GetSection(StripeOptions.SectionName));
        services.AddHttpClient<IPaymentGateway, StripePaymentGateway>(client =>
        {
            client.BaseAddress = new Uri(stripe.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = OutboundLimits.PaymentResponseBytes;
        });
        return services;
    }
}
