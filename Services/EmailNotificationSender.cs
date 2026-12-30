using System.Net;
using System.Net.Mail;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class EmailNotificationSender(
    IOptions<NotificationOptions> options,
    IOptions<EmailOptions> identityEmailOptions,
    ResendEmailClient resend,
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ILogger<EmailNotificationSender> logger) : IOutboundNotificationSender
{
    private readonly EmailNotificationOptions emailOptions = options.Value.Email;
    private readonly EmailOptions sharedEmailOptions = identityEmailOptions.Value;

    public async Task SendAsync(NotificationRecipient recipient, NotificationMessage message, CancellationToken cancellationToken)
    {
        if (!recipient.IsActive || !recipient.EnableEmail || string.IsNullOrWhiteSpace(recipient.EmailAddress) || !emailOptions.Enabled)
        {
            return;
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var normalizedEmail = recipient.EmailAddress.Trim().ToUpperInvariant();
            var phoneNumber = recipient.CellPhoneNumber;
            if (await db.Users.AsNoTracking().AnyAsync(user =>
                user.LockoutEnabled && user.LockoutEnd > now &&
                (user.NormalizedEmail == normalizedEmail ||
                 (phoneNumber != null && phoneNumber != "" && user.PhoneNumberConfirmed && user.PhoneNumber == phoneNumber)),
                cancellationToken))
            {
                return;
            }

            var title = message.Subject;
            const string legacyPrefix = "Charley Company: ";
            if (message.HtmlBody is null && title.StartsWith(legacyPrefix, StringComparison.Ordinal))
                title = title[legacyPrefix.Length..];

            var subject = CentralCommandBrand.Subject(title);
            var html = CentralCommandBrand.Email(message.HtmlBody ?? CentralCommandBrand.Notification(title, message.Body));
            var text = message.HtmlBody is null ? CentralCommandBrand.Text(message.Body) : message.Body;

            if (sharedEmailOptions.Provider.Equals("Resend", StringComparison.OrdinalIgnoreCase))
            {
                await resend.SendAsync(recipient.EmailAddress, subject, html, text, cancellationToken);
                logger.LogInformation("Resend notification sent to {EmailAddress} for {EventType}.", recipient.EmailAddress, message.EventType);
                return;
            }

            if (string.IsNullOrWhiteSpace(emailOptions.SmtpHost))
            {
                logger.LogInformation(
                    "Email notification simulated for {EmailAddress}. Configure Notifications:Email:SmtpHost to send real email. Subject: {Subject}",
                    recipient.EmailAddress,
                    message.Subject);
                return;
            }

            using var mailMessage = new MailMessage(
                emailOptions.FromAddress,
                recipient.EmailAddress,
                subject,
                html)
            {
                IsBodyHtml = true
            };

            using var smtpClient = new SmtpClient(emailOptions.SmtpHost, emailOptions.SmtpPort)
            {
                EnableSsl = emailOptions.UseSsl
            };

            if (!string.IsNullOrWhiteSpace(emailOptions.UserName))
            {
                smtpClient.Credentials = new NetworkCredential(emailOptions.UserName, emailOptions.Password);
            }

            await smtpClient.SendMailAsync(mailMessage, cancellationToken);
            logger.LogInformation("Email notification sent to {EmailAddress} for {EventType}.", recipient.EmailAddress, message.EventType);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Email notification failed for {EmailAddress}.", recipient.EmailAddress);
            Console.Error.WriteLine(ex);
        }
    }
}
