namespace AIEnabledRma.Domain.Abstractions;

/// <summary>One message to a customer, ready for a delivery adapter.</summary>
public sealed record CustomerNotification(
    string RecipientEmail,
    string RecipientName,
    string Subject,
    string Body);

/// <summary>
/// Outbound customer messages. The workflow and the operator service only build the message; a
/// deployment decides how it is delivered, and a delivery failure never rolls back a return step.
/// </summary>
public interface ICustomerNotifier
{
    Task NotifyAsync(CustomerNotification notification, CancellationToken cancellationToken);
}
