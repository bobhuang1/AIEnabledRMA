using Microsoft.Extensions.Configuration;

namespace AIEnabledRma.Domain.Configuration;

/// <summary>
/// Startup checks for a Production deployment (P11). Each host calls <see cref="Problems"/> with the
/// checks that apply to it and refuses to start when any fail, so a misconfiguration is an obvious
/// crash at deploy time rather than a quiet security gap in service.
/// </summary>
/// <remarks>
/// This lives beside <see cref="ProductionDatabaseCredentials"/> and <see cref="ProductionSecrets"/>
/// rather than in the data layer, because the rules are configuration, not persistence. The RAG host
/// applies the database rule and opens PostgreSQL through Npgsql directly; a copy of it taken from the
/// EF Core project would put an ORM into an image that never uses one, and a copy kept in the RAG
/// project would be the drift this shared implementation exists to prevent.
/// </remarks>
public static class ProductionConfiguration
{
    /// <summary>The bundled offline model's name; see <c>AddAiProvider</c>.</summary>
    public const string ExampleLocalProvider = "example-local";

    /// <summary>The adapter that talks to a real model endpoint.</summary>
    public const string OpenAiCompatibleProvider = "openai-compatible";

    /// <param name="checkOperatorSignIn">
    /// Whether this host serves the operator back office, which needs real sign-in.
    /// </param>
    /// <param name="requireDatabase">Whether this host must have a database at all.</param>
    /// <param name="checkAiProvider">
    /// Whether this host selects a chat model, and so whether its provider and its API key are rules
    /// this host can fail. The tool server does not: its tools evaluate stored data and policy, so it
    /// has no <c>Ai</c> section to be wrong about, and applying the rule to it would refuse a valid
    /// Production deployment for a provider it never calls. The embeddings key is not behind this
    /// flag, because the corpus is embedded by every host that reads it.
    /// </param>
    /// <param name="checkAllowedHosts">
    /// Whether this host builds absolute URLs from the request's Host header (the wizard does, for
    /// the operator sign-in's redirect_uri and its redirects), so <c>AllowedHosts</c> must name the
    /// public host rather than accept any.
    /// </param>
    public static IReadOnlyList<string> Problems(
        IConfiguration configuration,
        bool checkOperatorSignIn = false,
        bool requireDatabase = true,
        bool checkAiProvider = true,
        bool checkAllowedHosts = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var problems = new List<string>(DatabaseProblems(configuration, requireDatabase));

        // The bundled model answers from canned text and cites only what retrieval handed it. It is
        // the right default for a checkout and the wrong model for a customer: a Production
        // deployment that never chose a provider would look configured, answer every question, and
        // never actually ask a model. Blank is refused for the same reason — the provider switch
        // treats an absent setting as 'example-local', so leaving it out is the same decision.
        var provider = configuration["Ai:Provider"];
        if (checkAiProvider
            && (string.IsNullOrWhiteSpace(provider)
                || string.Equals(provider.Trim(), ExampleLocalProvider, StringComparison.OrdinalIgnoreCase)))
        {
            problems.Add(
                $"Ai:Provider is '{ExampleLocalProvider}', the bundled example model. Production needs a real provider, "
                + $"for example '{OpenAiCompatibleProvider}' with Ai:OpenAiCompatible:BaseUrl set.");
        }

        RequireHttps(configuration, "Ai:Provider", OpenAiCompatibleProvider, "Ai:OpenAiCompatible:BaseUrl", problems);
        RequireHttps(configuration, "Embeddings:Provider", OpenAiCompatibleProvider, "Embeddings:BaseUrl", problems);

        if (checkOperatorSignIn)
        {
            if (string.IsNullOrWhiteSpace(configuration["OperatorAuth:Authority"])
                || string.IsNullOrWhiteSpace(configuration["OperatorAuth:ClientId"]))
            {
                problems.Add("OperatorAuth:Authority and OperatorAuth:ClientId are required: the operator area needs real sign-in.");
            }

            // A confidential client's secret is optional here — a public client with PKCE has none —
            // but the example's placeholder is not a secret, and a deployment that kept it would
            // fail the code exchange instead of refusing to start.
            if (ProductionSecrets.IsPlaceholder(configuration["OperatorAuth:ClientSecret"]))
            {
                problems.Add(ProductionSecrets.Problem("OperatorAuth:ClientSecret"));
            }
        }

        if (checkAllowedHosts)
        {
            // Host filtering is on by default and reads this list; '*' (the checkout's value) turns
            // it into a no-op, and an empty list does too (plan S8).
            var hosts = (configuration["AllowedHosts"] ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (hosts.Length == 0 || hosts.Contains("*", StringComparer.Ordinal))
            {
                problems.Add(
                    "AllowedHosts must name the public host (for example 'returns.example.com;localhost'), not '*' "
                    + "or nothing: the Host header feeds the sign-in redirect_uri and the site's redirects.");
            }
        }

        if (string.Equals(configuration["Payments:Provider"], "stripe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var key in new[] { "Payments:Stripe:SecretKey", "Payments:Stripe:WebhookSecret" })
            {
                if (ProductionSecrets.IsPlaceholder(configuration[key]))
                {
                    problems.Add(ProductionSecrets.Problem(key));
                }
            }

            // Optional: leaving it empty keeps the token field. Set to the example's placeholder it
            // would load Stripe.js with a key that cannot tokenise a card, so refuse it by name.
            var publishableKey = configuration["Payments:Stripe:PublishableKey"];
            if (!string.IsNullOrWhiteSpace(publishableKey) && ProductionSecrets.IsPlaceholder(publishableKey))
            {
                problems.Add(ProductionSecrets.Problem("Payments:Stripe:PublishableKey"));
            }

            // Optional: empty is the normal state outside a secret rotation, and a rotated-out
            // secret is still a real secret. The example's placeholder is neither, so refuse it by
            // name instead of accepting a value no Stripe signature can match.
            var previousWebhookSecret = configuration["Payments:Stripe:WebhookPreviousSecret"];
            if (ProductionSecrets.IsPlaceholder(previousWebhookSecret))
            {
                problems.Add(ProductionSecrets.Problem("Payments:Stripe:WebhookPreviousSecret"));
            }

            // The default is https, so an absent setting is safe. An explicit plain-http URL would
            // send the secret key and the card token across the network unwrapped.
            var stripeBaseUrl = configuration["Payments:Stripe:BaseUrl"];
            if (stripeBaseUrl is not null
                && (!Uri.TryCreate(stripeBaseUrl, UriKind.Absolute, out var stripeUri)
                    || stripeUri.Scheme != Uri.UriSchemeHttps))
            {
                problems.Add("Payments:Stripe:BaseUrl must be an https URL in Production.");
            }
        }

        // An API key the provider rejects is the same fault as a placeholder payment key: present,
        // non-empty and wrong. The example prints `EMBEDDINGS_API_KEY=replace-me` as a line to
        // uncomment, so a copy that did reaches the embedding provider with this repository's own
        // value and fails on its first call, after the deployment has already reported itself up.
        //
        // The model's key sits behind the provider flag above. The tool server calls no model and
        // passes `checkAiProvider: false` for that reason, so a key it never reads is not a fault it
        // can act on. The embeddings key stays outside the flag: every host that opens the corpus
        // embeds, the tool server included, so a placeholder there is refused everywhere.
        if (checkAiProvider && ProductionSecrets.IsPlaceholder(configuration["Ai:OpenAiCompatible:ApiKey"]))
        {
            problems.Add(ProductionSecrets.Problem("Ai:OpenAiCompatible:ApiKey"));
        }

        if (ProductionSecrets.IsPlaceholder(configuration["Embeddings:ApiKey"]))
        {
            problems.Add(ProductionSecrets.Problem("Embeddings:ApiKey"));
        }

        // Customer email is optional and off by default, but the example prints the SMTP user name
        // and password as lines to uncomment. A copy that uncomments one sends this repository's
        // placeholder as the credential, so refuse either placeholder by name.
        foreach (var key in new[] { "Notifications:Smtp:UserName", "Notifications:Smtp:Password" })
        {
            if (ProductionSecrets.IsPlaceholder(configuration[key]))
            {
                problems.Add(ProductionSecrets.Problem(key));
            }
        }

        return problems;
    }

    /// <summary>
    /// The database half of the rule, on its own. The RAG host is valid without a database — its
    /// lexical index reads the corpus and nothing else — so it applies this, with
    /// <paramref name="requireDatabase"/> saying whether a store is configured, without also
    /// acquiring a model-provider rule that does not apply to it.
    /// </summary>
    public static IReadOnlyList<string> DatabaseProblems(IConfiguration configuration, bool requireDatabase = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var connection = configuration.GetConnectionString("Rma");
        if (string.IsNullOrWhiteSpace(connection))
        {
            return requireDatabase ? ["ConnectionStrings:Rma is not set."] : [];
        }

        return ProductionDatabaseCredentials.ProblemWith(connection) is { } problem ? [problem] : [];
    }

    /// <summary>Throws with every problem listed when the configuration is unsafe for Production.</summary>
    public static void EnsureSafe(
        IConfiguration configuration,
        bool checkOperatorSignIn = false,
        bool requireDatabase = true,
        bool checkAiProvider = true,
        bool checkAllowedHosts = false)
    {
        var problems = Problems(configuration, checkOperatorSignIn, requireDatabase, checkAiProvider, checkAllowedHosts);
        if (problems.Count > 0)
        {
            throw ProductionConfigurationGuard.Refusal(problems.ToArray());
        }
    }

    private static void RequireHttps(IConfiguration configuration, string providerKey, string provider, string urlKey, List<string> problems)
    {
        if (!string.Equals(configuration[providerKey], provider, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!Uri.TryCreate(configuration[urlKey], UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add($"{urlKey} must be an https URL in Production.");
        }
    }
}
