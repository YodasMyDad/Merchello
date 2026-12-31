using Merchello.Core.Accounting.Models;

namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncDocumentTemplateDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string TemplateType { get; set; } = "Print";
    public string EntityType { get; set; } = "Invoice";
    public string OutputFormat { get; set; } = "Pdf";
    public string? ViewPath { get; set; }
    public string? TemplateContent { get; set; }
    public DocumentTemplatePdfSettings? PdfSettings { get; set; }
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
}
