namespace Merchello.Core.Email.Dtos;

/// <summary>
/// DTO for previewing an unsaved draft email configuration in Backoffice.
/// </summary>
public class PreviewEmailDraftDto
{
    public required string Topic { get; set; }
    public string TemplatePath { get; set; } = string.Empty;
    public string ToExpression { get; set; } = string.Empty;
    public string SubjectExpression { get; set; } = string.Empty;
    public string? CcExpression { get; set; }
    public string? BccExpression { get; set; }
    public string? FromExpression { get; set; }
    public string? ReplyToExpression { get; set; }
    public List<string>? AttachmentAliases { get; set; }
    public bool UseCustomCopy { get; set; }
    public string? HeadingExpression { get; set; }
    public string? BodyContent { get; set; }
    public string? CtaLabelExpression { get; set; }
    public string? CtaUrlExpression { get; set; }
    public string? FooterCopyExpression { get; set; }
    public bool IncludeOrderSummary { get; set; } = true;
}
