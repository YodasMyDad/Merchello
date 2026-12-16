namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Starter editable copy suggested for an email topic in the Backoffice no-code email customizer.
/// </summary>
public class EmailStarterCopyDto
{
    public string Topic { get; set; } = string.Empty;
    public string HeadingExpression { get; set; } = string.Empty;
    public string BodyContent { get; set; } = string.Empty;
    public string? CtaLabelExpression { get; set; }
    public string? CtaUrlExpression { get; set; }
    public string? FooterCopyExpression { get; set; }
    public bool IncludeOrderSummary { get; set; } = true;
}
