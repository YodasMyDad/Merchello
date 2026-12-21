using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class UpdateDocumentTemplateParameters
{
    public required Guid Id { get; init; }
    public required string Alias { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public DocumentTemplateType TemplateType { get; init; } = DocumentTemplateType.Print;
    public DocumentEntityType EntityType { get; init; } = DocumentEntityType.Order;
    public DocumentOutputFormat OutputFormat { get; init; } = DocumentOutputFormat.Pdf;
    public string? ViewPath { get; init; }
    public string? TemplateContent { get; init; }
    public DocumentTemplatePdfSettings? PdfSettings { get; init; }
    public bool IsDefault { get; init; }
    public bool IsEnabled { get; init; } = true;
    public int SortOrder { get; init; }
}
