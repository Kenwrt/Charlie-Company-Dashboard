using System.Net;
using System.Net.Mail;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class SmtpIdentityEmailSender(
    IOptions<EmailOptions> options,
    ResendEmailClient resend) : IEmailSender<ApplicationUser>
{
    private readonly EmailOptions settings = options.Value;

    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
        SendAsync(email, "Confirm your account", $"Confirm your account by <a style='color:#f9c228' href=\"{confirmationLink}\">clicking here</a>.");

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
        SendAsync(email, "Reset your password", $"Set or reset your password by <a style='color:#f9c228' href=\"{resetLink}\">clicking here</a>. This link is intended only for you.");

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
        SendAsync(email, "Password reset code", $"Your password reset code is: <strong>{WebUtility.HtmlEncode(resetCode)}</strong>");

    private async Task SendAsync(string recipient, string subject, string htmlBody)
    {
        subject = CentralCommandBrand.Subject(subject);
        htmlBody = CentralCommandBrand.Email(CentralCommandBrand.Panel(htmlBody));
        if (settings.Provider.Equals("Resend", StringComparison.OrdinalIgnoreCase))
        {
            await resend.SendAsync(recipient, subject, htmlBody);
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.SmtpHost) || string.IsNullOrWhiteSpace(settings.FromAddress))
            throw new InvalidOperationException("Email service is not configured. Set Email:SmtpHost and Email:FromAddress.");

        using var message = new MailMessage { From = new MailAddress(settings.FromAddress, settings.FromName), Subject = subject, Body = htmlBody, IsBodyHtml = true };
        message.To.Add(recipient);
        using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort) { EnableSsl = settings.UseSsl };
        if (!string.IsNullOrWhiteSpace(settings.Username))
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);
        await client.SendMailAsync(message);
    }
}
