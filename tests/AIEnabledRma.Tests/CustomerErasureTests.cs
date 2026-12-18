using AIEnabledRma.Data;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tests;

/// <summary>
/// Customer erasure against PostgreSQL: personal fields are cleared, addresses are removed and
/// returns survive with their shipping address unlinked.
/// </summary>
public sealed class CustomerErasureTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly LiveDatabase _database = new("rma_erasure", MigrateTemplate);

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    private static Task MigrateTemplate(RmaDbContext db) =>
        db.Database.MigrateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task Erasing_a_customer_removes_addresses_and_keeps_the_return()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var customerId = Guid.NewGuid();
        var addressId = Guid.NewGuid();
        var returnId = Guid.NewGuid();

        await using (var seed = _database.CreateContext())
        {
            var address = new Address
            {
                Id = addressId,
                CustomerId = customerId,
                Label = "Home",
                Line1 = "1 Kingsway",
                City = "Leeds",
                PostalCode = "LS1 2AB",
                CountryCode = "GB",
            };

            seed.Customers.Add(new Customer
            {
                Id = customerId,
                FirstName = "Jane",
                MiddleName = "Q",
                LastName = "Smith",
                CompanyName = "Example Ltd",
                Email = "Jane.Smith@Example.com",
                SecondaryEmail = "jane.alt@example.com",
                PhoneNumber = "555-0100",
                TaxId = "TAX-123",
                EmailOptIn = true,
                CreatedAtUtc = Now,
                Addresses = [address],
            });

            seed.RmaRequests.Add(new RmaRequest
            {
                Id = returnId,
                RmaNumber = "RMA-ERASE-00001",
                CustomerId = customerId,
                ShipToAddressId = addressId,
                Status = RmaRequestStatus.Closed,
                CreatedAtUtc = Now,
                UpdatedAtUtc = Now,
            });

            await seed.SaveChangesAsync(cancellationToken);
        }

        await using (var db = _database.CreateContext())
        {
            var plan = Assert.Single(await CustomerEraser.PlanAsync(db, "jane.smith@example.com", cancellationToken));

            Assert.Equal(customerId, plan.Id);
            Assert.DoesNotContain("Jane.Smith@Example.com", plan.MaskedEmail, StringComparison.Ordinal);
            Assert.Equal(1, plan.AddressCount);
            Assert.Equal(1, plan.ReturnCount);

            var result = await CustomerEraser.EraseAsync(db, customerId, cancellationToken);

            Assert.Equal(1, result.AddressesRemoved);
            Assert.Equal(1, result.ReturnsKept);
            Assert.StartsWith("erased+", result.NewEmail, StringComparison.Ordinal);
            Assert.EndsWith("@invalid", result.NewEmail, StringComparison.Ordinal);
        }

        await using (var check = _database.CreateContext())
        {
            var customer = await check.Customers.AsNoTracking().SingleAsync(c => c.Id == customerId, cancellationToken);

            Assert.Equal("Erased", customer.FirstName);
            Assert.Equal("Customer", customer.LastName);
            Assert.Null(customer.MiddleName);
            Assert.Null(customer.CompanyName);
            Assert.Null(customer.SecondaryEmail);
            Assert.Null(customer.TaxId);
            Assert.False(customer.EmailOptIn);
            Assert.Equal("erased", customer.PhoneNumber);
            Assert.DoesNotContain("jane", customer.Email, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await check.Addresses.AsNoTracking().Where(a => a.CustomerId == customerId).ToListAsync(cancellationToken));

            var kept = await check.RmaRequests.AsNoTracking().SingleAsync(r => r.Id == returnId, cancellationToken);

            Assert.Equal("RMA-ERASE-00001", kept.RmaNumber);
            Assert.Equal(customerId, kept.CustomerId);
            Assert.Null(kept.ShipToAddressId);
            Assert.Empty(await CustomerEraser.PlanAsync(check, "jane.smith@example.com", cancellationToken));
        }
    }
}
