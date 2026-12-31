using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AIEnabledRma.Web.Security;

/// <summary>
/// Sets up the data-protection keys that protect operator cookies and antiforgery tokens.
/// </summary>
/// <remarks>
/// Without a key path the keys live in the container's temporary storage: every restart signs
/// everyone out, and a second web instance cannot read the first one's cookies or tokens. A
/// deployment sets <c>DataProtection:KeyPath</c> to a persistent volume so the keys survive both.
/// </remarks>
public static class DataProtectionSetup
{
    public const string KeyPathConfigurationKey = "DataProtection:KeyPath";

    public const string ApplicationName = "AIEnabledRma";

    public static IServiceCollection AddRmaDataProtection(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var builder = services.AddDataProtection().SetApplicationName(ApplicationName);

        var keyPath = configuration[KeyPathConfigurationKey];
        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            var directory = Directory.CreateDirectory(keyPath);
            builder.PersistKeysToFileSystem(directory);
        }

        return services;
    }
}
