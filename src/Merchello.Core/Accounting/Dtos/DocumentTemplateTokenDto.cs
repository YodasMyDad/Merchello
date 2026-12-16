namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Describes a token or structured block placeholder available inside editable document templates.
/// </summary>
public class DocumentTemplateTokenDto
{
    public string Token { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsBlock { get; set; }
}
