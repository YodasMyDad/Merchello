using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Email.Dtos;

/// <summary>
/// DTO for creating a new email configuration.
/// </summary>
public class CreateEmailConfigurationDto
{
    public required string Name { get; set; }
    public required string Topic { get; set; }

    [MaxLength(500)]
    public string TemplatePath { get; set; } = string.Empty;

    public required string ToExpression { get; set; }
    public required string SubjectExpression { get; set; }
    public bool Enabled { get; set; } = true;
    public string? CcExpression { get; set; }
    public string? BccExpression { get; set; }
    public string? FromExpression { get; set; }
    public string? ReplyToExpression { get; set; }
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
