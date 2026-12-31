using Merchello.Core.Email.Models;

namespace Merchello.Core.Email.Services.Parameters;

/// <summary>
/// Parameters for updating an email configuration.
/// </summary>
public class UpdateEmailConfigurationParameters
{
    /// <summary>
    /// Looks at the record as it is inside the save, while the write lock is held. A text stops the save with that error.
    /// </summary>
    internal Func<EmailConfiguration, string?>? CheckBeforeSave { get; set; }

    /// <summary>
    /// The ID of the email configuration to update.
    /// </summary>
    public required Guid Id { get; set; }

    /// <summary>
    /// Display name for this email configuration.
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// The notification topic that triggers this email (e.g., "order.created").
    /// </summary>
    public required string Topic { get; set; }

    /// <summary>
    /// Relative path to the Razor template file.
    /// Optional when <see cref="UseCustomCopy"/> is enabled.
    /// </summary>
    public string TemplatePath { get; set; } = string.Empty;

    /// <summary>
    /// Expression for the To field. Supports {{token}} syntax.
    /// </summary>
    public required string ToExpression { get; set; }

    /// <summary>
    /// Expression for the email subject. Supports {{token}} syntax.
    /// </summary>
    public required string SubjectExpression { get; set; }

    /// <summary>
    /// Whether this email configuration is active.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Expression for CC recipients. Supports {{token}} syntax.
    /// </summary>
    public string? CcExpression { get; set; }

    /// <summary>
    /// Expression for BCC recipients. Supports {{token}} syntax.
    /// </summary>
    public string? BccExpression { get; set; }

    /// <summary>
    /// Expression for the From field. Supports {{token}} syntax.
    /// </summary>
    public string? FromExpression { get; set; }

    /// <summary>
    /// Expression for the Reply-To header. Supports {{token}} syntax.
    /// </summary>
    public string? ReplyToExpression { get; set; }

    /// <summary>
    /// Optional description for this email configuration.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Attachment aliases to enable for this configuration.
    /// </summary>
    public List<string>? AttachmentAliases { get; set; }

    public bool UseCustomCopy { get; set; }
    public string? HeadingExpression { get; set; }
    public string? BodyContent { get; set; }
    public string? CtaLabelExpression { get; set; }
    public string? CtaUrlExpression { get; set; }
    public string? FooterCopyExpression { get; set; }
    public bool IncludeOrderSummary { get; set; } = true;
}
