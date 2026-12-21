using System.Globalization;
using System.Runtime.CompilerServices;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.Extensions.Logging;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Merchello.Core.Shared.Services;

/// <summary>
/// Service for generating PDF documents using PDFsharp.
/// Provides reusable utilities for creating professional documents.
/// </summary>
public class PdfService(ILogger<PdfService>? logger = null) : IPdfService
{
    // Liberation Sans is metrically compatible with Arial and embedded in the assembly
    private const string FontFamily = "Liberation Sans";
    private const int MaxFooterNoteLines = 6;
    private const double FooterNoteLineHeight = 11.0;

    private static readonly ConditionalWeakTable<PdfDocument, StrongBox<PdfPageSize>> DocumentPageSizes = new();

    static PdfService()
    {
        if (GlobalFontSettings.FontResolver is null)
        {
            // Use embedded fonts for cross-platform compatibility (Windows, macOS, Linux, Docker)
            GlobalFontSettings.FontResolver = new EmbeddedFontResolver();
        }
    }

    public PdfFonts Fonts { get; } = new()
    {
        Title = new XFont(FontFamily, 18, XFontStyleEx.Bold),
        Subtitle = new XFont(FontFamily, 14, XFontStyleEx.Bold),
        Body = new XFont(FontFamily, 10, XFontStyleEx.Regular),
        BodyBold = new XFont(FontFamily, 10, XFontStyleEx.Bold),
        Small = new XFont(FontFamily, 8, XFontStyleEx.Regular),
        TableHeader = new XFont(FontFamily, 9, XFontStyleEx.Bold),
        TableBody = new XFont(FontFamily, 9, XFontStyleEx.Regular)
    };

    public PdfMargins Margins { get; } = new(Left: 40, Right: 40, Top: 40, Bottom: 40);

