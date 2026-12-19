using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Rma;

namespace AIEnabledRma.Domain.Operations;

/// <summary>
/// The messages a customer receives about their return. Kept in the domain so the confirmation
/// and the operator status changes cannot drift apart in wording or in what they disclose: a
/// message names the reference and the status, and never repeats an address or a payment token.
/// </summary>
public static class CustomerNotifications
{
    public static CustomerNotification Confirmed(string email, string name, string rmaNumber) =>
        new(
            email,
            name,
            $"Return {rmaNumber} confirmed",
            $"""
            Hello {name},

            We have received your return {rmaNumber}. Its status is confirmed.

            Quote {rmaNumber} if you contact us about it.
            """);

    public static CustomerNotification StatusChanged(
        string email,
        string name,
        string rmaNumber,
        RmaRequestStatus status)
    {
        var wording = FriendlyStatus(status);

        return new(
            email,
            name,
            $"Return {rmaNumber} is now {wording}",
            $"""
            Hello {name},

            The status of return {rmaNumber} is now {wording}.

            Quote {rmaNumber} if you contact us about it.
            """);
    }

    /// <summary>The key that allows only one confirmation message for a return.</summary>
    public static string ConfirmedKey(string rmaNumber) => $"confirmed:{rmaNumber}";

    /// <summary>The key that allows only one message for each status of a return.</summary>
    public static string StatusChangedKey(string rmaNumber, RmaRequestStatus status) =>
        $"status:{rmaNumber}:{status}";

    /// <summary>The customer-facing wording for a status, so a message never shows an enum name.</summary>
    public static string FriendlyStatus(RmaRequestStatus status) => status switch
    {
        RmaRequestStatus.Draft => "not yet submitted",
        RmaRequestStatus.PendingPayment => "awaiting payment",
        RmaRequestStatus.Approved => "approved",
        RmaRequestStatus.AwaitingShipment => "ready to be sent to us",
        RmaRequestStatus.Received => "received by our team",
        RmaRequestStatus.InRepair => "in repair",
        RmaRequestStatus.Repaired => "repaired",
        RmaRequestStatus.ShippedToCustomer => "on its way back to you",
        RmaRequestStatus.Closed => "closed",
        RmaRequestStatus.Cancelled => "cancelled",
        RmaRequestStatus.Rejected => "not eligible",
        RmaRequestStatus.NeedsReview => "with a specialist",
        _ => "updated",
    };
}
