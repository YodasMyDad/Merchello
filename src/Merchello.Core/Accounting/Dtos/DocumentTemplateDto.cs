using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO representing a print or export document template.
/// </summary>
public class DocumentTemplateDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DocumentTemplateType TemplateType { get; set; }
    public DocumentEntityType EntityType { get; set; }
    public DocumentOutputFormat OutputFormat { get; set; }
    public string? ViewPath { get; set; }
    public string? TemplateContent { get; set; }
    public DocumentTemplatePdfSettingsDto? PdfSettings { get; set; }
    public bool IsBuiltIn { get; set; }
    public bool IsCustomized { get; set; }
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; }
    public int SortOrder { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
