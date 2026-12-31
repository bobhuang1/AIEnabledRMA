using AIEnabledRma.Web.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AIEnabledRma.Tests;

/// <summary>
/// Data-protection keys with a configured path are written to disk and can be read by a second
/// provider on the same path, which is what makes operator sessions and antiforgery tokens
/// survive a restart and a second web instance.
/// </summary>
public sealed class DataProtectionPersistenceTests
{
    [Fact]
    public void Keys_written_under_the_configured_path_are_read_by_a_second_provider()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rma-dp-" + Guid.NewGuid().ToString("N"));

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [DataProtectionSetup.KeyPathConfigurationKey] = directory,
                })
                .Build();

            string cipher;
            using (var first = Provider(configuration))
            {
                cipher = first.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("test-purpose")
                    .Protect("operator-session");
            }

            Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml"));

            using var second = Provider(configuration);
            Assert.Equal(
                "operator-session",
                second.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("test-purpose")
                    .Unprotect(cipher));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static ServiceProvider Provider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRmaDataProtection(configuration);
        return services.BuildServiceProvider();
    }
}
