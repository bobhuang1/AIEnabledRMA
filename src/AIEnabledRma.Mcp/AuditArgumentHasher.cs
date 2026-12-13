using System.Security.Cryptography;
using System.Text;
using AIEnabledRma.Domain.Configuration;
using Microsoft.Extensions.Hosting;

namespace AIEnabledRma.Mcp;

/// <summary>
/// Reduces a tool argument to the short fingerprint stored in <c>mcp_tool_calls</c> (plan S4).
/// </summary>
/// <remarks>
/// The fingerprint exists so repeated probing with one value is visible without storing the value.
/// An unkeyed SHA-256 prefix did not hide it: a phone number has about 10^10 candidates, so anyone
/// who could read the audit table could hash every one and read the lookups back. Keyed with a
/// secret the table does not hold, the same value still fingerprints the same (within one key), but
/// the table alone recovers nothing. Rotating the key starts a new epoch: rows hashed under the old
/// key stay comparable only with each other.
/// </remarks>
public sealed class AuditArgumentHasher
{
    public const string ConfigurationKey = "Mcp:AuditHashKey";

    /// <summary>The smallest key accepted, in bytes (HMAC-SHA256's block-size-independent floor).</summary>
    public const int MinimumKeyBytes = 32;

    /// <summary>
    /// The key a Development host and the tests use when none is configured. Public in the source,
    /// which is why Production refuses to start on it.
    /// </summary>
    internal static readonly byte[] DevelopmentKey = Encoding.UTF8.GetBytes("aienabledrma-development-audit-hash-key-not-a-secret");

    private readonly byte[] _key;

    public AuditArgumentHasher(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < MinimumKeyBytes)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be at least {MinimumKeyBytes} bytes.");
        }

        _key = key;
    }

    /// <summary>First 16 hex characters of HMAC-SHA256(key, value).</summary>
    public string Hash(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    /// <summary>
    /// The configured key (base64), or the development key outside Production.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Production without a key, or a key that is not base64 or is too short.
    /// </exception>
    public static AuditArgumentHasher FromConfiguration(string? configured, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (string.IsNullOrWhiteSpace(configured))
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException(
                    $"{ConfigurationKey} is not set. In Production the audit trail's argument fingerprints must be "
                    + "keyed with a secret, or the table alone is enough to recover low-entropy arguments such as "
                    + "phone numbers. Supply a base64 key of at least 32 bytes from the environment.");
            }

            return new AuditArgumentHasher(DevelopmentKey);
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(configured.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{ConfigurationKey} is not valid base64.");
        }

        // A key of the right shape and the wrong origin is still the example's value. The settings
        // file used to carry one: base64, longer than the floor, and published in this repository, so
        // a deployment that copied the file started keyed with a secret anyone can read. The example
        // is therefore refused by name, and the decoded text is checked as well as the raw value
        // because the marker inside a base64 example is only visible after decoding.
        if (environment.IsProduction()
            && (ProductionSecrets.IsPlaceholder(configured)
                || ProductionSecrets.IsPlaceholder(Encoding.UTF8.GetString(key))))
        {
            throw new InvalidOperationException(ProductionSecrets.Problem(ConfigurationKey));
        }

        return new AuditArgumentHasher(key);
    }
}
