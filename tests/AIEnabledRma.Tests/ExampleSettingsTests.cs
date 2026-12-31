using System.Text;
using System.Text.RegularExpressions;
using AIEnabledRma.Domain.Configuration;
using AIEnabledRma.Mcp;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Cases;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AIEnabledRma.Tests;

/// <summary>
/// <c>deploy/prod.env.example</c> is copied into a deployment and filled in, so every secret it ships
/// has to be a value the hosts refuse. The rules arrived one at a time, and the audit key got
/// through: it was base64, longer than the floor, and published in this repository, so a copy
/// started keyed with a value anyone can read. This walks the file instead of naming one line, so a
/// secret added to the example cannot arrive without a rule that refuses it.
/// </summary>
public sealed class ExampleSettingsTests
{
    private const string SafePassword = "Very-Long-Synthetic-Password-123";

    private const string SafeSecret = "synthetic-value-for-the-test-not-a-real-secret";

    /// <summary>The secret variables the example ships, and the setting each one fills.</summary>
    /// <remarks>
    /// Written out here on purpose: which setting a variable fills is a decision of the pack, not
    /// something a test can read out of the example. The test fails when the example grows a line
    /// this table does not name, which is the moment the decision has to be made.
    /// </remarks>
    private static readonly Dictionary<string, string> SecretVariables = new(StringComparer.Ordinal)
    {
        ["POSTGRES_PASSWORD"] = "ConnectionStrings:Rma",
        ["DATAVERSE_CLIENT_SECRET"] = "Dataverse:ClientSecret",
        ["RMA_OPERATIONS_KEY"] = RagAdminGate.ApiKeyConfigurationKey,
        ["RAG_ADMIN_KEY"] = RagAdminGate.ApiKeyConfigurationKey,
        ["OIDC_OPERATOR_CLIENT_SECRET"] = "OperatorAuth:ClientSecret",
        ["STRIPE_SECRET_KEY"] = "Payments:Stripe:SecretKey",
        ["STRIPE_WEBHOOK_SECRET"] = "Payments:Stripe:WebhookSecret",
        ["STRIPE_WEBHOOK_PREVIOUS_SECRET"] = "Payments:Stripe:WebhookPreviousSecret",
        ["MCP_AUDIT_HASH_KEY"] = AuditArgumentHasher.ConfigurationKey,
        ["AI_API_KEY"] = "Ai:OpenAiCompatible:ApiKey",
        ["EMBEDDINGS_API_KEY"] = "Embeddings:ApiKey",
        ["SMTP_USERNAME"] = "Notifications:Smtp:UserName",
        ["SMTP_PASSWORD"] = "Notifications:Smtp:Password",
    };

    /// <summary>Everything else the example or the pack names: a host, an identifier, a mode.</summary>
    private static readonly HashSet<string> NotSecrets = new(StringComparer.Ordinal)
    {
        "POSTGRES_USER",
        "POSTGRES_DB",
        "RMA_WEB_HOST",
        "RMA_MCP_HOST",
        "ACME_EMAIL",
        "OIDC_AUTHORITY",
        "OIDC_OPERATOR_CLIENT_ID",
        "MCP_CLIENT_ID",
        "AI_PROVIDER",
        "AI_BASE_URL",
        "GIT_REVISION",
        "RAG_VECTOR_STORE",
        "EMBEDDINGS_PROVIDER",
        "EMBEDDINGS_BASE_URL",
        "EMBEDDINGS_MODEL",
        "EMBEDDINGS_DIMENSIONS",
        "STRIPE_PUBLISHABLE_KEY",
        "BACKUP_REMOTE",
        "BACKUP_KEEP_DAYS",
    };

    /// <summary>
    /// The pack reads these with <c>:?</c>, so compose refuses to start a deployment that leaves one
    /// out. Every one of them therefore has to be in the example; a variable the pack requires and
    /// the example forgets is a deployment that cannot be filled in from the file it was told to copy.
    /// </summary>
    [Fact]
    public void The_example_names_every_value_the_pack_requires()
    {
        var required = Regex.Matches(
                File.ReadAllText(Path.Combine(RepositoryRoot(), "docker-compose.prod.yml")),
                @"\$\{([A-Z][A-Z0-9_]*):\?")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(required);

        var named = ActiveLines(File.ReadAllText(ExamplePath()));

        var missing = required.Where(name => !named.ContainsKey(name)).Order(StringComparer.Ordinal).ToArray();

        Assert.True(
            missing.Length == 0,
            $"docker-compose.prod.yml requires {string.Join(", ", missing)}, and deploy/prod.env.example does not name it.");
    }

    /// <summary>
    /// Every line the example leaves uncommented is either a secret with a rule or a setting that is
    /// not one. A new line with no entry is a secret nobody has decided about, which is how the audit
    /// key reached a deployment.
    /// </summary>
    [Fact]
    public void Every_line_the_example_ships_is_classified()
    {
        foreach (var name in ActiveLines(File.ReadAllText(ExamplePath())).Keys)
        {
            Assert.True(
                SecretVariables.ContainsKey(name) || NotSecrets.Contains(name),
                $"{name} is in deploy/prod.env.example, and this test does not say whether it is a secret.");
        }
    }

