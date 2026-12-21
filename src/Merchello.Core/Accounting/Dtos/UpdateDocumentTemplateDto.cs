using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO for updating a custom print or export document template.
/// </summary>
public class UpdateDocumentTemplateDto
{
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DocumentTemplateType TemplateType { get; set; } = DocumentTemplateType.Print;
    public DocumentEntityType EntityType { get; set; } = DocumentEntityType.Order;
    public DocumentOutputFormat OutputFormat { get; set; } = DocumentOutputFormat.Pdf;
    public string? ViewPath { get; set; }
    public string? TemplateContent { get; set; }
    public DocumentTemplatePdfSettingsDto? PdfSettings { get; set; }
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
}
