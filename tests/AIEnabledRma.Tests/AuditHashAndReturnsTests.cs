using System.Security.Cryptography;
using System.Text;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Configuration;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan W4: the audit trail's argument fingerprints are keyed (S4), and the returns listing is
/// projected and paged in SQL rather than built from every aggregate (E2).
/// </summary>
public sealed class AuditHashAndReturnsTests
{
    private static readonly byte[] KeyA = Enumerable.Repeat((byte)0xA1, 32).ToArray();
    private static readonly byte[] KeyB = Enumerable.Repeat((byte)0xB2, 32).ToArray();

    [Fact]
    public void One_key_fingerprints_a_value_the_same_way_and_another_key_does_not()
    {
        var a = new AuditArgumentHasher(KeyA);
        var b = new AuditArgumentHasher(KeyB);

        Assert.Equal(a.Hash("\"+1 555 0100\""), new AuditArgumentHasher(KeyA).Hash("\"+1 555 0100\""));
        Assert.NotEqual(a.Hash("\"+1 555 0100\""), b.Hash("\"+1 555 0100\""));
        Assert.Matches("^[0-9a-f]{16}$", a.Hash("x"));
    }

    [Fact]
    public void The_fingerprint_is_not_the_unkeyed_sha256_prefix_the_table_used_to_hold()
    {
        const string value = "\"+1 555 0100\"";
        var unkeyed = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

        Assert.NotEqual(unkeyed, new AuditArgumentHasher(AuditArgumentHasher.DevelopmentKey).Hash(value));
        Assert.NotEqual(unkeyed, new AuditArgumentHasher(KeyA).Hash(value));
    }

    [Fact]
    public void A_short_or_malformed_key_is_refused()
    {
        var production = new Environment(Environments.Production);

        Assert.Throws<InvalidOperationException>(() => new AuditArgumentHasher(new byte[16]));
        Assert.Throws<InvalidOperationException>(() => AuditArgumentHasher.FromConfiguration("not base64 !!", production));
        Assert.Throws<InvalidOperationException>(() =>
            AuditArgumentHasher.FromConfiguration(Convert.ToBase64String(new byte[8]), production));
    }

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Testing", null, true)]
    [InlineData("Production", null, false)]
    [InlineData("Production", "", false)]
    [InlineData("Production", "oaGhoaGhoaGhoaGhoaGhoaGhoaGhoaGhoaGhoaGhoaE=", true)]
    public void The_tool_server_refuses_production_without_a_key(string environment, string? key, bool starts)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = environment,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Rma"] = "Host=db.internal;Database=rma;Username=rma;Password=not-a-development-default",
            [AuditArgumentHasher.ConfigurationKey] = key,
        });

        // The registration both transports share, so one refusal covers stdio and HTTP.
        void Compose() => builder.Services.AddRmaMcpServices(builder.Configuration, builder.Environment);

        if (starts)
        {
            Compose();
            using var host = builder.Build();
            Assert.NotNull(host.Services.GetRequiredService<AuditArgumentHasher>());
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(Compose);
            Assert.Contains(AuditArgumentHasher.ConfigurationKey, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_returns_listing_pages_in_sql_and_still_counts_every_return()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new LiveDatabase("rma_returns_page");
        await database.InitializeAsync();

        Guid customerId;
        await using (var db = database.CreateContext())
        {
            await db.Database.MigrateAsync(ct);
            await DemoDataSeeder.SeedAsync(db, ct, DateOnly.FromDateTime(DateTime.UtcNow));

            var customer = await db.Customers.OrderBy(c => c.Id).FirstAsync(ct);
            var address = await db.Addresses.FirstAsync(a => a.CustomerId == customer.Id, ct);
            var device = await db.Devices.OrderBy(d => d.Id).FirstAsync(ct);
            customerId = customer.Id;

            var start = DateTimeOffset.UtcNow.AddDays(-100);
            for (var i = 0; i < 60; i++)
            {
                db.RmaRequests.Add(new RmaRequest
                {
                    Id = Guid.NewGuid(),
                    RmaNumber = $"RMA-TEST-{i:D5}",
                    CustomerId = customer.Id,
                    ShipToAddressId = address.Id,
                    Status = RmaRequestStatus.AwaitingShipment,
                    Kind = RmaRequestKind.Warranty,
                    CurrencyCode = "USD",
                    EligibilityReason = "synthetic",
                    PolicyRuleTrace = "synthetic",
                    CreatedAtUtc = start.AddHours(i),
                    UpdatedAtUtc = start.AddHours(i),
                    Lines =
                    [
                        new RmaLine { Id = Guid.NewGuid(), DeviceId = device.Id, ProblemDescription = "synthetic one" },
                        new RmaLine { Id = Guid.NewGuid(), DeviceId = device.Id, ProblemDescription = "synthetic two" },
                    ],
                });
            }

            await db.SaveChangesAsync(ct);
        }

        await using var read = database.CreateContext();
        var repository = new RmaRepository(read);
        var expectedTotal = await read.RmaRequests.CountAsync(r => r.CustomerId == customerId, ct);

        var (page, total) = await repository.SummariesForCustomerAsync(customerId, 50, ct);

        Assert.Equal(expectedTotal, total);
        Assert.True(total >= 60);
        Assert.Equal(50, page.Count);
        Assert.Equal(page.OrderByDescending(r => r.CreatedAtUtc).Select(r => r.Id), page.Select(r => r.Id));

        var newest = page[0];
        Assert.Equal("RMA-TEST-00059", newest.RmaNumber);
        Assert.Equal(2, newest.LineCount);

        // The projection loads nothing into the change tracker: no aggregate was materialised.
        Assert.Empty(read.ChangeTracker.Entries());
    }

    /// <summary>
    /// The example settings file is copied into a deployment, so the key it ships has to be one the
    /// host refuses. It was not: the line was base64 of a phrase, which had the shape of a key, the
    /// length of a key and the origin of a published example — and the secret scan found it before
    /// any test did. The refusal reads the decoded text as well as the raw value.
    /// </summary>
    [Fact]
    public void The_key_in_the_example_settings_is_refused_in_production()
    {
        const string name = "MCP_AUDIT_HASH_KEY=";

        var value = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "prod.env.example"))
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith(name, StringComparison.Ordinal))
            .Select(line => line[name.Length..])
            .Single();

        var error = Assert.Throws<InvalidOperationException>(() =>
            AuditArgumentHasher.FromConfiguration(value, new Environment(Environments.Production)));

        Assert.Equal(ProductionSecrets.Problem(AuditArgumentHasher.ConfigurationKey), error.Message);
    }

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

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
