using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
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
    string NewEmail,
    int ReturnsRedacted,
    int LinesRedacted,
    int ReviewItemsRedacted,
    int OutboxMessagesRedacted);

/// <summary>
/// Erases a customer's personal details while keeping the return records that accounting needs.
/// </summary>
/// <remarks>
/// The customer row is anonymised in place rather than deleted: returns point at it with
/// <c>OnDelete(SetNull)</c>, and deleting the row would also take the audit link to who owned the
/// returns. Addresses are removed; a return's shipping address becomes null by the database's
/// foreign key. The email becomes a non-deliverable reservation address unique to the id, so the
/// row cannot collide with another customer and notifications can never reach the person again.
/// Free text on returns, return lines and linked review items is redacted as well: the policy and
/// accounting facts stay, the words the customer typed do not. Serial numbers stay because they
/// identify the unit, not the person. Every applied erasure writes an <see cref="OperatorAction"/>
/// naming who ran it, in the same transaction as the redaction.
/// </remarks>
public static class CustomerEraser
{
    private const string Redacted = "[erased]";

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
        string erasedBy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(erasedBy);

        var customer = await db.Customers
            .Include(candidate => candidate.Addresses)
            .FirstOrDefaultAsync(candidate => candidate.Id == customerId, cancellationToken)
            ?? throw new InvalidOperationException($"Customer {customerId} was not found.");

        var returns = await db.RmaRequests
            .Include(request => request.Lines)
            .Include(request => request.Exclusions)
            .Where(request => request.CustomerId == customerId)
            .ToListAsync(cancellationToken);

        var returnIds = returns.Select(request => request.Id).ToList();
        var reviewItems = await db.ReviewItems
            .Where(item => item.CustomerId == customerId
                || (item.RmaRequestId != null && returnIds.Contains(item.RmaRequestId.Value)))
            .ToListAsync(cancellationToken);

        // Outbox rows keep the address, the name and the message text of every customer
        // notification, sent, pending or failed. A row is matched by the customer id it was stored
        // with and by the customer's current and secondary address, so a message sent before an
        // address change is redacted when it carries the id. Rows written before the customer_id
        // column have no id and are matched only by an address the customer still has;
        // docs/operations.md states that limit for the operator. They belong to the same person
        // and are redacted in the same transaction; the delivery state stays for the operator's
        // failed-message list.
        var originalEmail = customer.Email.Trim().ToLowerInvariant();
        var knownEmails = new List<string> { originalEmail };
        if (!string.IsNullOrWhiteSpace(customer.SecondaryEmail))
        {
            knownEmails.Add(customer.SecondaryEmail.Trim().ToLowerInvariant());
        }

        var outboxMessages = await db.NotificationOutbox
            .Where(message => message.CustomerId == customerId
                || knownEmails.Contains(message.RecipientEmail.ToLower()))
            .ToListAsync(cancellationToken);

        var addresses = customer.Addresses.Count;
        var linesRedacted = 0;
        var returnsRedacted = 0;
        var outboxRedacted = 0;
        var erasedEmail = $"erased+{customer.Id:N}@invalid";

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
        customer.Email = erasedEmail;

        foreach (var address in customer.Addresses.ToList())
        {
            db.Addresses.Remove(address);
        }

        foreach (var request in returns)
        {
            var changed = false;
            changed |= RedactField(request.CancellationReason, value => request.CancellationReason = value);
            changed |= RedactField(request.TroubleshootingSummary, value => request.TroubleshootingSummary = value);

            foreach (var line in request.Lines)
            {
                if (line.ProblemDescription != Redacted || line.WhatCustomerTried is not null
                    || line.RecommendedStepsJson is not null)
                {
                    line.ProblemDescription = Redacted;
                    line.WhatCustomerTried = null;
                    line.RecommendedStepsJson = null;
                    linesRedacted++;
                    changed = true;
                }
            }

            foreach (var exclusion in request.Exclusions)
            {
                if (exclusion.Explanation is not null)
                {
                    exclusion.Explanation = null;
                    changed = true;
                }
            }

            if (changed)
            {
                request.UpdatedAtUtc = DateTimeOffset.UtcNow;
                returnsRedacted++;
            }
        }

        var reviewItemsRedacted = 0;
        foreach (var item in reviewItems)
        {
            var changed = false;
            if (item.Explanation is not null && item.Explanation != Redacted)
            {
                item.Explanation = Redacted;
                changed = true;
            }

            if (item.Resolution is not null && item.Resolution != Redacted)
            {
                item.Resolution = Redacted;
                changed = true;
            }

            if (changed)
            {
                reviewItemsRedacted++;
            }
        }

        foreach (var message in outboxMessages)
        {
            var changed = false;
            if (message.RecipientEmail != erasedEmail)
            {
                message.RecipientEmail = erasedEmail;
                changed = true;
            }

            if (message.RecipientName != "Erased Customer")
            {
                message.RecipientName = "Erased Customer";
                changed = true;
            }

            changed |= RedactField(message.Subject, value => message.Subject = value!);
            changed |= RedactField(message.Body, value => message.Body = value!);
            changed |= RedactField(message.LastError, value => message.LastError = value);

            if (changed)
            {
                outboxRedacted++;
            }
        }

        db.OperatorActions.Add(new OperatorAction
        {
            Id = Guid.NewGuid(),
            AtUtc = DateTimeOffset.UtcNow,
            Operator = Truncate(erasedBy, 256),
            Action = "erase-customer",
            Target = customerId.ToString(),
            Detail = Truncate(
                $"removed {addresses} address(es); redacted {returnsRedacted} return(s), "
                + $"{linesRedacted} line(s), {reviewItemsRedacted} review item(s), "
                + $"{outboxRedacted} outbox message(s)",
                2000),
            Succeeded = true,
        });

        await db.SaveChangesAsync(cancellationToken);

        return new CustomerErasureResult(
            customerId,
            addresses,
            returns.Count,
            customer.Email,
            returnsRedacted,
            linesRedacted,
            reviewItemsRedacted,
            outboxRedacted);
    }

    private static bool RedactField(string? value, Action<string?> set)
    {
        if (value is null || value == Redacted)
        {
            return false;
        }

        set(Redacted);
        return true;
    }

    private static string Truncate(string value, int max) => value[..Math.Min(value.Length, max)];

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
