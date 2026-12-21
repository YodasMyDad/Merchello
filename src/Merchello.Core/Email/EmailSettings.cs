using Merchello.Core.Email.Models;

namespace Merchello.Core.Email;

/// <summary>
/// Configuration settings for the email system.
/// </summary>
public class EmailSettings
{
    /// <summary>
    /// View locations for email templates (supports format string with {0} placeholder).
    /// Host site templates under /Views/Emails/ take precedence over built-in package templates.
    /// </summary>
    public string[] TemplateViewLocations { get; set; } =
    [
        "/Views/Emails/{0}.cshtml",
        "/App_Plugins/Merchello/Views/Emails/{0}.cshtml"
    ];

    /// <summary>
    /// Default from email address. Used when no FromExpression is specified
    /// or when the expression evaluates to empty.
    /// If null, falls back to Umbraco SMTP settings.
    /// </summary>
    public string? DefaultFromAddress { get; set; }

    /// <summary>
    /// Default from display name.
    /// </summary>
    public string? DefaultFromName { get; set; }

    /// <summary>
    /// Default Reply-To email address. Used when no ReplyToExpression is specified on an email configuration.
    /// </summary>
    public string? DefaultReplyToAddress { get; set; }

    /// <summary>
    /// Maximum number of retry attempts for failed email deliveries.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Delay in seconds between retry attempts.
    /// Array index corresponds to attempt number (0 = first retry, 1 = second retry, etc.).
    /// </summary>
    public int[] RetryDelaysSeconds { get; set; } = [60, 300, 900]; // 1min, 5min, 15min

    /// <summary>
    /// Number of days to retain delivery records before cleanup.
    /// </summary>
    public int DeliveryRetentionDays { get; set; } = 30;

    /// <summary>
    /// Theme settings for MJML email templates.
    /// </summary>
    public EmailThemeSettings Theme { get; set; } = new();

    /// <summary>
    /// Optional Umbraco Media Key overriding the store logo specifically for email headers.
    /// </summary>
    public Guid? HeaderLogoMediaKey { get; set; }

    /// <summary>
    /// Resolved URL of the email header logo override (falls back to Store.LogoUrl when null).
    /// </summary>
    public string? HeaderLogoUrl { get; set; }

    /// <summary>
    /// Optional hex color for the email header background (falls back to Theme.PrimaryColor when null).
    /// </summary>
    public string? HeaderBackgroundColor { get; set; }

    /// <summary>
    /// Maximum width in pixels for the email header logo (default 150).
    /// </summary>
    public int LogoMaxWidth { get; set; } = 150;

    /// <summary>
    /// Optional store-wide default footer message rendered in email footers.
    /// </summary>
    public string? DefaultFooterText { get; set; }

    /// <summary>
    /// Optional list of store social profile links rendered in email footers.
    /// </summary>
    public List<EmailSocialLink> SocialLinks { get; set; } = [];

    /// <summary>
    /// Maximum size in bytes for a single attachment. Default: 10 MB.
    /// Attachments exceeding this limit are logged and skipped.
    /// </summary>
    public long MaxAttachmentSizeBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Maximum combined size in bytes for all attachments on a single email. Default: 25 MB.
    /// Once this limit is reached, remaining attachments are logged and skipped.
    /// </summary>
    public long MaxTotalAttachmentSizeBytes { get; set; } = 25 * 1024 * 1024;

    /// <summary>
    /// Relative path from ContentRootPath for attachment temp file storage.
    /// Default: "App_Data/Email_Attachments/"
    /// </summary>
    public string AttachmentStoragePath { get; set; } = "App_Data/Email_Attachments";

    /// <summary>
    /// Hours to retain orphaned attachment files before cleanup.
    /// Default: 72 hours (3 days).
    /// </summary>
    public int AttachmentRetentionHours { get; set; } = 72;
}