    /// <summary>
    /// The walk itself: take each secret's own value from the file, hand it to the rule that guards
    /// the setting it fills, and require a refusal that names that setting. Read from the file rather
    /// than written into the test, so the value that ships is the value that was checked.
    /// </summary>
    [Fact]
    public void Every_secret_the_example_ships_is_refused_by_name()
    {
        var shipped = AllLines(File.ReadAllText(ExamplePath()));

        foreach (var (variable, configurationKey) in SecretVariables)
        {
            Assert.True(
                shipped.TryGetValue(variable, out var value),
                $"{variable} is classified as a secret, and the example does not ship a value for it.");

            // Base64 hides the marker: the audit key's text is only visible after decoding, which is
            // why its rule reads both forms and this test does too.
            Assert.True(
                ProductionSecrets.IsPlaceholder(value) || ProductionSecrets.IsPlaceholder(Decoded(value)),
                $"{variable}'s example value carries no marker a rule could recognise, so a copy would be accepted: {value}");

            AssertRefused(configurationKey, value!);
        }
    }

    private static void AssertRefused(string configurationKey, string value)
    {
        switch (configurationKey)
        {
            case AuditArgumentHasher.ConfigurationKey:
            {
                var error = Assert.Throws<InvalidOperationException>(
                    () => AuditArgumentHasher.FromConfiguration(value, new TestEnvironment(Environments.Production)));

                Assert.Contains(configurationKey, error.Message, StringComparison.Ordinal);
                break;
            }

            case RagAdminGate.ApiKeyConfigurationKey:
            {
                var error = Assert.Throws<InvalidOperationException>(
                    () => RagAdminGate.EnsureStartupAllowed(value, isDevelopment: false));

                Assert.Contains(configurationKey, error.Message, StringComparison.Ordinal);
                break;
            }

            case "Dataverse:ClientSecret":
            {
                // The Dataverse settings are checked by their own validator, which names the
                // operator's environment variable rather than the configuration key.
                var errors = new DataverseOptions
                {
                    BaseUrl = "https://contoso.crm.dynamics.com",
                    TenantId = "tenant-id-for-the-test",
                    ClientId = "client-id-for-the-test",
                    ClientSecret = value,
                }.Validate();

                Assert.Contains(
                    errors,
                    error => error.Contains("DATAVERSE_CLIENT_SECRET", StringComparison.Ordinal));
                break;
            }

            case "ConnectionStrings:Rma":
            {
                // Built the way the pack builds it from POSTGRES_*, so the rule reads the password the
                // example ships rather than a value this test chose.
                var connection =
                    $"Host=postgres;Port=5432;Database=rmaprod;Username=rma_app;Password={value}";

                var problems = ProductionConfiguration.Problems(SafeConfiguration(("ConnectionStrings:Rma", connection)));

                Assert.Contains(problems, problem => problem.Contains("password", StringComparison.OrdinalIgnoreCase));
                break;
            }

            default:
            {
                var problems = ProductionConfiguration.Problems(
                    SafeConfiguration((configurationKey, value)),
                    checkOperatorSignIn: true);

                Assert.Contains(
                    problems,
                    problem => problem.Contains(configurationKey, StringComparison.Ordinal));
                break;
            }
        }
    }

    /// <summary>
    /// A Production configuration that is safe apart from the one value under test, so a refusal can
    /// only come from that value.
    /// </summary>
    private static IConfiguration SafeConfiguration(params (string Key, string Value)[] overrides)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:Rma"] =
                $"Host=postgres;Port=5432;Database=rmaprod;Username=rma_app;Password={SafePassword}",
            ["Ai:Provider"] = "openai-compatible",
            ["Ai:OpenAiCompatible:BaseUrl"] = "https://llm.internal.example.com/v1",
            ["Ai:OpenAiCompatible:ApiKey"] = string.Empty,
            ["Embeddings:Provider"] = "ollama",
            ["Embeddings:BaseUrl"] = "http://ollama:11434",
            ["Embeddings:ApiKey"] = string.Empty,
            ["OperatorAuth:Authority"] = "https://idp.example.com/realms/rma",
            ["OperatorAuth:ClientId"] = "rma-operator",
            ["OperatorAuth:ClientSecret"] = SafeSecret,
            ["AllowedHosts"] = "returns.example.com;localhost",
            ["Payments:Provider"] = "stripe",
            ["Payments:Stripe:SecretKey"] = SafeSecret,
            ["Payments:Stripe:WebhookSecret"] = SafeSecret,
            [RagAdminGate.ApiKeyConfigurationKey] = SafeSecret,
            [AuditArgumentHasher.ConfigurationKey] = Convert.ToBase64String(Enumerable.Repeat((byte)0x5A, 32).ToArray()),
        };

        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();
    }

    /// <summary>Every line the file leaves uncommented: the values a copy of it actually carries.</summary>
    private static Dictionary<string, string> ActiveLines(string text) =>
        Parse(text, onlyActive: true);

    /// <summary>
    /// Every line that names a variable, commented or not: the file also prints values to uncomment,
    /// such as the embedding key, and a copy that uncomments one starts with it.
    /// </summary>
    private static Dictionary<string, string> AllLines(string text) =>
        Parse(text, onlyActive: false);

    private static Dictionary<string, string> Parse(string text, bool onlyActive)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            var commented = line.StartsWith('#');

            if (onlyActive && commented)
            {
                continue;
            }

            var body = commented ? line.TrimStart('#').Trim() : line;

            // A variable name, not prose: the comment paragraphs in this file contain `=` too.
            var match = Regex.Match(body, @"^([A-Z][A-Z0-9_]*)=(.*)$");

            if (!match.Success)
            {
                continue;
            }

            values[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }

        return values;
    }

    /// <summary>The base64 value's text when it decodes, and null when it is not base64.</summary>
    private static string? Decoded(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value.Trim()));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string ExamplePath() =>
        Path.Combine(RepositoryRoot(), "deploy", "prod.env.example");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
