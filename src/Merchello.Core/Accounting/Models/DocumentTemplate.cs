using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Configurable Backoffice print or export template (e.g., Invoice PDF, Packing Slip PDF, Pick List PDF, CSV/XML export).
/// </summary>
public class DocumentTemplate
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store scope (null = global/default store). Reserved for multi-store scoping.
    /// </summary>
    public Guid? StoreId { get; set; }

    public DocumentTemplateType TemplateType { get; set; } = DocumentTemplateType.Print;

    public DocumentEntityType EntityType { get; set; } = DocumentEntityType.Invoice;

    /// <summary>
    /// Unique template alias (e.g., "invoice-pdf", "packing-slip-pdf", "pick-list-pdf", "orders-csv").
    /// </summary>
    public string Alias { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Optional Razor view path under ~/Views/Merchello/Print/ or ~/Views/Merchello/Export/.
    /// </summary>
    public string? ViewPath { get; set; }

    /// <summary>
    /// Optional inline template content (e.g., custom CSV columns, XML/HTML template, or token layout).
    /// </summary>
    public string? TemplateContent { get; set; }

    /// <summary>
    /// Optional structured PDF branding, paper size, bank details, header/footer, and column visibility settings.
    /// </summary>
    public DocumentTemplatePdfSettings? PdfSettings { get; set; }

    public DocumentOutputFormat OutputFormat { get; set; } = DocumentOutputFormat.Pdf;

    public bool IsDefault { get; set; }

    public bool IsEnabled { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;
}
