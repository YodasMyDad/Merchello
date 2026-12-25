namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncEmailTemplateDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string TemplatePath { get; set; } = string.Empty;
    public string ToExpression { get; set; } = string.Empty;
    public string? CcExpression { get; set; }
    public string? BccExpression { get; set; }
    public string? FromExpression { get; set; }
    public string? ReplyToExpression { get; set; }
    public string SubjectExpression { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool UseCustomCopy { get; set; }
    public string? HeadingExpression { get; set; }
    public string? BodyContent { get; set; }
    public string? CtaLabelExpression { get; set; }
    public string? CtaUrlExpression { get; set; }
    public string? FooterCopyExpression { get; set; }
    public bool IncludeOrderSummary { get; set; } = true;

    /// <summary>
    /// Aliases of the files that are attached to the email. An empty list means none. A file without the list (Merchello
    /// 2.14.2 or older) leaves the target alone.
    /// </summary>
    public List<string>? AttachmentAliases { get; set; }
}
