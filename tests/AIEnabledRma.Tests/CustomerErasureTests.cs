using AIEnabledRma.Data;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tests;

/// <summary>
/// Customer erasure against PostgreSQL: personal fields are cleared, addresses are removed, free
/// text on returns and linked review items is redacted, and a durable record names who ran it.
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
    public async Task Erasing_a_customer_removes_addresses_and_redacts_free_text_while_keeping_returns()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var customerId = Guid.NewGuid();
        var addressId = Guid.NewGuid();
        var returnId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();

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

            seed.Products.Add(new AIEnabledRma.Domain.Catalog.Product
            {
                Id = productId,
                Sku = "SKU-ERASE-1",
                Name = "Widget",
            });

            seed.Devices.Add(new AIEnabledRma.Domain.Catalog.Device
            {
                Id = deviceId,
                SerialNumber = "SN-ERASE-1",
                ProductId = productId,
            });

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
                CancellationReason = "Customer Jane Smith called from 555-0100",
                TroubleshootingSummary = "Jane said the screen was cracked",
                CreatedAtUtc = Now,
                UpdatedAtUtc = Now,
                Lines = [new RmaLine
                {
                    Id = lineId,
                    DeviceId = deviceId,
                    ProblemDescription = "My name is Jane Smith and my email is jane@example.com",
                    WhatCustomerTried = "Sign in as jane@example.com",
                    RecommendedStepsJson = "[\"Call Jane\"]",
                }],
            });

            seed.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                Id = Guid.NewGuid(),
                DedupeKey = "erasure-notice-1",
                CustomerId = customerId,
                RecipientEmail = "Jane.Smith@Example.com",
                RecipientName = "Jane Smith",
                Subject = "Return RMA-ERASE-00001 received",
                Body = "Hello Jane, we received your return.",
                CreatedAtUtc = Now,
                NextAttemptAtUtc = Now,
            });

            // A message sent before the customer changed address, and one to her secondary
            // address: neither matches the current email, and both belong to the same person.
            seed.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                Id = Guid.NewGuid(),
                DedupeKey = "erasure-notice-old-address",
                CustomerId = customerId,
                RecipientEmail = "jane.old@example.com",
                RecipientName = "Jane Smith",
                Subject = "Return RMA-ERASE-00001 status",
                Body = "Hello Jane, this went to your old address.",
                CreatedAtUtc = Now,
                NextAttemptAtUtc = Now,
            });

            seed.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                Id = Guid.NewGuid(),
                DedupeKey = "erasure-notice-secondary",
                RecipientEmail = "jane.alt@example.com",
                RecipientName = "Jane Smith",
                Subject = "Return RMA-ERASE-00001 update",
                Body = "Hello Jane, this went to your secondary address.",
                CreatedAtUtc = Now,
                NextAttemptAtUtc = Now,
            });

            // Another customer's message must stay untouched by this erasure.
            seed.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                Id = Guid.NewGuid(),
                DedupeKey = "erasure-notice-other-customer",
                CustomerId = Guid.NewGuid(),
                RecipientEmail = "sam@example.com",
                RecipientName = "Sam Other",
                Subject = "Return RMA-ERASE-00002 received",
                Body = "Hello Sam, we received your return.",
                CreatedAtUtc = Now,
                NextAttemptAtUtc = Now,
            });

            seed.ReviewItems.Add(new ReviewItem
            {
                Id = reviewId,
                CreatedAtUtc = Now,
                Source = ReviewSources.StartRefused,
                Reason = "human review",
                Explanation = "Jane Smith at jane@example.com asked",
                CustomerId = customerId,
                RmaRequestId = returnId,
                Resolution = "Called Jane Smith back",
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

            var result = await CustomerEraser.EraseAsync(db, customerId, "operator-demo", cancellationToken);

            Assert.Equal(1, result.AddressesRemoved);
            Assert.Equal(1, result.ReturnsKept);
            Assert.Equal(1, result.ReturnsRedacted);
            Assert.Equal(1, result.LinesRedacted);
            Assert.Equal(1, result.ReviewItemsRedacted);
            Assert.Equal(3, result.OutboxMessagesRedacted);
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

            var kept = await check.RmaRequests.AsNoTracking().Include(r => r.Lines).SingleAsync(r => r.Id == returnId, cancellationToken);

            Assert.Equal("RMA-ERASE-00001", kept.RmaNumber);
            Assert.Equal(customerId, kept.CustomerId);
            Assert.Null(kept.ShipToAddressId);
            Assert.Equal("[erased]", kept.CancellationReason);
            Assert.Equal("[erased]", kept.TroubleshootingSummary);

            var line = Assert.Single(kept.Lines);
            Assert.Equal("[erased]", line.ProblemDescription);
            Assert.Null(line.WhatCustomerTried);
            Assert.Null(line.RecommendedStepsJson);
            Assert.Equal("SN-ERASE-1", (await check.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceId, cancellationToken)).SerialNumber);

            var outbox = await check.NotificationOutbox.AsNoTracking().SingleAsync(message => message.DedupeKey == "erasure-notice-1", cancellationToken);
            Assert.StartsWith("erased+", outbox.RecipientEmail, StringComparison.Ordinal);
            Assert.EndsWith("@invalid", outbox.RecipientEmail, StringComparison.Ordinal);
            Assert.Equal("Erased Customer", outbox.RecipientName);
            Assert.Equal("[erased]", outbox.Subject);
            Assert.Equal("[erased]", outbox.Body);

            foreach (var key in new[] { "erasure-notice-1", "erasure-notice-old-address", "erasure-notice-secondary" })
            {
                var message = await check.NotificationOutbox.AsNoTracking().SingleAsync(m => m.DedupeKey == key, cancellationToken);
                Assert.StartsWith("erased+", message.RecipientEmail, StringComparison.Ordinal);
                Assert.Equal("Erased Customer", message.RecipientName);
                Assert.Equal("[erased]", message.Subject);
                Assert.Equal("[erased]", message.Body);
            }

            var other = await check.NotificationOutbox.AsNoTracking().SingleAsync(
                message => message.DedupeKey == "erasure-notice-other-customer",
                cancellationToken);
            Assert.Equal("sam@example.com", other.RecipientEmail);
            Assert.Equal("Sam Other", other.RecipientName);
            Assert.Equal("Hello Sam, we received your return.", other.Body);

            var review = await check.ReviewItems.AsNoTracking().SingleAsync(item => item.Id == reviewId, cancellationToken);
            Assert.Equal("[erased]", review.Explanation);
            Assert.Equal("[erased]", review.Resolution);

            var action = Assert.Single(await check.OperatorActions.AsNoTracking().Where(a => a.Action == "erase-customer").ToListAsync(cancellationToken));
            Assert.Equal("operator-demo", action.Operator);
            Assert.Equal(customerId.ToString(), action.Target);
            Assert.True(action.Succeeded);
            Assert.Contains("redacted 1 return(s)", action.Detail!, StringComparison.Ordinal);

            Assert.Empty(await CustomerEraser.PlanAsync(check, "jane.smith@example.com", cancellationToken));
        }
    }
}
