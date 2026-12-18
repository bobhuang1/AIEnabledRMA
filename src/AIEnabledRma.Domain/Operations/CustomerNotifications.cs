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

            We have received your return {rmaNumber}. Its status is Confirmed.

            Quote {rmaNumber} if you contact us about it.
            """);

    public static CustomerNotification StatusChanged(
        string email,
        string name,
        string rmaNumber,
        RmaRequestStatus status) =>
        new(
            email,
            name,
            $"Return {rmaNumber} is now {status}",
            $"""
            Hello {name},

            The status of return {rmaNumber} is now {status}.

            Quote {rmaNumber} if you contact us about it.
            """);
}
