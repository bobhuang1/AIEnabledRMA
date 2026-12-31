using AIEnabledRma.Data;
using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Two small deterministic choices that decide which address and which identifier the system
/// accepts. Both are easy to invert without a test noticing.
/// </summary>
public sealed class AddressResolutionAndIdentifierTests
{
    [Fact]
    public async Task A_tied_address_score_prefers_the_default_address()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = new LiveDatabase("addr_tie");
        await database.InitializeAsync();

        var customer = TestData.Customer();
        var nonDefault = TestData.Address(label: "Warehouse", isDefault: false, customerId: customer.Id);
        var defaultAddress = TestData.Address(label: "Home", isDefault: true, customerId: customer.Id);

        // The label is not part of the flattened address, so both score identically.
        customer.Addresses.Add(nonDefault);
        customer.Addresses.Add(defaultAddress);

        await using (var seed = database.CreateContext())
        {
            await seed.Database.MigrateAsync(cancellationToken);
            seed.Customers.Add(customer);
            await seed.SaveChangesAsync(cancellationToken);
        }

        await using var db = database.CreateContext();
        var repository = new CustomerRepository(db, Options.Create(new CustomerLookupOptions()));

        var resolution = await repository.ResolveAddressAsync(
            customer.Id,
            "1 Infinite Loop Cupertino CA 95014 US",
            cancellationToken);

        Assert.NotNull(resolution);
        Assert.Equal(defaultAddress.Id, resolution.Address.Id);
        Assert.True(resolution.Address.IsDefault);
    }

    [Fact]
    public void Exact_length_rules_accept_only_the_listed_lengths()
    {
        var classifier = new DeviceIdentifierClassifier(new DeviceIdentifierRules
        {
            Rules =
            [
                new DeviceIdentifierRule
                {
                    Kind = DeviceIdentifierKind.MacAddress,
                    Normalization = DeviceIdentifierNormalization.HexOnly,
                    ExactLengths = [12],
                },
            ],
        });

        var accepted = classifier.Classify("A4:C1:F2:E3:00:01");
        var rejected = classifier.Classify("A4:C1:F2:E3:00");

        Assert.Equal(DeviceIdentifierKind.MacAddress, accepted.Kind);
        Assert.True(accepted.PassedFormatValidation);
        Assert.Equal(DeviceIdentifierKind.Unknown, rejected.Kind);
        Assert.False(rejected.PassedFormatValidation);
    }
}
