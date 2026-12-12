using System.Net.Mail;
using Merchello.Core.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;

namespace Merchello.Email.Services;

/// <summary>
/// Decorates Umbraco's <see cref="IEmailSender"/> so Merchello emails carrying ambient SMTP headers
/// (such as RFC 8058 <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c> for abandoned-cart recovery)
/// emit those headers on the outbound <see cref="MimeMessage"/> for both network SMTP and pickup directory delivery.
/// Delegates transparently to the inner <see cref="IEmailSender"/> whenever no custom headers are present.
/// </summary>
public sealed class MerchelloHeaderAwareEmailSender(
    IEmailSender inner,
    IOptionsMonitor<GlobalSettings> globalSettings,
    ILogger<MerchelloHeaderAwareEmailSender> logger) : IEmailSender
{
    public bool IsEmailConfigured() => inner.IsEmailConfigured();

    public Task<bool> IsEmailAvailableAsync(CancellationToken cancellationToken = default)
        => inner.IsEmailAvailableAsync(cancellationToken);

    public Task SendAsync(EmailMessage message, string emailType)
        => SendAsync(message, emailType, enableNotification: false, expires: null);

    public Task SendAsync(EmailMessage message, string emailType, bool enableNotification)
        => SendAsync(message, emailType, enableNotification, expires: null);

    public async Task SendAsync(EmailMessage message, string emailType, bool enableNotification, TimeSpan? expires)
    {
        var headers = MerchelloEmailHeadersContext.CurrentHeaders;
        if (headers is not { Count: > 0 })
        {
            await inner.SendAsync(message, emailType, enableNotification, expires);
            return;
        }

        var settings = globalSettings.CurrentValue;
        var smtp = settings.Smtp;
        if (smtp == null || (!settings.IsSmtpServerConfigured && !settings.IsPickupDirectoryLocationConfigured))
        {
            // Non-SMTP / custom IEmailSender provider configured; preserve delegation cleanly.
            await inner.SendAsync(message, emailType, enableNotification, expires);
            return;
        }

        var defaultFrom = !string.IsNullOrWhiteSpace(smtp.From) ? smtp.From : (message.From ?? string.Empty);
        var mimeMessage = BuildMimeMessage(message, defaultFrom);
        ApplyHeaders(mimeMessage, headers);

        if (smtp.DeliveryMethod == SmtpDeliveryMethod.SpecifiedPickupDirectory &&
            !string.IsNullOrWhiteSpace(smtp.PickupDirectoryLocation))
        {
            Directory.CreateDirectory(smtp.PickupDirectoryLocation);
            var filePath = Path.Combine(smtp.PickupDirectoryLocation, $"{Guid.NewGuid()}.eml");
            await mimeMessage.WriteToAsync(filePath);
            return;
        }

        if (settings.IsSmtpServerConfigured && !string.IsNullOrWhiteSpace(smtp.Host))
        {
            using var client = new MailKit.Net.Smtp.SmtpClient();
            if (expires.HasValue && expires.Value > TimeSpan.Zero)
            {
                client.Timeout = (int)Math.Clamp(expires.Value.TotalMilliseconds, 1_000, int.MaxValue);
            }

            await client.ConnectAsync(
                smtp.Host,
                smtp.Port,
                (MailKit.Security.SecureSocketOptions)(int)smtp.SecureSocketOptions);

            if (!string.IsNullOrWhiteSpace(smtp.Username) && !string.IsNullOrWhiteSpace(smtp.Password))
            {
                await client.AuthenticateAsync(smtp.Username, smtp.Password);
            }

            await client.SendAsync(mimeMessage);
            await client.DisconnectAsync(quit: true);
            return;
        }

        logger.LogDebug("Falling back to inner IEmailSender for delivery with custom headers.");
        await inner.SendAsync(message, emailType, enableNotification, expires);
    }

    internal static MimeMessage BuildMimeMessage(EmailMessage message, string defaultFrom)
    {
        var mimeMessage = new MimeMessage();

        var fromAddress = !string.IsNullOrWhiteSpace(message.From) ? message.From : defaultFrom;
        if (!string.IsNullOrWhiteSpace(fromAddress))
        {
            mimeMessage.From.Add(MailboxAddress.Parse(fromAddress));
        }

        AddAddresses(mimeMessage.To, message.To);
        AddAddresses(mimeMessage.Cc, message.Cc);
        AddAddresses(mimeMessage.Bcc, message.Bcc);
        AddAddresses(mimeMessage.ReplyTo, message.ReplyTo);

        mimeMessage.Subject = message.Subject ?? string.Empty;

        var bodyBuilder = new BodyBuilder();
        if (message.IsBodyHtml)
        {
            bodyBuilder.HtmlBody = message.Body ?? string.Empty;
        }
        else
        {
            bodyBuilder.TextBody = message.Body ?? string.Empty;
        }

        if (message.HasAttachments && message.Attachments != null)
        {
            foreach (var attachment in message.Attachments)
            {
                if (attachment.Stream == null)
                {
                    continue;
                }

                if (attachment.Stream.CanSeek)
                {
                    attachment.Stream.Position = 0;
                }

                bodyBuilder.Attachments.Add(attachment.FileName, attachment.Stream);
            }
        }

        mimeMessage.Body = bodyBuilder.ToMessageBody();
        return mimeMessage;
    }

    internal static void ApplyHeaders(MimeMessage mimeMessage, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 })
        {
            return;
        }

        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(value) ||
                name.Contains('\r') || name.Contains('\n') ||
                value.Contains('\r') || value.Contains('\n'))
            {
                continue;
            }

            mimeMessage.Headers.Replace(name.Trim(), value.Trim());
        }
    }

    private static void AddAddresses(InternetAddressList target, IEnumerable<string?>? addresses)
    {
        if (addresses == null)
        {
            return;
        }

        foreach (var address in addresses)
        {
            if (!string.IsNullOrWhiteSpace(address))
            {
                target.Add(MailboxAddress.Parse(address));
            }
        }
    }
}
