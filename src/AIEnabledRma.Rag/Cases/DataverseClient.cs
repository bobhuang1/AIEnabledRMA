using System.Globalization;
using System.Text.Json;

namespace AIEnabledRma.Rag.Cases;

/// <summary>
/// Owner-supplied connection settings for the Dataverse case source. The values come from the
/// environment as <c>Dataverse__BaseUrl</c>, <c>Dataverse__TenantId</c>,
/// <c>Dataverse__ClientId</c> and <c>Dataverse__ClientSecret</c>, or directly as
/// <c>DATAVERSE_BASE_URL</c>, <c>DATAVERSE_TENANT_ID</c>, <c>DATAVERSE_CLIENT_ID</c> and
/// <c>DATAVERSE_CLIENT_SECRET</c>.
/// </summary>
public sealed class DataverseOptions
{
    public const string SectionName = "Dataverse";

    public string BaseUrl { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>The Entra ID authority root; default the public Microsoft login host.</summary>
    public string AuthorityBaseUrl { get; set; } = "https://login.microsoftonline.com";

    /// <summary>
    /// Extra authority host names allowed beside https://login.microsoftonline.com, separated by
    /// commas. Local drills use <see cref="AllowLocalEndpoint"/> instead.
    /// </summary>
    public string AuthorityHostAllowlist { get; set; } = string.Empty;

    /// <summary>
    /// Local drill only: accept a loopback or Compose-network http endpoint and a custom authority.
    /// DbAdmin refuses this flag in Production.
    /// </summary>
    public bool AllowLocalEndpoint { get; set; }

    /// <summary>The base URL without a trailing slash, ready to append <c>/.default</c>.</summary>
    public string NormalizedBaseUrl => BaseUrl.Trim().TrimEnd('/');

    /// <summary>The authority root without a trailing slash.</summary>
    public string NormalizedAuthorityBaseUrl =>
        string.IsNullOrWhiteSpace(AuthorityBaseUrl)
            ? "https://login.microsoftonline.com"
            : AuthorityBaseUrl.Trim().TrimEnd('/');

    /// <summary>The Dataverse Web API base URL for this organisation.</summary>
    public string ApiBaseUrl => NormalizedBaseUrl + "/api/data/v9.2/";

    /// <summary>
    /// Returns one message per unusable setting. Messages name the operator environment
    /// variable, never the value of a secret.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        var baseUrl = BaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            errors.Add("DATAVERSE_BASE_URL is required.");
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                 || !(string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                      || (AllowLocalEndpoint && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
                 || string.IsNullOrWhiteSpace(uri.Host))
        {
            errors.Add(AllowLocalEndpoint
                ? "DATAVERSE_BASE_URL must be an absolute http or https URL in a local drill."
                : "DATAVERSE_BASE_URL must be an absolute https URL, for example https://<org>.crm.dynamics.com.");
        }
        else if (!AllowLocalEndpoint && (IsPlaceholder(baseUrl) || IsExampleHost(uri.Host)))
        {
            errors.Add("DATAVERSE_BASE_URL must name the owner's real Dataverse organisation, not an example or placeholder host.");
        }

        var authorityBaseUrl = AuthorityBaseUrl.Trim();
        if (!string.IsNullOrWhiteSpace(authorityBaseUrl))
        {
            if (!Uri.TryCreate(authorityBaseUrl, UriKind.Absolute, out var authorityUri)
                || !(string.Equals(authorityUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                     || (AllowLocalEndpoint && string.Equals(authorityUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
                || string.IsNullOrWhiteSpace(authorityUri.Host)
                || !string.IsNullOrEmpty(authorityUri.UserInfo))
            {
                errors.Add(AllowLocalEndpoint
                    ? "DATAVERSE_AUTHORITY_BASE_URL must be an absolute http or https URL in a local drill."
                    : "DATAVERSE_AUTHORITY_BASE_URL must be an absolute https URL, for example https://login.microsoftonline.com.");
            }
            else if (!AllowLocalEndpoint)
            {
                var host = NormalizeHost(authorityUri.Host);
                if (IsPlaceholder(authorityBaseUrl) || IsExampleHost(host))
                {
                    errors.Add("DATAVERSE_AUTHORITY_BASE_URL must name the real Microsoft identity authority, not an example or placeholder host.");
                }
                else if (!IsAllowedAuthorityHost(authorityUri, host))
                {
                    errors.Add("DATAVERSE_AUTHORITY_BASE_URL must use https://login.microsoftonline.com unless another host is listed in DATAVERSE_AUTHORITY_HOST_ALLOWLIST.");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(TenantId))
        {
            errors.Add("DATAVERSE_TENANT_ID is required.");
        }
        else if (IsPlaceholder(TenantId))
        {
            errors.Add("DATAVERSE_TENANT_ID still holds a placeholder.");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            errors.Add("DATAVERSE_CLIENT_ID is required.");
        }
        else if (IsPlaceholder(ClientId))
        {
            errors.Add("DATAVERSE_CLIENT_ID still holds a placeholder.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecret))
        {
            errors.Add("DATAVERSE_CLIENT_SECRET is required.");
        }
        else if (IsPlaceholder(ClientSecret))
        {
            errors.Add("DATAVERSE_CLIENT_SECRET still holds a placeholder.");
        }

        return errors;
    }

    private const string MicrosoftAuthorityHost = "login.microsoftonline.com";

    private bool IsAllowedAuthorityHost(Uri authority, string host)
    {
        if (!authority.IsDefaultPort || authority.AbsolutePath.Trim('/').Length > 0)
        {
            return false;
        }

        if (string.Equals(host, MicrosoftAuthorityHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var entry in AuthorityHostAllowlist.Split(
                     ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsPlaceholder(entry)
                && string.Equals(NormalizeHost(entry), host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeHost(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private static bool IsPlaceholder(string value)
    {
        var lower = value.ToLowerInvariant();
        return lower.Contains("replace-me", StringComparison.Ordinal)
            || lower.Contains("replace-with", StringComparison.Ordinal)
            || lower.Contains("replace_me", StringComparison.Ordinal)
            || lower.Contains("change-me", StringComparison.Ordinal)
            || lower.Contains("placeholder", StringComparison.Ordinal)
            || lower.Contains("your-secret", StringComparison.Ordinal)
            || lower.Contains("your-key", StringComparison.Ordinal);
    }

    private static bool IsExampleHost(string host)
    {
        var lower = host.ToLowerInvariant();
        return lower == "localhost"
            || lower.EndsWith(".localhost", StringComparison.Ordinal)
            || lower == "example.com"
            || lower.EndsWith(".example.com", StringComparison.Ordinal)
            || lower == "example.org"
            || lower.EndsWith(".example.org", StringComparison.Ordinal)
            || lower == "example.net"
            || lower.EndsWith(".example.net", StringComparison.Ordinal)
            || lower.EndsWith(".example", StringComparison.Ordinal)
            || lower.EndsWith(".test", StringComparison.Ordinal)
            || lower.EndsWith(".invalid", StringComparison.Ordinal)
            || lower == "example";
    }
}

/// <summary>
/// Gets a Dataverse Web API bearer token with the Entra ID client-credentials flow. The token is
/// cached until a minute before it expires, so one ingestion run asks the identity provider once
/// instead of once per page.
/// </summary>
public sealed class ClientCredentialsDataverseTokenProvider : IDataverseTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly DataverseOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public ClientCredentialsDataverseTokenProvider(HttpClient http, DataverseOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(options));
        }

        _http = http;
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_token is not null && now < _expiresAt - RefreshMargin)
        {
            return _token;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            now = _time.GetUtcNow();
            if (_token is not null && now < _expiresAt - RefreshMargin)
            {
                return _token;
            }

            var tokenEndpoint =
                $"{_options.NormalizedAuthorityBaseUrl}/{Uri.EscapeDataString(_options.TenantId.Trim())}/oauth2/v2.0/token";

            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _options.ClientId.Trim(),
                    ["client_secret"] = _options.ClientSecret,
                    ["scope"] = _options.NormalizedBaseUrl + "/.default",
                }),
            };

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var code = ErrorCode(body);
                var detail = code is null ? string.Empty : $" ({code})";
                // The body can echo request details, so only the provider's error code is reported.
                throw new HttpRequestException(
                    $"Dataverse token request failed with HTTP {(int)response.StatusCode}{detail}.");
            }

            string accessToken;
            int expiresIn;

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                accessToken = root.TryGetProperty("access_token", out var token)
                    && token.ValueKind == JsonValueKind.String
                    ? token.GetString() ?? string.Empty
                    : string.Empty;

                expiresIn = 3600;
                if (root.TryGetProperty("expires_in", out var expires))
                {
                    if (expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var seconds))
                    {
                        expiresIn = seconds;
                    }
                    else if (expires.ValueKind == JsonValueKind.String
                             && int.TryParse(expires.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    {
                        expiresIn = parsed;
                    }
                }
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Dataverse token response was not valid JSON.");
            }

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException("Dataverse token response did not contain an access token.");
            }

            _token = accessToken;
            _expiresAt = now.AddSeconds(expiresIn > 0 ? expiresIn : 0);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? ErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
            {
                var value = error.GetString();
                if (!string.IsNullOrWhiteSpace(value) && value.Length <= 100)
                {
                    return value;
                }
            }
        }
        catch (JsonException)
        {
            // A non-JSON error page says nothing a caller can use beyond the status code.
        }

        return null;
    }
}
