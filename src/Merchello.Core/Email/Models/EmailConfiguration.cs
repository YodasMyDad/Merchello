using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Email.Models;

/// <summary>
/// Represents an email configuration that maps a notification topic to an email template.
/// Users create these in the backoffice Email Builder to automate email sending.
/// </summary>
public class EmailConfiguration
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Display name for this email configuration.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The notification topic that triggers this email (e.g., "order.created").
    /// </summary>
    public string Topic { get; set; } = string.Empty;

    /// <summary>
    /// Whether this email configuration is active.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Relative path to the Razor template file (e.g., "OrderConfirmation.cshtml").
    /// </summary>
    public string TemplatePath { get; set; } = string.Empty;

    /// <summary>
    /// Expression for the To field. Supports {{token}} syntax (e.g., "{{order.customerEmail}}").
    /// Can be a fixed email or dynamic expression.
    /// </summary>
    public string ToExpression { get; set; } = string.Empty;

    /// <summary>
    /// Expression for CC recipients. Supports {{token}} syntax.
    /// </summary>
    public string? CcExpression { get; set; }

    /// <summary>
    /// Expression for BCC recipients. Supports {{token}} syntax.
    /// </summary>
    public string? BccExpression { get; set; }

    /// <summary>
    /// Expression for the From field. Supports {{token}} syntax or fixed email.
    /// If null/empty, uses default from settings.
    /// </summary>
    public string? FromExpression { get; set; }

    /// <summary>
    /// Expression for the Reply-To header. Supports {{token}} syntax or fixed email.
    /// If null/empty, uses default reply-to settings.
    /// </summary>
    public string? ReplyToExpression { get; set; }

    /// <summary>
    /// Expression for the email subject. Supports {{token}} syntax
    /// (e.g., "Order #{{order.orderNumber}} Confirmed").
    /// </summary>
    public string SubjectExpression { get; set; } = string.Empty;

    /// <summary>
    /// Optional description for this email configuration.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// When this configuration was created.
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this configuration was last modified.
    /// </summary>
    public DateTime DateModified { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Total number of emails successfully sent with this configuration.
    /// </summary>
    public int TotalSent { get; set; }

    /// <summary>
    /// Total number of emails that failed to send.
    /// </summary>
    public int TotalFailed { get; set; }

    /// <summary>
    /// When an email was last successfully sent with this configuration.
    /// </summary>
    public DateTime? LastSentUtc { get; set; }

    /// <summary>
    /// Additional configuration data.
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    /// <summary>
    /// Attachment aliases enabled for this configuration.
    /// e.g., ["invoice-saved-pdf", "order-line-items-csv"]
    /// </summary>
    public List<string> AttachmentAliases { get; set; } = [];

    /// <summary>
    /// When true, renders the merchant-edited custom copy (Heading, Body, CTA, Footer) via the
    /// built-in responsive MJML theme instead of rendering the Razor .cshtml file directly.
    /// Defaults to false so existing templates and host /Views/Emails/*.cshtml overrides remain unchanged.
    /// </summary>
    public bool UseCustomCopy { get; set; }

    /// <summary>
    /// Editable heading expression shown at the top of the email body. Supports {{token}} syntax.
    /// </summary>
    public string? HeadingExpression { get; set; }

    /// <summary>
    /// Editable rich-text / HTML body content. Supports {{token}} syntax and is strictly sanitized server-side.
    /// </summary>
    public string? BodyContent { get; set; }

    /// <summary>
    /// Optional CTA button label expression. Supports {{token}} syntax.
    /// </summary>
    public string? CtaLabelExpression { get; set; }

    /// <summary>
    /// Optional CTA button destination URL expression (must resolve to http://, https://, or a safe store-relative path).
    /// </summary>
    public string? CtaUrlExpression { get; set; }

    /// <summary>
    /// Optional per-email footer copy expression rendered above the branded store footer. Supports {{token}} syntax.
    /// </summary>
    public string? FooterCopyExpression { get; set; }

    /// <summary>
    /// When UseCustomCopy is enabled, automatically appends structured topic details (e.g., Order Summary,
    /// Shipment tracking, Abandoned Cart items, or Return summary) when available on the notification.
    /// </summary>
    public bool IncludeOrderSummary { get; set; } = true;
}
