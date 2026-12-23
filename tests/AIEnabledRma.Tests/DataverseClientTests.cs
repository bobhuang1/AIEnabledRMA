using System.Net;
using System.Text;
using System.Text.Json;
using AIEnabledRma.Rag.Cases;

namespace AIEnabledRma.Tests;

/// <summary>
/// The Dataverse source has a production client-credentials token provider now. These tests pin
/// what the owner configures, that the token request carries the right fields and caches the token,
/// and that a failure never prints the client secret.
/// </summary>
public sealed class DataverseClientTests
{
    private static DataverseOptions ValidOptions() => new()
    {
        BaseUrl = "https://contoso.crm.dynamics.com/",
        TenantId = "11111111-2222-3333-4444-555555555555",
        ClientId = "66666666-7777-8888-9999-000000000000",
        ClientSecret = "super-secret-client-value",
    };

    [Fact]
    public void Options_validation_names_the_environment_variable_for_each_missing_value()
    {
        var errors = new DataverseOptions().Validate();

        Assert.Contains(errors, error => error.Contains("DATAVERSE_BASE_URL", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("DATAVERSE_TENANT_ID", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("DATAVERSE_CLIENT_ID", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("DATAVERSE_CLIENT_SECRET", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://contoso.crm.dynamics.com")]
    [InlineData("https://localhost")]
    [InlineData("https://example.com")]
    [InlineData("https://org.placeholder")]
    [InlineData("not-a-url")]
    public void Options_validation_rejects_a_non_https_or_example_base_url(string baseUrl)
    {
        var options = ValidOptions();
        options.BaseUrl = baseUrl;

        var errors = options.Validate();

        Assert.Contains(errors, error => error.Contains("DATAVERSE_BASE_URL", StringComparison.Ordinal));
    }

    [Fact]
    public void Options_validation_accepts_a_real_base_url_and_trims_the_trailing_slash()
    {
        var options = ValidOptions();

        Assert.Empty(options.Validate());
        Assert.Equal("https://contoso.crm.dynamics.com", options.NormalizedBaseUrl);
        Assert.Equal("https://contoso.crm.dynamics.com/api/data/v9.2/", options.ApiBaseUrl);
        Assert.Equal("https://login.microsoftonline.com", options.NormalizedAuthorityBaseUrl);
    }

    [Fact]
    public void Options_validation_accepts_a_local_fake_endpoint_only_when_allowed()
    {
        var options = ValidOptions();
        options.BaseUrl = "http://fake-dataverse:8080";
        options.AuthorityBaseUrl = "http://fake-dataverse:8080";

        var refused = options.Validate();
        Assert.Contains(refused, error => error.Contains("DATAVERSE_BASE_URL", StringComparison.Ordinal));
        Assert.Contains(refused, error => error.Contains("DATAVERSE_AUTHORITY_BASE_URL", StringComparison.Ordinal));

        options.AllowLocalEndpoint = true;
        Assert.Empty(options.Validate());
        Assert.Equal("http://fake-dataverse:8080/api/data/v9.2/", options.ApiBaseUrl);
        Assert.Equal("http://fake-dataverse:8080", options.NormalizedAuthorityBaseUrl);
    }

    [Theory]
    [InlineData("https://login.contoso-tenant.net/")]
    [InlineData("https://evil-tenant.net/")]
    [InlineData("https://login.microsoftonline.com.evil-tenant.net/")]
    public void Options_validation_rejects_a_non_microsoft_authority_without_an_allowlist(string authority)
    {
        var options = ValidOptions();
        options.AuthorityBaseUrl = authority;

        var errors = options.Validate();

        Assert.Contains(errors, error => error.Contains("DATAVERSE_AUTHORITY_BASE_URL", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("DATAVERSE_AUTHORITY_HOST_ALLOWLIST", StringComparison.Ordinal));
    }

    [Fact]
    public void Options_validation_accepts_an_allowlisted_authority_host()
    {
        var options = ValidOptions();
        options.AuthorityBaseUrl = "https://login.contoso-tenant.net/";
        options.AuthorityHostAllowlist = "login.contoso-tenant.net";

        Assert.Empty(options.Validate());
        Assert.Equal("https://login.contoso-tenant.net", options.NormalizedAuthorityBaseUrl);
    }

    [Fact]
    public void Options_validation_still_rejects_an_example_or_placeholder_authority_in_the_allowlist()
    {
        var options = ValidOptions();
        options.AuthorityBaseUrl = "https://example.com/";
        options.AuthorityHostAllowlist = "example.com";

        Assert.NotEmpty(options.Validate());
    }

    [Fact]
    public void Options_validation_rejects_a_secret_that_is_a_placeholder_without_printing_it()
    {
        var options = ValidOptions();
        options.ClientSecret = "replace-me-client-secret";

        var errors = options.Validate();

        Assert.Contains(errors, error => error.Contains("DATAVERSE_CLIENT_SECRET", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.Contains("replace-me-client-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Token_provider_posts_client_credentials_and_caches_the_token()
    {
        var handler = new QueueHandler(TokenResponse("token-1", 3600));
        var time = new FixedTime(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        using var http = new HttpClient(handler);
        var provider = new ClientCredentialsDataverseTokenProvider(http, ValidOptions(), time);

        var first = await provider.GetTokenAsync(CancellationToken.None);
        var second = await provider.GetTokenAsync(CancellationToken.None);

        Assert.Equal("token-1", first);
        Assert.Equal("token-1", second);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(
            "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/oauth2/v2.0/token",
            request.Uri);
        Assert.StartsWith("application/x-www-form-urlencoded", request.ContentType, StringComparison.OrdinalIgnoreCase);

        var form = ParseForm(request.Body);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("66666666-7777-8888-9999-000000000000", form["client_id"]);
        Assert.Equal("super-secret-client-value", form["client_secret"]);
        Assert.Equal("https://contoso.crm.dynamics.com/.default", form["scope"]);
    }

    [Fact]
    public async Task Token_provider_uses_a_configured_authority_base_url()
    {
        var options = ValidOptions();
        options.AuthorityBaseUrl = "https://login.contoso-tenant.net/";
        options.AuthorityHostAllowlist = "login.contoso-tenant.net";
        var handler = new QueueHandler(TokenResponse("token-1", 3600));
        using var http = new HttpClient(handler);
        var provider = new ClientCredentialsDataverseTokenProvider(http, options);

        Assert.Equal("token-1", await provider.GetTokenAsync(CancellationToken.None));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(
            "https://login.contoso-tenant.net/11111111-2222-3333-4444-555555555555/oauth2/v2.0/token",
            request.Uri);
    }

    [Fact]
    public async Task Token_provider_refreshes_when_less_than_a_minute_remains()
    {
        var handler = new QueueHandler(TokenResponse("token-1", 120), TokenResponse("token-2", 3600));
        var time = new FixedTime(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        using var http = new HttpClient(handler);
        var provider = new ClientCredentialsDataverseTokenProvider(http, ValidOptions(), time);

        Assert.Equal("token-1", await provider.GetTokenAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(62));
        Assert.Equal("token-2", await provider.GetTokenAsync(CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Token_provider_reports_the_provider_error_without_leaking_the_secret()
    {
        const string secret = "super-secret-client-value";
        var body = """{"error":"invalid_client","error_description":"bad secret super-secret-client-value"}""";
        var handler = new QueueHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        var provider = new ClientCredentialsDataverseTokenProvider(http, ValidOptions());

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.GetTokenAsync(CancellationToken.None));

        Assert.Contains("401", failure.Message, StringComparison.Ordinal);
        Assert.Contains("invalid_client", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Token_provider_reports_invalid_options_without_printing_the_secret()
    {
        var options = ValidOptions();
        options.ClientId = string.Empty;
        using var http = new HttpClient(new QueueHandler());

        var failure = Assert.Throws<ArgumentException>(
            () => new ClientCredentialsDataverseTokenProvider(http, options));

        Assert.Contains("DATAVERSE_CLIENT_ID", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(options.ClientSecret, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_admin_command_names_the_dataverse_source_and_its_settings()
    {
        var program = TestRepo.RepositoryText("tools", "DbAdmin", "Program.cs")
            .ReplaceLineEndings("\n");

        Assert.Contains("kb-cases (--file <json> | --dataverse)", program, StringComparison.Ordinal);
        Assert.Contains("--dataverse", program, StringComparison.Ordinal);
        Assert.Contains("either --file <cases.json> or --dataverse, not both", program, StringComparison.Ordinal);
        Assert.Contains("BaseAddress = new Uri(dataverseOptions.ApiBaseUrl)", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_BASE_URL", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_TENANT_ID", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_CLIENT_ID", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_CLIENT_SECRET", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_ALLOW_LOCAL", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_AUTHORITY_BASE_URL", program, StringComparison.Ordinal);
        Assert.Contains("DATAVERSE_AUTHORITY_HOST_ALLOWLIST", program, StringComparison.Ordinal);
        Assert.Contains("refused in Production", program, StringComparison.Ordinal);
        Assert.Contains("validate-dataverse", program, StringComparison.Ordinal);
        Assert.Contains("ReadDataverseOptions()", program, StringComparison.Ordinal);
        Assert.Contains("Dataverse settings are valid.", program, StringComparison.Ordinal);

        var compose = TestRepo.RepositoryText("docker-compose.prod.yml")
            .ReplaceLineEndings("\n");
        Assert.Contains("Dataverse__AllowLocalEndpoint: ${DATAVERSE_ALLOW_LOCAL:-false}", compose, StringComparison.Ordinal);
        Assert.Contains("Dataverse__AuthorityBaseUrl: ${DATAVERSE_AUTHORITY_BASE_URL:-}", compose, StringComparison.Ordinal);
        Assert.Contains("Dataverse__AuthorityHostAllowlist: ${DATAVERSE_AUTHORITY_HOST_ALLOWLIST:-}", compose, StringComparison.Ordinal);
        Assert.Contains("Payments__Stripe__BaseUrl: ${STRIPE_API_BASE_URL:-https://api.stripe.com/}", compose, StringComparison.Ordinal);
    }

    private static HttpResponseMessage TokenResponse(string token, int expiresIn) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new { access_token = token, expires_in = expiresIn, token_type = "Bearer" }),
            Encoding.UTF8,
            "application/json"),
    };

    private static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                pair => Uri.UnescapeDataString(pair.Length > 1 ? pair[1].Replace('+', ' ') : string.Empty));

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string Body, string? ContentType);

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.ToString(),
                body,
                request.Content?.Headers.ContentType?.ToString()));

            return _responses.Count > 0
                ? _responses.Dequeue()
                : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
