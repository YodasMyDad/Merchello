using Merchello.Core.Shared.Services.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Merchello.Core.Shared.Services.Interfaces;

/// <summary>
/// Service for generating PDF documents. Provides common utilities for creating
/// professional documents like statements, invoices, packing slips, and reports.
/// </summary>
public interface IPdfService
{
    /// <summary>
    /// Creates a new PDF document with standard page setup.
    /// </summary>
    /// <param name="title">Document title for metadata.</param>
    /// <param name="pageSize">Page size (defaults to A4).</param>
    /// <returns>A new PdfDocument instance.</returns>
    PdfDocument CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4);

    /// <summary>
    /// Adds a new page to the document and returns a graphics context for drawing.
    /// </summary>
    /// <param name="document">The PDF document.</param>
    /// <returns>Graphics context for the new page.</returns>
    (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document);

    /// <summary>
    /// Adds a new page with an explicit paper size to the document.
    /// </summary>
    (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document, PdfPageSize pageSize) =>
        AddPage(document);

    /// <summary>
    /// Draws a standard document header with company branding.
    /// </summary>
    /// <param name="graphics">Graphics context.</param>
    /// <param name="page">The page being drawn on.</param>
    /// <param name="title">Document title (e.g., "Customer Statement").</param>
    /// <param name="companyName">Company name.</param>
    /// <param name="companyAddress">Optional multi-line company address.</param>
    /// <returns>The Y position after the header for continued drawing.</returns>
    double DrawHeader(XGraphics graphics, PdfPage page, string title, string companyName, string? companyAddress = null);

    /// <summary>
    /// Draws a branded document header with optional store logo, VAT/tax registration number, and status stamp.
    /// </summary>
    double DrawHeader(
        XGraphics graphics,
        PdfPage page,
        string title,
        string companyName,
        string? companyAddress,
        PdfHeaderBranding? branding) =>
        DrawHeader(graphics, page, title, companyName, companyAddress);

    /// <summary>
    /// Draws a standard document footer with page numbers.
    /// </summary>
    /// <param name="graphics">Graphics context.</param>
    /// <param name="page">The page being drawn on.</param>
    /// <param name="pageNumber">Current page number.</param>
    /// <param name="totalPages">Total number of pages.</param>
    /// <param name="generatedDate">Date the document was generated.</param>
    void DrawFooter(XGraphics graphics, PdfPage page, int pageNumber, int totalPages, DateTime generatedDate);

    /// <summary>
    /// Draws a document footer with optional wrapped merchant footer notes above the page-number bar.
    /// </summary>
    void DrawFooter(
        XGraphics graphics,
        PdfPage page,
        int pageNumber,
        int totalPages,
        DateTime generatedDate,
        string? footerNotes) =>
        DrawFooter(graphics, page, pageNumber, totalPages, generatedDate);

    /// <summary>
    /// Measures the reserved vertical height (in points) required at the bottom of a page for the footer
    /// and optional wrapped merchant footer notes, including breathing room above the divider.
    /// </summary>
    double MeasureFooterHeight(XGraphics graphics, PdfPage page, string? footerNotes = null) =>
        Margins.Bottom + 10.0;

    /// <summary>
    /// Draws a simple table with headers and rows.
    /// </summary>
    /// <param name="graphics">Graphics context.</param>
    /// <param name="startY">Starting Y position.</param>
    /// <param name="columns">Column definitions (header text, width, alignment).</param>
    /// <param name="rows">Data rows (array of cell values).</param>
    /// <param name="leftMargin">Left margin for the table.</param>
    /// <returns>The Y position after the table.</returns>
    double DrawTable(
        XGraphics graphics,
        double startY,
        IReadOnlyList<PdfTableColumn> columns,
        IReadOnlyList<string[]> rows,
        double leftMargin = 40);

    /// <summary>
    /// Draws a table with an optional hex brand accent color for the header band.
    /// </summary>
    double DrawTable(
        XGraphics graphics,
        double startY,
        IReadOnlyList<PdfTableColumn> columns,
        IReadOnlyList<string[]> rows,
        double leftMargin,
        string? accentColorHex) =>
        DrawTable(graphics, startY, columns, rows, leftMargin);

    /// <summary>
    /// Draws a table that automatically paginates onto continuation pages before colliding with the reserved footer area,
    /// repeating the table header on each continuation page.
    /// </summary>
    (PdfPage Page, XGraphics Graphics, double NextY) DrawPaginatedTable(
        PdfDocument document,
        PdfPage page,
        XGraphics graphics,
        double startY,
        IReadOnlyList<PdfTableColumn> columns,
        IReadOnlyList<string[]> rows,
        double leftMargin,
        string? accentColorHex,
        double footerReservedHeight,
        Func<PdfPage, XGraphics, double> drawContinuationHeader,
        Action<PdfPage>? onPageAdded = null)
    {
        var nextY = DrawTable(graphics, startY, columns, rows, leftMargin, accentColorHex);
        return (page, graphics, nextY);
    }

    /// <summary>
    /// Measures the height (in points) required to render wrapped multi-line text within <paramref name="maxWidth"/>.
    /// </summary>
    double MeasureWrappedTextHeight(
        XGraphics graphics,
        string text,
        double maxWidth,
        XFont? font = null,
        double lineHeight = 14.0) => lineHeight;

    /// <summary>
    /// Draws word-wrapped multi-line text within <paramref name="maxWidth"/> and returns the Y position below the text.
    /// </summary>
    double DrawWrappedText(
        XGraphics graphics,
        string text,
        double x,
        double startY,
        double maxWidth,
        XFont? font = null,
        XBrush? brush = null,
        double lineHeight = 14.0)
    {
        DrawText(graphics, text, x, startY, font, brush);
        return startY + lineHeight;
    }

    /// <summary>
    /// Draws text at the specified position.
    /// </summary>
    /// <param name="graphics">Graphics context.</param>
    /// <param name="text">Text to draw.</param>
    /// <param name="x">X position.</param>
    /// <param name="y">Y position.</param>
    /// <param name="font">Font to use (defaults to standard body font).</param>
    /// <param name="brush">Brush for text color (defaults to black).</param>
    void DrawText(XGraphics graphics, string text, double x, double y, XFont? font = null, XBrush? brush = null);

    /// <summary>
    /// Draws a horizontal line.
    /// </summary>
    /// <param name="graphics">Graphics context.</param>
    /// <param name="y">Y position of the line.</param>
    /// <param name="leftMargin">Left margin.</param>
    /// <param name="rightMargin">Right margin.</param>
    /// <param name="page">The page for calculating width.</param>
    /// <param name="thickness">Line thickness (defaults to 0.5).</param>
    void DrawLine(XGraphics graphics, double y, double leftMargin, double rightMargin, PdfPage page, double thickness = 0.5);

    /// <summary>
    /// Saves the document to a byte array.
    /// </summary>
    /// <param name="document">The PDF document.</param>
    /// <returns>PDF file as bytes.</returns>
    byte[] SaveToBytes(PdfDocument document);

    /// <summary>
    /// Gets the standard fonts used in documents.
    /// </summary>
    PdfFonts Fonts { get; }

    /// <summary>
    /// Gets the standard margins used in documents.
    /// </summary>
    PdfMargins Margins { get; }
}
