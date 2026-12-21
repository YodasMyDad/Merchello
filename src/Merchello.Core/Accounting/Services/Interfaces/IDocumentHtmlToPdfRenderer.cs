using Merchello.Core.Accounting.Models;
using PdfSharp.Pdf;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Renders sanitized HTML and editable template layouts directly into PDFsharp pages
/// with automatic multi-page flow and native structured block support.
/// </summary>
public interface IDocumentHtmlToPdfRenderer
{
    /// <summary>
    /// Appends one or more rendered pages for the supplied HTML/block content onto the target PDF document.
    /// </summary>
    void AppendHtmlPages(PdfDocument document, DocumentHtmlToPdfRequest request);

    /// <summary>
    /// Sanitizes HTML for safe print/preview output using a strict document allowlist.
    /// </summary>
    string SanitizePrintHtml(string? html);
}
