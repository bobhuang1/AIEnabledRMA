using System.Net;
using System.Net.Mail;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Web.Notifications;

/// <summary>SMTP settings for customer notifications. Bound from <c>Notifications:Smtp</c>.</summary>
public sealed class SmtpNotificationOptions
{
    public const string SectionName = "Notifications:Smtp";

    public bool Enabled { get; set; }

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public bool UseStartTls { get; set; } = true;

    public string FromAddress { get; set; } = string.Empty;

    public string FromName { get; set; } = "Returns";

    public string? UserName { get; set; }

    public string? Password { get; set; }
}

/// <summary>Sends customer messages through SMTP. Does nothing while disabled.</summary>
public sealed class SmtpCustomerNotifier(IOptions<SmtpNotificationOptions> options) : ICustomerNotifier
{
    public async Task NotifyAsync(CustomerNotification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var message = new MailMessage
        {
            From = new MailAddress(settings.FromAddress, settings.FromName),
            Subject = notification.Subject,
            Body = notification.Body,
            IsBodyHtml = false,
        };
        message.To.Add(new MailAddress(notification.RecipientEmail, notification.RecipientName));

        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = settings.UseStartTls,
        };

        if (!string.IsNullOrEmpty(settings.UserName))
        {
            client.Credentials = new NetworkCredential(settings.UserName, settings.Password);
        }

        await client.SendMailAsync(message, cancellationToken);
    }
}
