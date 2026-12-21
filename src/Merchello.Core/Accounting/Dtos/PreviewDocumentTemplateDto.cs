using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Draft payload for previewing a document template in Backoffice using sample order/invoice data.
/// </summary>
public class PreviewDocumentTemplateDto
{
    public string? Alias { get; set; }
    public string? Name { get; set; }
    public DocumentTemplateType TemplateType { get; set; } = DocumentTemplateType.Print;
    public DocumentEntityType EntityType { get; set; } = DocumentEntityType.Invoice;
    public DocumentOutputFormat OutputFormat { get; set; } = DocumentOutputFormat.Pdf;
    public string? ViewPath { get; set; }
    public string? TemplateContent { get; set; }
    public DocumentTemplatePdfSettingsDto? PdfSettings { get; set; }
    public bool HidePrices { get; set; }
}
