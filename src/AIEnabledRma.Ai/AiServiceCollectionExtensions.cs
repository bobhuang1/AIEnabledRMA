using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Ai;

public static class AiServiceCollectionExtensions
{
    /// <summary>
    /// Registers the AI provider named by <c>Ai:Provider</c>. This is the single switch that
    /// decides which model the process talks to.
    ///
    /// Supported values:
    ///   <c>example-local</c>       bundled, offline, deterministic (default)
    ///   <c>openai-compatible</c>   any /chat/completions endpoint
    ///
    /// Adding another provider means adding one <see cref="IChatModel"/> implementation and
    /// one more <c>case</c> here. Nothing else in the solution changes.
    /// </summary>
    public static IServiceCollection AddAiProvider(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ExampleModelOptions>()
            .Bind(configuration.GetSection(ExampleModelOptions.SectionName))
            .ValidateOnStart();

        var provider = ResolveProvider(configuration);

        // A provider's settings are only required when that provider is the one selected, and
        // they are checked at startup rather than on the first customer question. The old rule
        // only rejected a *non-blank* unparseable URL, so 'openai-compatible' with no BaseUrl
        // started cleanly and then failed every request, which read as an outage rather than
        // as a misconfiguration.
        var needsBaseUrl = string.Equals(provider, OpenAiCompatibleProviderName, StringComparison.Ordinal);

        services.AddOptions<OpenAiCompatibleOptions>()
            .Bind(configuration.GetSection(OpenAiCompatibleOptions.SectionName))
            // Missing and malformed are one rule rather than two: a blank BaseUrl is simply not
            // a URL, and two rules for one field would report the same configuration mistake
            // twice and send the operator looking for a second fault.
            .Validate(
                o => !needsBaseUrl || IsHttpUrl(o.BaseUrl),
                "Ai:OpenAiCompatible:BaseUrl must be set to an absolute URL with an http or "
                + "https scheme, for example 'https://api.example.com/v1' or "
                + "'http://localhost:11434/v1'.")
            .Validate(
                o => o.TimeoutSeconds > 0,
                "Ai:OpenAiCompatible:TimeoutSeconds must be greater than zero.")
            .ValidateOnStart();

        // An API key is deliberately not required: the local servers this adapter is documented
        // against (Ollama, LM Studio, llama.cpp) run without one, and demanding it would break
        // exactly the deployments that are easiest to try.

        // The guard is shared by every request: one daily allowance and one breaker per process.
        // TimeProvider is optional in a bare container; the host registers its own clock above.
        services.AddOptions<ProviderGuardOptions>()
            .Bind(configuration.GetSection(ProviderGuardOptions.SectionName))
            .Validate(
                o => o.MaxCallsPerDay >= 0,
                "Ai:ProviderGuard:MaxCallsPerDay must be zero (no daily cap) or greater.")
            .Validate(
                o => o.FailureThreshold > 0,
                "Ai:ProviderGuard:FailureThreshold must be greater than zero.")
            .Validate(
                o => o.CooldownSeconds > 0,
                "Ai:ProviderGuard:CooldownSeconds must be greater than zero.")
            .ValidateOnStart();

        services.TryAddSingleton(sp => new ProviderCallGuard(
            sp.GetRequiredService<IOptions<ProviderGuardOptions>>().Value,
            sp.GetService<TimeProvider>() ?? TimeProvider.System));

        switch (provider)
        {
            case ExampleLocalProviderName:
                services.TryAddSingleton<ExampleLocalChatModel>();
                services.TryAddSingleton<IChatModel>(sp => new GuardedChatModel(
                    sp.GetRequiredService<ExampleLocalChatModel>(),
                    sp.GetRequiredService<ProviderCallGuard>()));
                break;

            case OpenAiCompatibleProviderName:
                // The named client keeps the name the host already uses and the cap on what a
                // response may buffer, so a test or diagnostic that reads it sees the same rule.
                services.AddHttpClient(nameof(IChatModel), (sp, http) =>
                {
                    var options = sp.GetRequiredService<IOptions<OpenAiCompatibleOptions>>().Value;
                    http.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);

                    // A verdict is a few kilobytes; a provider answering with megabytes is broken
                    // or hostile, and buffering it is how it would exhaust memory (plan S10).
                    http.MaxResponseContentBufferSize = OutboundLimits.ChatResponseBytes;
                });
                services.TryAddTransient<OpenAiCompatibleChatModel>(sp => new OpenAiCompatibleChatModel(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IChatModel)),
                    sp.GetRequiredService<IOptions<OpenAiCompatibleOptions>>(),
                    sp.GetRequiredService<ILogger<OpenAiCompatibleChatModel>>()));
                services.TryAddTransient<IChatModel>(sp => new GuardedChatModel(
                    sp.GetRequiredService<OpenAiCompatibleChatModel>(),
                    sp.GetRequiredService<ProviderCallGuard>()));
                break;

            default:
                throw new InvalidOperationException(
                    $"Unknown Ai:Provider '{provider}'. Supported values are "
                    + $"'{ExampleLocalProviderName}' and '{OpenAiCompatibleProviderName}'. "
                    + "To add a provider, register an IChatModel implementation for it.");
        }

        services.AddSingleton<ProviderInfo>(sp => new ProviderInfo(
            provider,
            sp.GetRequiredService<IChatModel>().ProviderName,
            BuildDiagnosticNotes(provider)));

        return services;
    }

    /// <summary>
    /// Registers the bundled <see cref="FakePaymentGateway"/>, which accepts every positive
    /// amount and holds authorisations in memory.
    ///
    /// This is development plumbing, not a payment provider, so registering it outside
    /// Development throws at startup: the alternative is a deployment that silently approves
    /// every charge. A deployment that genuinely wants it elsewhere has to say so explicitly
    /// with <c>Payments:Fake:AllowInProduction=true</c>.
    /// </summary>
    /// <param name="isDevelopment">
    /// Whether the host is in the Development environment. Passed as a bool rather than an
    /// <c>IHostEnvironment</c> so this project keeps its provider-selection concerns free of a
    /// hosting dependency.
    /// </param>
    public static IServiceCollection AddFakePaymentGateway(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<FakePaymentGatewayOptions>()
            .Bind(configuration.GetSection(FakePaymentGatewayOptions.SectionName))
            .ValidateOnStart();

        var allowedOutsideDevelopment = configuration.GetValue<bool>(
            $"{FakePaymentGatewayOptions.SectionName}:{nameof(FakePaymentGatewayOptions.AllowInProduction)}");

        if (!isDevelopment && !allowedOutsideDevelopment)
        {
            throw new InvalidOperationException(
                "The bundled fake payment gateway accepts every positive amount and is only "
                + "registered in Development. Replace IPaymentGateway with a real provider, or "
                + $"set {FakePaymentGatewayOptions.SectionName}:AllowInProduction=true if you "
                + "genuinely intend to run it outside Development.");
        }

        services.AddSingleton<IPaymentGateway, FakePaymentGateway>();

        return services;
    }

    public const string ExampleLocalProviderName = "example-local";
    public const string OpenAiCompatibleProviderName = "openai-compatible";

    /// <summary>
    /// Resolves the configured provider name, defaulting to the bundled offline model. Shared
    /// by the registration switch and the option validators so the two can never disagree
    /// about which provider is in force.
    /// </summary>
    private static string ResolveProvider(IConfiguration configuration)
    {
        var configured = configuration["Ai:Provider"];

        return string.IsNullOrWhiteSpace(configured) ? ExampleLocalProviderName : configured.Trim();
    }

    /// <summary>
    /// True only for a non-blank absolute URL that uses http or https.
    /// </summary>
    /// <remarks>
    /// <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> alone is not enough, because what
    /// counts as absolute is platform-dependent: on Linux "/v1/chat" parses cleanly as
    /// <c>file:///v1/chat</c>, so a relative path passed this check and failed only when the
    /// first request was made — and only on machines other than the one it was written on.
    /// Rejecting schemes up front makes the rule the same everywhere.
    ///
    /// Blank is handled here too, and the parameter accepts null: the binder leaves an absent
    /// BaseUrl null despite the property's non-nullable annotation, and trimming that would
    /// throw out of option validation rather than report a configuration error.
    /// </remarks>
    private static bool IsHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static IReadOnlyList<string> BuildDiagnosticNotes(string provider) => provider switch
    {
        ExampleLocalProviderName =>
        [
            "Offline deterministic example model. No network calls and no API key.",
            "It cites only the articles supplied by the RAG service, which are independently "
            + "verified by the triage pipeline.",
            "Replace it with a real provider before using this for an actual returns process.",
        ],

        OpenAiCompatibleProviderName =>
        [
            "OpenAI-compatible /chat/completions endpoint.",
            "Model output is treated as untrusted: schema validation, citation verification, "
            + "and the fail-closed fallback all run regardless of what the model returns.",
        ],

        _ => ["Unrecognised provider. No behavioural guarantees can be stated."],
    };
}

/// <summary>
/// Reported by the <c>/diagnostics</c> endpoint so an operator can confirm at runtime which
/// model is actually in use, without reading configuration or source.
/// </summary>
public sealed record ProviderInfo(
    string ConfiguredProvider,
    string ResolvedProvider,
    IReadOnlyList<string> Notes);
