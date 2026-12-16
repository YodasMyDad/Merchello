using System.Globalization;
using System.Runtime.CompilerServices;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Merchello.Core.Shared.Services;

/// <summary>
/// Service for generating PDF documents using PDFsharp.
/// Provides reusable utilities for creating professional documents.
/// </summary>
public class PdfService : IPdfService
{
    // Liberation Sans is metrically compatible with Arial and embedded in the assembly
    private const string FontFamily = "Liberation Sans";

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
        var rightY = Margins.Top;

        // Company name (top right)
        var companyNameWidth = graphics.MeasureString(companyName, Fonts.Subtitle).Width;
        graphics.DrawString(
            companyName,
            Fonts.Subtitle,
            XBrushes.Black,
            page.Width.Point - Margins.Right - companyNameWidth,
            rightY);

        // Company address (if provided)
        if (!string.IsNullOrWhiteSpace(companyAddress))
        {
            rightY += 18;
            var addressLines = companyAddress.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in addressLines)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var lineWidth = graphics.MeasureString(trimmed, Fonts.Small).Width;
                graphics.DrawString(
                    trimmed,
                    Fonts.Small,
                    XBrushes.DarkGray,
                    page.Width.Point - Margins.Right - lineWidth,
                    rightY);
                rightY += 12;
            }
        }

        // Optional VAT / Tax registration number (right aligned under address)
        if (!string.IsNullOrWhiteSpace(branding?.TaxRegistrationNumber))
        {
            if (string.IsNullOrWhiteSpace(companyAddress))
            {
                rightY += 18;
            }

            var taxText = $"VAT / Tax Reg: {branding.TaxRegistrationNumber.Trim()}";
            var taxWidth = graphics.MeasureString(taxText, Fonts.Small).Width;
            graphics.DrawString(
                taxText,
                Fonts.Small,
                XBrushes.DimGray,
                page.Width.Point - Margins.Right - taxWidth,
                rightY);
            rightY += 12;
        }

        // Left column: optional store logo + document title + optional status stamp
        var leftY = Margins.Top;
        var drewLogo = false;
        if (branding?.LogoBytes is { Length: > 0 })
        {
            drewLogo = TryDrawLogo(graphics, branding.LogoBytes, Margins.Left, leftY - 12, maxWidth: 140, maxHeight: 40, out var drawnHeight);
            if (drewLogo)
            {
                leftY = (leftY - 12) + drawnHeight + 20;
            }
        }

        graphics.DrawString(title, Fonts.Title, XBrushes.Black, Margins.Left, leftY);
        var leftBottomY = drewLogo ? leftY + 10 : Math.Max(leftY + 10, Margins.Top + 30);

        if (branding?.StatusStamp is { } stamp && !string.IsNullOrWhiteSpace(stamp.Label))
        {
            var stampY = leftY + 10;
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

        if (!string.IsNullOrWhiteSpace(footerNotes))
        {
            var maxNotesWidth = Math.Max(100.0, page.Width.Point - Margins.Left - Margins.Right);
            var wrappedLines = WrapTextToWidth(footerNotes.Trim(), maxNotesWidth, Fonts.Small, graphics)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Take(4)
                .ToList();

            if (wrappedLines.Count > 0)
            {
                const double noteLineHeight = 11.0;
                var notesBlockHeight = wrappedLines.Count * noteLineHeight;
                var dividerY = footerY - notesBlockHeight - 12;

                DrawLine(graphics, dividerY, Margins.Left, Margins.Right, page, thickness: 0.4);

                var noteY = dividerY + 11;
                foreach (var line in wrappedLines)
                {
                    graphics.DrawString(line, Fonts.Small, XBrushes.DimGray, Margins.Left, noteY);
                    noteY += noteLineHeight;
                }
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

    private static bool TryDrawLogo(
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
        catch
        {
            // Ignore unsupported/corrupt media (e.g., SVG/WebP) and fall back cleanly to text header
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
