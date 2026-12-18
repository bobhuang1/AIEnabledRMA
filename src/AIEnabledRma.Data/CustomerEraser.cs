using AIEnabledRma.Domain.Customers;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Data;

/// <summary>What an erasure found for one customer, shown before anything changes.</summary>
public sealed record CustomerErasureMatch(
    Guid Id,
    string MaskedName,
    string MaskedEmail,
    int AddressCount,
    int ReturnCount);

/// <summary>What one erasure changed.</summary>
public sealed record CustomerErasureResult(
    Guid CustomerId,
    int AddressesRemoved,
    int ReturnsKept,
    string NewEmail);

/// <summary>
/// Erases a customer's personal details while keeping the return records that accounting needs.
/// </summary>
/// <remarks>
/// The customer row is anonymised in place rather than deleted: returns point at it with
/// <c>OnDelete(SetNull)</c>, and deleting the row would also take the audit link to who owned the
/// returns. Addresses are removed; a return's shipping address becomes null by the database's
/// foreign key. The email becomes a non-deliverable reservation address unique to the id, so the
/// row cannot collide with another customer and notifications can never reach the person again.
/// </remarks>
public static class CustomerEraser
{
    private static async Task<IReadOnlyList<Customer>> FindAsync(
        RmaDbContext db,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        var normalized = email.Trim().ToLowerInvariant();

        return await db.Customers
            .AsNoTracking()
            .Include(customer => customer.Addresses)
            .Where(customer => customer.Email.ToLower() == normalized)
            .OrderBy(customer => customer.Id)
            .ToListAsync(cancellationToken);
    }

    public static async Task<IReadOnlyList<CustomerErasureMatch>> PlanAsync(
        RmaDbContext db,
        string email,
        CancellationToken cancellationToken)
    {
        var matches = await FindAsync(db, email, cancellationToken);
        var plans = new List<CustomerErasureMatch>(matches.Count);

        foreach (var customer in matches)
        {
            var returns = await db.RmaRequests.CountAsync(
                request => request.CustomerId == customer.Id,
                cancellationToken);

            plans.Add(new CustomerErasureMatch(
                customer.Id,
                MaskName(customer.FirstName, customer.LastName),
                Mask(customer.Email),
                customer.Addresses.Count,
                returns));
        }

        return plans;
    }

    public static async Task<CustomerErasureResult> EraseAsync(
        RmaDbContext db,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        var customer = await db.Customers
            .Include(candidate => candidate.Addresses)
            .FirstOrDefaultAsync(candidate => candidate.Id == customerId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer {customerId} was not found.");

        var returns = await db.RmaRequests.CountAsync(
            request => request.CustomerId == customerId,
            cancellationToken);
        var addresses = customer.Addresses.Count;

        customer.FirstName = "Erased";
        customer.MiddleName = null;
        customer.LastName = "Customer";
        customer.CompanyName = null;
        customer.ExternalCustomerId = null;
        customer.SecondaryEmail = null;
        customer.PhoneNumber = "erased";
        customer.PreferredLanguage = null;
        customer.TaxId = null;
        customer.EmailOptIn = false;
        customer.Email = $"erased+{customer.Id:N}@invalid";

        foreach (var address in customer.Addresses.ToList())
        {
            db.Addresses.Remove(address);
        }

        await db.SaveChangesAsync(cancellationToken);

        return new CustomerErasureResult(customerId, addresses, returns, customer.Email);
    }

    private static string MaskName(string firstName, string lastName) =>
        (string.IsNullOrWhiteSpace(firstName) ? "***" : firstName[..1] + "***")
        + " "
        + (string.IsNullOrWhiteSpace(lastName) ? "***" : lastName[..1] + "***");

    private static string Mask(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
        {
            return "***";
        }

        return email[0] + "***" + email[at..];
    }
}
