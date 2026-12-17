using Merchello.Core.Shared.Services.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Input model for rendering sanitized HTML / editable block templates into a PDF document.
/// </summary>
public sealed class DocumentHtmlToPdfRequest
{
    public required string DocumentTitle { get; init; }
    public required string HeaderTitle { get; init; }
    public required string CompanyName { get; init; }
    public string? CompanyAddress { get; init; }
    public PdfHeaderBranding? HeaderBranding { get; init; }
    public string? CustomHeaderText { get; init; }
    public string? FooterNotes { get; init; }
    public PdfPageSize PaperSize { get; init; } = PdfPageSize.A4;
    public string? AccentColorHex { get; init; }
    public required string HtmlContent { get; init; }

    /// <summary>
    /// Optional per-render cryptographic sentinel prefix used to identify template-authored native block markers
    /// (preventing second-order <c>{{block:...}}</c> injection via shopper-controlled token values).
    /// When null/empty, falls back to matching raw <c>{{block:...}}</c> placeholders.
    /// </summary>
    public string? BlockPlaceholderTokenPrefix { get; init; }

    /// <summary>
    /// Optional callback invoked when a structured native block placeholder (e.g., "orderMeta", "addresses",
    /// "lineItems", "totals", "bankDetails") is encountered. Returns the updated page, graphics, and Y position.
    /// </summary>
    public Func<string, PdfDocument, PdfPage, XGraphics, double, (PdfPage Page, XGraphics Graphics, double NextY)>? RenderNativeBlock { get; init; }
}