    public PdfDocument CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4)
    {
        var document = new PdfDocument();
        document.Info.Title = title;
        document.Info.Author = "Merchello";
        document.Info.Creator = "Merchello PDF Service";
        DocumentPageSizes.AddOrUpdate(document, new StrongBox<PdfPageSize>(pageSize));
        return document;
    }

    public (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document)
    {
        var pageSize = DocumentPageSizes.TryGetValue(document, out var box) ? box.Value : PdfPageSize.A4;
        return AddPage(document, pageSize);
    }

    public (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document, PdfPageSize pageSize)
    {
        var page = document.AddPage();
        page.Size = pageSize switch
        {
            PdfPageSize.Letter => PdfSharp.PageSize.Letter,
            PdfPageSize.Legal => PdfSharp.PageSize.Legal,
            _ => PdfSharp.PageSize.A4
        };
        var graphics = XGraphics.FromPdfPage(page);
        return (page, graphics);
    }

    public double DrawHeader(
        XGraphics graphics,
        PdfPage page,
        string title,
        string companyName,
        string? companyAddress = null) =>
        DrawHeader(graphics, page, title, companyName, companyAddress, branding: null);

    public double DrawHeader(
        XGraphics graphics,
        PdfPage page,
        string title,
        string companyName,
        string? companyAddress,
        PdfHeaderBranding? branding)
    {
        var contentWidth = Math.Max(120.0, page.Width.Point - Margins.Left - Margins.Right);
        const double columnGap = 16.0;
        var leftMaxWidth = Math.Floor((contentWidth - columnGap) * 0.56);
        var rightMaxWidth = Math.Max(80.0, contentWidth - leftMaxWidth - columnGap);

        var rightY = Margins.Top;

        // Company name (top right, wrapped to right column width)
        var companyNameLines = WrapTextToWidth(companyName ?? string.Empty, rightMaxWidth, Fonts.Subtitle, graphics)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        if (companyNameLines.Count == 0 && !string.IsNullOrWhiteSpace(companyName))
        {
            companyNameLines.Add(companyName.Trim());
        }

        foreach (var nameLine in companyNameLines)
        {
            var lineWidth = graphics.MeasureString(nameLine, Fonts.Subtitle).Width;
            graphics.DrawString(
                nameLine,
                Fonts.Subtitle,
                XBrushes.Black,
                page.Width.Point - Margins.Right - lineWidth,
                rightY);
            rightY += 16;
        }

        // Company address (if provided, wrapped to right column width)
        if (!string.IsNullOrWhiteSpace(companyAddress))
        {
            rightY += 2;
            var addressLines = companyAddress.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in addressLines)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0) continue;
                foreach (var wrapped in WrapTextToWidth(trimmed, rightMaxWidth, Fonts.Small, graphics))
                {
                    if (string.IsNullOrWhiteSpace(wrapped)) continue;
                    var lineWidth = graphics.MeasureString(wrapped, Fonts.Small).Width;
                    graphics.DrawString(
                        wrapped,
                        Fonts.Small,
                        XBrushes.DarkGray,
                        page.Width.Point - Margins.Right - lineWidth,
                        rightY);
                    rightY += 12;
                }
            }
        }

        // Optional VAT / Tax registration number (right aligned under address, wrapped to right column width)
        if (!string.IsNullOrWhiteSpace(branding?.TaxRegistrationNumber))
        {
            if (string.IsNullOrWhiteSpace(companyAddress))
            {
                rightY += 2;
            }

            var taxText = $"VAT / Tax Reg: {branding.TaxRegistrationNumber.Trim()}";
            foreach (var wrapped in WrapTextToWidth(taxText, rightMaxWidth, Fonts.Small, graphics))
            {
                if (string.IsNullOrWhiteSpace(wrapped)) continue;
                var taxWidth = graphics.MeasureString(wrapped, Fonts.Small).Width;
                graphics.DrawString(
                    wrapped,
                    Fonts.Small,
                    XBrushes.DimGray,
                    page.Width.Point - Margins.Right - taxWidth,
                    rightY);
                rightY += 12;
            }
        }

        // Left column: optional store logo + wrapped document title + optional status stamp
        var leftY = Margins.Top;
        var drewLogo = false;
        if (branding?.LogoBytes is { Length: > 0 })
        {
            drewLogo = TryDrawLogo(
                graphics,
                branding.LogoBytes,
                Margins.Left,
                leftY - 12,
                maxWidth: Math.Min(140.0, leftMaxWidth),
                maxHeight: 40.0,
                out var drawnHeight);
            if (drewLogo)
            {
                leftY = (leftY - 12) + drawnHeight + 20;
            }
        }

        var titleLines = WrapTextToWidth(title ?? string.Empty, leftMaxWidth, Fonts.Title, graphics)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        var titleBottomBaselineY = leftY;
        if (titleLines.Count == 0)
        {
            graphics.DrawString(title ?? string.Empty, Fonts.Title, XBrushes.Black, Margins.Left, leftY);
        }
        else
        {
            for (var i = 0; i < titleLines.Count; i++)
            {
                graphics.DrawString(titleLines[i], Fonts.Title, XBrushes.Black, Margins.Left, titleBottomBaselineY);
                if (i < titleLines.Count - 1)
                {
                    titleBottomBaselineY += 20;
                }
            }
        }

        var leftBottomY = drewLogo
            ? titleBottomBaselineY + 10
            : Math.Max(titleBottomBaselineY + 10, Margins.Top + 30);

        if (branding?.StatusStamp is { } stamp && !string.IsNullOrWhiteSpace(stamp.Label))
        {
            var stampY = titleBottomBaselineY + 10;
            leftBottomY = DrawStatusStamp(graphics, stamp, Margins.Left, stampY) + 4;
        }

        // Ensure we return a position below both columns
        var y = Math.Max(rightY, leftBottomY);

        // Draw a line under the header
        y += 10;
        DrawLine(graphics, y, Margins.Left, Margins.Right, page);
        y += 15;

        return y;
    }

    public double MeasureFooterHeight(XGraphics graphics, PdfPage page, string? footerNotes = null)
    {
        var wrappedLines = PrepareFooterNoteLines(graphics, page, footerNotes);
        if (wrappedLines.Count == 0)
        {
            return Margins.Bottom + 10.0;
        }

        var notesBlockHeight = wrappedLines.Count * FooterNoteLineHeight;
        return Margins.Bottom + notesBlockHeight + 14.0;
    }

    public void DrawFooter(
        XGraphics graphics,
        PdfPage page,
        int pageNumber,
        int totalPages,
        DateTime generatedDate) =>
        DrawFooter(graphics, page, pageNumber, totalPages, generatedDate, footerNotes: null);

    public void DrawFooter(
        XGraphics graphics,
        PdfPage page,
        int pageNumber,
        int totalPages,
        DateTime generatedDate,
        string? footerNotes)
    {
        var footerY = page.Height.Point - Margins.Bottom + 10;

        var wrappedLines = PrepareFooterNoteLines(graphics, page, footerNotes);
        if (wrappedLines.Count > 0)
        {
            var notesBlockHeight = wrappedLines.Count * FooterNoteLineHeight;
            var dividerY = footerY - notesBlockHeight - 12;

            DrawLine(graphics, dividerY, Margins.Left, Margins.Right, page, thickness: 0.4);

            var noteY = dividerY + 11;
            foreach (var line in wrappedLines)
            {
                graphics.DrawString(line, Fonts.Small, XBrushes.DimGray, Margins.Left, noteY);
                noteY += FooterNoteLineHeight;
            }
        }

        // Page number (center)
        var pageText = $"Page {pageNumber} of {totalPages}";
        var pageTextWidth = graphics.MeasureString(pageText, Fonts.Small).Width;
        graphics.DrawString(
            pageText,
            Fonts.Small,
            XBrushes.Gray,
            (page.Width.Point - pageTextWidth) / 2,
            footerY);

        // Generated date (right)
        var dateText = $"Generated: {generatedDate:dd MMM yyyy HH:mm}";
        var dateTextWidth = graphics.MeasureString(dateText, Fonts.Small).Width;
        graphics.DrawString(
            dateText,
            Fonts.Small,
            XBrushes.Gray,
            page.Width.Point - Margins.Right - dateTextWidth,
            footerY);
    }

    private List<string> PrepareFooterNoteLines(XGraphics graphics, PdfPage page, string? footerNotes)
    {
        if (string.IsNullOrWhiteSpace(footerNotes))
        {
            return [];
        }

        var maxNotesWidth = Math.Max(100.0, page.Width.Point - Margins.Left - Margins.Right);
        var allLines = WrapTextToWidth(footerNotes.Trim(), maxNotesWidth, Fonts.Small, graphics)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (allLines.Count <= MaxFooterNoteLines)
        {
            return allLines;
        }

        var visibleLines = allLines.Take(MaxFooterNoteLines).ToList();
        visibleLines[^1] = AppendEllipsisToFit(visibleLines[^1], maxNotesWidth, Fonts.Small, graphics);
        return visibleLines;
    }

    private static string AppendEllipsisToFit(string line, double maxWidth, XFont font, XGraphics graphics)
    {
        const string ellipsis = "\u2026";
        var candidate = line.TrimEnd();
        if (candidate.EndsWith(ellipsis, StringComparison.Ordinal))
        {
            return candidate;
        }

        while (candidate.Length > 0 && graphics.MeasureString(candidate + ellipsis, font).Width > maxWidth)
        {
            candidate = candidate[..^1].TrimEnd();
        }

        return candidate + ellipsis;
    }

    public double DrawTable(
        XGraphics graphics,
        double startY,
        IReadOnlyList<PdfTableColumn> columns,
        IReadOnlyList<string[]> rows,
        double leftMargin = 40) =>
        DrawTable(graphics, startY, columns, rows, leftMargin, accentColorHex: null);

    public double DrawTable(
        XGraphics graphics,
        double startY,
        IReadOnlyList<PdfTableColumn> columns,
        IReadOnlyList<string[]> rows,
        double leftMargin,
        string? accentColorHex)
    {
        if (columns.Count == 0)
        {
            return startY;
        }

        var y = startY;
        var minRowHeight = 18.0;
        var headerHeight = 22.0;
        var cellPadding = 4.0;
        var lineHeight = Math.Max(11.0, graphics.MeasureString("Ag", Fonts.TableBody).Height);

        // Draw header background (subtle accent tint + crisp accent bottom rule when accentColorHex is configured)
        var totalWidth = columns.Sum(c => c.Width);
        var hasAccent = TryParseHexColor(accentColorHex, out var accentColor);
        var headerFill = hasAccent
            ? BlendWithWhite(accentColor, 0.88)
            : XColor.FromGrayScale(0.9);
        graphics.DrawRectangle(
            new XSolidBrush(headerFill),
            leftMargin,
            y,
            totalWidth,
            headerHeight);

        // Draw header text
        var x = leftMargin;
        foreach (var column in columns)
        {
            var headerX = GetAlignedX(x, column.Width, column.Header, Fonts.TableHeader, column.Alignment, graphics, cellPadding);
            graphics.DrawString(column.Header, Fonts.TableHeader, XBrushes.Black, headerX, y + 15);
            x += column.Width;
        }

        if (hasAccent)
        {
            graphics.DrawLine(new XPen(accentColor, 1.0), leftMargin, y + headerHeight, leftMargin + totalWidth, y + headerHeight);
        }

        y += headerHeight;

        // Draw rows
        var alternateRow = false;
        foreach (var row in rows)
        {
            var wrappedCells = new List<IReadOnlyList<string>>(columns.Count);
            var maxLineCount = 1;

            for (var i = 0; i < columns.Count; i++)
            {
                var cellValue = i < row.Length ? row[i] ?? "" : "";
                var maxCellTextWidth = Math.Max(1.0, columns[i].Width - (cellPadding * 2));
                var wrappedLines = WrapTextToWidth(cellValue, maxCellTextWidth, Fonts.TableBody, graphics);
                wrappedCells.Add(wrappedLines);
                maxLineCount = Math.Max(maxLineCount, wrappedLines.Count);
            }

            var rowHeight = Math.Max(minRowHeight, (maxLineCount * lineHeight) + (cellPadding * 2));

            // Alternate row background
            if (alternateRow)
            {
                graphics.DrawRectangle(
                    new XSolidBrush(XColor.FromGrayScale(0.97)),
                    leftMargin,
                    y,
                    totalWidth,
                    rowHeight);
            }

            x = leftMargin;
            for (var i = 0; i < columns.Count; i++)
            {
                var column = columns[i];
                var wrappedLines = wrappedCells[i];
                var lineY = y + cellPadding + lineHeight - 1;

                foreach (var line in wrappedLines)
                {
                    var cellX = GetAlignedX(x, column.Width, line, Fonts.TableBody, column.Alignment, graphics, cellPadding);
                    graphics.DrawString(line, Fonts.TableBody, XBrushes.Black, cellX, lineY);
                    lineY += lineHeight;
                }

                x += column.Width;
            }

            y += rowHeight;
            alternateRow = !alternateRow;
        }

        // Draw bottom border
        graphics.DrawLine(new XPen(XColors.LightGray, 0.5), leftMargin, y, leftMargin + totalWidth, y);

        return y + 10;
    }

    public (PdfPage Page, XGraphics Graphics, double NextY) DrawPaginatedTable(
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
        if (columns.Count == 0)
        {
            return (page, graphics, startY);
        }

        var currentPage = page;
        var currentGraphics = graphics;
        var y = startY;
        const double minRowHeight = 18.0;
        const double headerHeight = 22.0;
        const double cellPadding = 4.0;
        var lineHeight = Math.Max(11.0, currentGraphics.MeasureString("Ag", Fonts.TableBody).Height);
        var totalWidth = columns.Sum(c => c.Width);

        var preparedRows = new List<(List<IReadOnlyList<string>> WrappedCells, double RowHeight)>(rows.Count);
        foreach (var row in rows)
        {
            var wrappedCells = new List<IReadOnlyList<string>>(columns.Count);
            var maxLineCount = 1;
            for (var i = 0; i < columns.Count; i++)
            {
                var cellValue = i < row.Length ? row[i] ?? "" : "";
                var maxCellTextWidth = Math.Max(1.0, columns[i].Width - (cellPadding * 2));
                var wrappedLines = WrapTextToWidth(cellValue, maxCellTextWidth, Fonts.TableBody, currentGraphics);
                wrappedCells.Add(wrappedLines);
                maxLineCount = Math.Max(maxLineCount, wrappedLines.Count);
            }

            var rowHeight = Math.Max(minRowHeight, (maxLineCount * lineHeight) + (cellPadding * 2));
            preparedRows.Add((wrappedCells, rowHeight));
        }

        double GetMaxContentY(PdfPage p) => p.Height.Point - footerReservedHeight;

        void AdvancePage()
        {
            var previousWidth = currentPage.Width;
            var previousHeight = currentPage.Height;
            currentGraphics.Dispose();
            var nextPage = document.AddPage();
            nextPage.Width = previousWidth;
            nextPage.Height = previousHeight;
            currentPage = nextPage;
            currentGraphics = XGraphics.FromPdfPage(currentPage);
            onPageAdded?.Invoke(currentPage);
            y = drawContinuationHeader(currentPage, currentGraphics);
        }

        void DrawHeaderBand()
        {
            var hasAccent = TryParseHexColor(accentColorHex, out var accentColor);
            var headerFill = hasAccent
                ? BlendWithWhite(accentColor, 0.88)
                : XColor.FromGrayScale(0.9);
            currentGraphics.DrawRectangle(
                new XSolidBrush(headerFill),
                leftMargin,
                y,
                totalWidth,
                headerHeight);

            var x = leftMargin;
            foreach (var column in columns)
            {
                var headerX = GetAlignedX(x, column.Width, column.Header, Fonts.TableHeader, column.Alignment, currentGraphics, cellPadding);
                currentGraphics.DrawString(column.Header, Fonts.TableHeader, XBrushes.Black, headerX, y + 15);
                x += column.Width;
            }

            if (hasAccent)
            {
                currentGraphics.DrawLine(new XPen(accentColor, 1.0), leftMargin, y + headerHeight, leftMargin + totalWidth, y + headerHeight);
            }

            y += headerHeight;
        }

        var firstRowHeight = preparedRows.Count > 0 ? preparedRows[0].RowHeight : 0.0;
        if (y + headerHeight + firstRowHeight > GetMaxContentY(currentPage) && y > Margins.Top + 60)
        {
            AdvancePage();
        }

        DrawHeaderBand();

        var alternateRow = false;
        foreach (var (wrappedCells, rowHeight) in preparedRows)
        {
            if (y + rowHeight > GetMaxContentY(currentPage) && y > Margins.Top + headerHeight + 20)
            {
                currentGraphics.DrawLine(new XPen(XColors.LightGray, 0.5), leftMargin, y, leftMargin + totalWidth, y);
                AdvancePage();
                DrawHeaderBand();
                alternateRow = false;
            }

            if (alternateRow)
            {
                currentGraphics.DrawRectangle(
                    new XSolidBrush(XColor.FromGrayScale(0.97)),
                    leftMargin,
                    y,
                    totalWidth,
                    rowHeight);
            }

            var x = leftMargin;
            for (var i = 0; i < columns.Count; i++)
            {
                var column = columns[i];
                var wrappedLines = wrappedCells[i];
                var lineY = y + cellPadding + lineHeight - 1;

                foreach (var line in wrappedLines)
                {
                    var cellX = GetAlignedX(x, column.Width, line, Fonts.TableBody, column.Alignment, currentGraphics, cellPadding);
                    currentGraphics.DrawString(line, Fonts.TableBody, XBrushes.Black, cellX, lineY);
                    lineY += lineHeight;
                }

                x += column.Width;
            }

            y += rowHeight;
            alternateRow = !alternateRow;
        }

        currentGraphics.DrawLine(new XPen(XColors.LightGray, 0.5), leftMargin, y, leftMargin + totalWidth, y);
        return (currentPage, currentGraphics, y + 10);
    }

    public double MeasureWrappedTextHeight(
        XGraphics graphics,
        string text,
        double maxWidth,
        XFont? font = null,
        double lineHeight = 14.0)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var effectiveFont = font ?? Fonts.Body;
        var lines = WrapTextToWidth(text, Math.Max(40.0, maxWidth), effectiveFont, graphics);
        return lines.Count * lineHeight;
    }

    public double DrawWrappedText(
        XGraphics graphics,
        string text,
        double x,
        double startY,
        double maxWidth,
        XFont? font = null,
        XBrush? brush = null,
        double lineHeight = 14.0)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return startY;
        }

        var effectiveFont = font ?? Fonts.Body;
        var effectiveBrush = brush ?? XBrushes.Black;
        var lines = WrapTextToWidth(text, Math.Max(40.0, maxWidth), effectiveFont, graphics);
        var y = startY;
        foreach (var line in lines)
        {
            if (line.Length > 0)
            {
                graphics.DrawString(line, effectiveFont, effectiveBrush, x, y);
            }

            y += lineHeight;
        }

        return y;
    }

    private bool TryDrawLogo(
        XGraphics graphics,
        byte[] logoBytes,
        double x,
        double y,
        double maxWidth,
        double maxHeight,
        out double drawnHeight)
    {
        drawnHeight = 0;
        try
        {
            using var logoStream = new MemoryStream(logoBytes, writable: false);
            using var image = XImage.FromStream(logoStream);
            if (image.PointWidth <= 0 || image.PointHeight <= 0)
            {
                logger?.LogWarning(
                    "Unable to render store logo ({ByteLength} bytes) in PDF header because decoded image dimensions were non-positive.",
                    logoBytes.Length);
                return false;
            }

            var scale = Math.Min(maxWidth / image.PointWidth, maxHeight / image.PointHeight);
            scale = Math.Min(scale, 1.0);
            var targetWidth = image.PointWidth * scale;
            var targetHeight = image.PointHeight * scale;

            graphics.DrawImage(image, x, y, targetWidth, targetHeight);
            drawnHeight = targetHeight;
            return true;
        }
        catch (Exception ex)
        {
            // Ignore unsupported/corrupt media (e.g., SVG/WebP/AVIF/CMYK JPEG) and fall back cleanly to text header
            logger?.LogWarning(
                ex,
                "Unable to decode store logo ({ByteLength} bytes) for PDF header. PDFsharp requires PNG or RGB JPEG images (SVG, WebP, and AVIF are not supported).",
                logoBytes.Length);
            return false;
        }
    }

    private double DrawStatusStamp(XGraphics graphics, PdfStatusStamp stamp, double x, double y)
    {
        var label = stamp.Label.Trim().ToUpperInvariant();
        var (borderColor, fillColor, textColor) = stamp.Tone switch
        {
            PdfStatusStampTone.Positive => (XColor.FromArgb(21, 128, 61), XColor.FromArgb(240, 253, 244), XColor.FromArgb(21, 128, 61)),
            PdfStatusStampTone.Danger => (XColor.FromArgb(185, 28, 28), XColor.FromArgb(254, 242, 242), XColor.FromArgb(185, 28, 28)),
            PdfStatusStampTone.Warning => (XColor.FromArgb(146, 64, 14), XColor.FromArgb(255, 251, 235), XColor.FromArgb(146, 64, 14)),
            _ => (XColor.FromArgb(71, 85, 105), XColor.FromArgb(241, 245, 249), XColor.FromArgb(71, 85, 105))
        };

        var font = Fonts.TableHeader;
        var textSize = graphics.MeasureString(label, font);
        const double padX = 8.0;
        const double boxHeight = 18.0;
        var boxWidth = textSize.Width + (padX * 2);

        graphics.DrawRoundedRectangle(
            new XPen(borderColor, 1.2),
            new XSolidBrush(fillColor),
            x,
            y,
            boxWidth,
            boxHeight,
            3,
            3);

        graphics.DrawString(
            label,
            font,
            new XSolidBrush(textColor),
            x + padX,
            y + 12.5);

        return y + boxHeight;
    }

    private static IReadOnlyList<string> WrapTextToWidth(
        string text,
        double maxWidth,
        XFont font,
        XGraphics graphics)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new[] { string.Empty };
        }

        var lines = new List<string>();
        var paragraphs = text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n');

        foreach (var paragraph in paragraphs)
        {
            var remaining = paragraph.Trim();

            if (remaining.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }

            while (remaining.Length > 0)
            {
                if (graphics.MeasureString(remaining, font).Width <= maxWidth)
                {
                    lines.Add(remaining);
                    break;
                }

                var breakIndex = FindBreakIndex(remaining, maxWidth, font, graphics);
                if (breakIndex <= 0)
                {
                    breakIndex = 1;
                }

                var line = remaining[..breakIndex].TrimEnd();
                if (line.Length == 0)
                {
                    line = remaining[..Math.Min(1, remaining.Length)];
                }

                lines.Add(line);
                remaining = breakIndex >= remaining.Length
                    ? string.Empty
                    : remaining[breakIndex..].TrimStart();
            }
        }

        return lines.Count == 0 ? new[] { string.Empty } : lines;
    }

    private static int FindBreakIndex(string text, double maxWidth, XFont font, XGraphics graphics)
    {
        var low = 1;
        var high = text.Length;
        var best = 1;

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var candidate = text[..mid];

            if (graphics.MeasureString(candidate, font).Width <= maxWidth)
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        for (var i = best; i > 0; i--)
        {
            if (IsPreferredBreakCharacter(text[i - 1]))
            {
                return i;
            }
        }

        return best;
    }

    private static bool IsPreferredBreakCharacter(char value) =>
        value is ' ' or '-' or '_' or '/' or '.';

    public void DrawText(
        XGraphics graphics,
        string text,
        double x,
        double y,
        XFont? font = null,
        XBrush? brush = null)
    {
        graphics.DrawString(text, font ?? Fonts.Body, brush ?? XBrushes.Black, x, y);
    }

    public void DrawLine(
        XGraphics graphics,
        double y,
        double leftMargin,
        double rightMargin,
        PdfPage page,
        double thickness = 0.5)
    {
        var pen = new XPen(XColors.LightGray, thickness);
        graphics.DrawLine(pen, leftMargin, y, page.Width.Point - rightMargin, y);
    }

    public byte[] SaveToBytes(PdfDocument document)
    {
        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }

    internal static bool TryParseHexColor(string? hex, out XColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var trimmed = hex.Trim();
        if (!trimmed.StartsWith('#'))
        {
            return false;
        }

        var digits = trimmed[1..];
        if (digits.Length == 3)
        {
            digits = $"{digits[0]}{digits[0]}{digits[1]}{digits[1]}{digits[2]}{digits[2]}";
        }

        if (digits.Length != 6 ||
            !byte.TryParse(digits[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        color = XColor.FromArgb(r, g, b);
        return true;
    }

    private static XColor BlendWithWhite(XColor color, double whiteRatio)
    {
        var r = (byte)Math.Clamp(Math.Round(color.R + ((255 - color.R) * whiteRatio)), 0, 255);
        var g = (byte)Math.Clamp(Math.Round(color.G + ((255 - color.G) * whiteRatio)), 0, 255);
        var b = (byte)Math.Clamp(Math.Round(color.B + ((255 - color.B) * whiteRatio)), 0, 255);
        return XColor.FromArgb(r, g, b);
    }

    private double GetAlignedX(
        double cellX,
        double cellWidth,
        string text,
        XFont font,
        PdfTextAlignment alignment,
        XGraphics graphics,
        double padding)
    {
        return alignment switch
        {
            PdfTextAlignment.Right =>
                cellX + cellWidth - graphics.MeasureString(text, font).Width - padding,
            PdfTextAlignment.Center =>
                cellX + (cellWidth - graphics.MeasureString(text, font).Width) / 2,
            _ => cellX + padding
        };
    }
}
