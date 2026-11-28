using System.Net;
using System.Text;
using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>Plan W3: what comes in and what comes back is bounded, and provider bodies stay out of logs.</summary>
public sealed class SizeBoundsTests
{
    [Fact]
    public async Task An_oversized_stripe_webhook_is_refused_before_it_is_read()
    {
        await using var factory = new StripeHost();
        var client = factory.CreateClient();
        var huge = new string('x', 600 * 1024);

        var response = await client.PostAsync(
            "/payments/stripe/webhook",
            new StringContent(huge, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_small_unsigned_webhook_is_still_a_bad_request()
    {
        await using var factory = new StripeHost();
        var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/payments/stripe/webhook",
            new StringContent("""{"type":"payment_intent.canceled"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void Every_provider_client_caps_what_it_buffers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:Provider"] = "openai-compatible",
            ["Ai:OpenAiCompatible:BaseUrl"] = "https://llm.example.test/v1",
            ["Embeddings:Provider"] = "ollama",
            ["Payments:Provider"] = "stripe",
            ["Payments:Stripe:SecretKey"] = "sk_test_synthetic_placeholder",
            ["Payments:Stripe:WebhookSecret"] = "whsec_synthetic",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiProvider(configuration);
        services.AddEmbeddingModel(configuration);
        services.AddPaymentGateway(configuration, isDevelopment: true, isProduction: false);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        Assert.Equal(OutboundLimits.ChatResponseBytes, factory.CreateClient(nameof(IChatModel)).MaxResponseContentBufferSize);
        Assert.Equal(OutboundLimits.EmbeddingResponseBytes, factory.CreateClient(nameof(AIEnabledRma.Domain.Knowledge.IEmbeddingModel)).MaxResponseContentBufferSize);
        Assert.Equal(OutboundLimits.PaymentResponseBytes, factory.CreateClient(nameof(IPaymentGateway)).MaxResponseContentBufferSize);
    }

    [Fact]
    public async Task A_provider_error_body_is_never_logged()
    {
        var logs = new ListLogger<OpenAiCompatibleChatModel>();
        var model = new OpenAiCompatibleChatModel(
            new HttpClient(new Answer(HttpStatusCode.InternalServerError, "echo: my statement mentions SECRET-ECHO-7781"))
            {
                BaseAddress = new Uri("https://llm.example.test/v1/"),
            },
            Options.Create(new OpenAiCompatibleOptions { BaseUrl = "https://llm.example.test/v1" }),
            logs);

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => model.CompleteAsync(
            new ChatRequest { Messages = [new ChatMessage { Role = "user", Content = "the light is dark" }] },
            CancellationToken.None));

        Assert.NotEmpty(logs.Lines);
        Assert.DoesNotContain(logs.Lines, l => l.Contains("SECRET-ECHO", StringComparison.Ordinal));
    }

    private sealed class StripeHost : WebApplicationFactory<global::WebAppAnchor>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Rma", "Host=localhost;Database=unused;Username=x;Password=placeholder");
            builder.UseSetting("Payments:Provider", "stripe");
            builder.UseSetting("Payments:Stripe:SecretKey", "sk_test_synthetic_placeholder");
            builder.UseSetting("Payments:Stripe:WebhookSecret", "whsec_synthetic");
        }
    }

    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
