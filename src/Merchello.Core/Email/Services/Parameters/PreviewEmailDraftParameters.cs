namespace Merchello.Core.Email.Services.Parameters;

/// <summary>
/// Parameters for previewing an unsaved draft email configuration.
/// </summary>
public class PreviewEmailDraftParameters
{
    public required string Topic { get; set; }
    public required string TemplatePath { get; set; }
    public required string ToExpression { get; set; }
    public required string SubjectExpression { get; set; }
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
