using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Converts sanitized HTML and editable token/block layouts directly into clean PDFsharp documents
/// without external headless browser binaries.
/// </summary>
public partial class DocumentHtmlToPdfRenderer(IPdfService pdfService) : IDocumentHtmlToPdfRenderer
{
    [GeneratedRegex(@"\{\{block:([a-zA-Z0-9_-]+)\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BlockPlaceholderRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    private static readonly string[] AllowedPrintTags =
    [
        "h1", "h2", "h3", "h4", "p", "div", "section", "article", "header", "footer",
        "br", "strong", "b", "em", "i", "u", "s", "small", "span", "a",
        "ul", "ol", "li", "blockquote", "hr",
        "table", "thead", "tbody", "tfoot", "tr", "th", "td"
    ];

    private static readonly string[] AllowedPrintAttributes =
    [
        "href", "title", "colspan", "rowspan", "align", "style"
    ];

    private static readonly string[] AllowedPrintCssProperties =
    [
        "color", "background-color", "text-align", "font-weight", "font-style", "text-decoration",
        "padding", "margin", "border", "border-bottom", "border-top", "width"
    ];

    private static readonly string[] AllowedSchemes = ["http", "https", "mailto"];

    public string SanitizePrintHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var sanitizer = CreateSanitizer();
        return sanitizer.Sanitize(html);
    }

    public void AppendHtmlPages(PdfDocument document, DocumentHtmlToPdfRequest request)
    {
        var sanitized = SanitizePrintHtml(request.HtmlContent);
        var parser = new HtmlParser();
        using var parsed = parser.ParseDocument($"<html><body>{sanitized}</body></html>");

        var startPageIndex = document.PageCount;
        var pages = new List<PdfPage>();

        var (page, graphics) = pdfService.AddPage(document, request.PaperSize);
        pages.Add(page);

        var leftX = pdfService.Margins.Left;
        var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
        var footerReserve = string.IsNullOrWhiteSpace(request.FooterNotes) ? 45.0 : 95.0;
        var bottomLimit = page.Height.Point - pdfService.Margins.Bottom - footerReserve;

        double y;
        try
        {
            y = pdfService.DrawHeader(
                graphics,
                page,
                request.HeaderTitle,
                request.CompanyName,
                request.CompanyAddress,
                request.HeaderBranding);
            y += 10;

            if (!string.IsNullOrWhiteSpace(request.CustomHeaderText))
            {
                y = DrawWrappedParagraph(
                    request.CustomHeaderText.Trim(),
                    pdfService.Fonts.Body,
                    XBrushes.DimGray,
                    leftX,
                    printableWidth,
                    ref document,
                    ref page,
                    ref graphics,
                    pages,
                    request,
                    y,
                    bottomLimit);
                y += 8;
            }

            if (parsed.Body != null)
            {
                y = RenderChildNodes(
                    parsed.Body.ChildNodes,
                    ref document,
                    ref page,
                    ref graphics,
                    pages,
                    request,
                    leftX,
                    printableWidth,
                    y,
                    bottomLimit);
            }
        }
        finally
        {
            graphics.Dispose();
        }

        // Stamp accurate page numbers and footer notes across every page belonging to this rendered document
        var totalSectionPages = pages.Count;
        for (var i = 0; i < totalSectionPages; i++)
        {
            var sectionPage = document.Pages[startPageIndex + i];
            using var footerGraphics = XGraphics.FromPdfPage(sectionPage, XGraphicsPdfPageOptions.Append);
            pdfService.DrawFooter(
                footerGraphics,
                sectionPage,
                pageNumber: i + 1,
                totalPages: totalSectionPages,
                generatedDate: DateTime.UtcNow,
                footerNotes: request.FooterNotes);
        }
    }

    private double RenderChildNodes(
        INodeList nodes,
        ref PdfDocument document,
        ref PdfPage page,
        ref XGraphics graphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request,
        double leftX,
        double printableWidth,
        double y,
        double bottomLimit)
    {
        foreach (var node in nodes)
        {
            if (node.NodeType == NodeType.Text)
            {
                var text = NormalizeText(node.TextContent);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    y = RenderTextWithBlocks(
                        text,
                        pdfService.Fonts.Body,
                        XBrushes.Black,
                        leftX,
                        printableWidth,
                        ref document,
                        ref page,
                        ref graphics,
                        pages,
                        request,
                        y,
                        bottomLimit);
                    y += 4;
                }
                continue;
            }

            if (node is not IElement element)
            {
                continue;
            }

            var tag = element.TagName.ToLowerInvariant();
            switch (tag)
            {
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                {
                    var text = NormalizeText(element.TextContent);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var font = tag switch
                        {
                            "h1" => pdfService.Fonts.Title,
                            "h2" => pdfService.Fonts.Subtitle,
                            _ => pdfService.Fonts.BodyBold
                        };
                        y += 6;
                        y = RenderTextWithBlocks(
                            text,
                            font,
                            XBrushes.Black,
                            leftX,
                            printableWidth,
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            y,
                            bottomLimit);
                        y += 6;
                    }
                    break;
                }

                case "p":
                {
                    var text = ExtractFormattedParagraphText(element);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var isMostlyBold = IsElementBold(element);
                        var font = isMostlyBold ? pdfService.Fonts.BodyBold : pdfService.Fonts.Body;
                        y = RenderTextWithBlocks(
                            text,
                            font,
                            XBrushes.Black,
                            leftX,
                            printableWidth,
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            y,
                            bottomLimit);
                        y += 6;
                    }
                    break;
                }

                case "blockquote":
                {
                    var text = ExtractFormattedParagraphText(element);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var quoteStartY = y;
                        var quoteIndent = 14.0;
                        y = EnsureSpace(ref document, ref page, ref graphics, pages, request, y, 22, bottomLimit);
                        quoteStartY = y;
                        y = DrawWrappedParagraph(
                            text,
                            pdfService.Fonts.Body,
                            XBrushes.DimGray,
                            leftX + quoteIndent,
                            Math.Max(80.0, printableWidth - quoteIndent),
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            y,
                            bottomLimit);
                        if (y > quoteStartY)
                        {
                            var penColor = PdfService.TryParseHexColor(request.AccentColorHex, out var accent)
                                ? accent
                                : XColors.LightGray;
                            graphics.DrawLine(new XPen(penColor, 2.0), leftX + 4, quoteStartY - 10, leftX + 4, y - 4);
                        }
                        y += 6;
                    }
                    break;
                }

                case "ul":
                case "ol":
                {
                    var index = 1;
                    foreach (var li in element.Children.Where(c => c.TagName.Equals("li", StringComparison.OrdinalIgnoreCase)))
                    {
                        var itemText = ExtractFormattedParagraphText(li);
                        if (string.IsNullOrWhiteSpace(itemText))
                        {
                            continue;
                        }

                        var prefix = tag == "ol" ? $"{index}. " : "• ";
                        y = DrawWrappedParagraph(
                            prefix + itemText,
                            pdfService.Fonts.Body,
                            XBrushes.Black,
                            leftX + 12,
                            Math.Max(80.0, printableWidth - 12),
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            y,
                            bottomLimit);
                        y += 2;
                        index++;
                    }
                    y += 4;
                    break;
                }

                case "hr":
                {
                    y = EnsureSpace(ref document, ref page, ref graphics, pages, request, y, 16, bottomLimit);
                    y += 4;
                    pdfService.DrawLine(graphics, y, leftX, pdfService.Margins.Right, page);
                    y += 12;
                    break;
                }

                case "br":
                {
                    y += 12;
                    break;
                }

                case "table":
                {
                    y = RenderHtmlTable(
                        element,
                        ref document,
                        ref page,
                        ref graphics,
                        pages,
                        request,
                        leftX,
                        printableWidth,
                        y,
                        bottomLimit);
                    y += 8;
                    break;
                }

                case "div":
                case "section":
                case "article":
                case "header":
                case "footer":
                {
                    var hasBlockChildren = element.Children.Any(c =>
                        c.TagName.ToLowerInvariant() is "h1" or "h2" or "h3" or "h4" or "p" or "div" or "section" or "article" or "ul" or "ol" or "table" or "blockquote" or "hr");
                    if (hasBlockChildren)
                    {
                        y = RenderChildNodes(
                            element.ChildNodes,
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            leftX,
                            printableWidth,
                            y,
                            bottomLimit);
                    }
                    else
                    {
                        var text = ExtractFormattedParagraphText(element);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            y = RenderTextWithBlocks(
                                text,
                                IsElementBold(element) ? pdfService.Fonts.BodyBold : pdfService.Fonts.Body,
                                XBrushes.Black,
                                leftX,
                                printableWidth,
                                ref document,
                                ref page,
                                ref graphics,
                                pages,
                                request,
                                y,
                                bottomLimit);
                            y += 4;
                        }
                    }
                    break;
                }

                default:
                {
                    var text = ExtractFormattedParagraphText(element);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var font = tag is "strong" or "b" ? pdfService.Fonts.BodyBold : pdfService.Fonts.Body;
                        y = RenderTextWithBlocks(
                            text,
                            font,
                            XBrushes.Black,
                            leftX,
                            printableWidth,
                            ref document,
                            ref page,
                            ref graphics,
                            pages,
                            request,
                            y,
                            bottomLimit);
                        y += 4;
                    }
                    break;
                }
            }
        }

        return y;
    }

    private double RenderTextWithBlocks(
        string text,
        XFont font,
        XBrush brush,
        double x,
        double maxWidth,
        ref PdfDocument document,
        ref PdfPage page,
        ref XGraphics graphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request,
        double y,
        double bottomLimit)
    {
        var matches = BlockPlaceholderRegex().Matches(text);
        if (matches.Count == 0)
        {
            return DrawWrappedParagraph(text, font, brush, x, maxWidth, ref document, ref page, ref graphics, pages, request, y, bottomLimit);
        }

        var lastIndex = 0;
        foreach (Match match in matches)
        {
            if (match.Index > lastIndex)
            {
                var before = text[lastIndex..match.Index].Trim();
                if (!string.IsNullOrWhiteSpace(before))
                {
                    y = DrawWrappedParagraph(before, font, brush, x, maxWidth, ref document, ref page, ref graphics, pages, request, y, bottomLimit);
                    y += 6;
                }
            }

            var blockKey = match.Groups[1].Value.Trim().ToLowerInvariant();
            if (request.RenderNativeBlock != null)
            {
                y = EnsureSpace(ref document, ref page, ref graphics, pages, request, y, 60, bottomLimit);
                var previousPage = page;
                var (nextPage, nextGraphics, nextY) = request.RenderNativeBlock(blockKey, document, page, graphics, y);
                if (!ReferenceEquals(nextPage, previousPage) && !pages.Contains(nextPage))
                {
                    pages.Add(nextPage);
                }

                page = nextPage;
                graphics = nextGraphics;
                y = nextY;
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            var trailing = text[lastIndex..].Trim();
            if (!string.IsNullOrWhiteSpace(trailing))
            {
                y = DrawWrappedParagraph(trailing, font, brush, x, maxWidth, ref document, ref page, ref graphics, pages, request, y, bottomLimit);
            }
        }

        return y;
    }

    private double RenderHtmlTable(
        IElement tableElement,
        ref PdfDocument document,
        ref PdfPage page,
        ref XGraphics graphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request,
        double leftX,
        double printableWidth,
        double y,
        double bottomLimit)
    {
        var allRows = tableElement.QuerySelectorAll("tr").ToList();
        if (allRows.Count == 0)
        {
            return y;
        }

        var headerRow = allRows.FirstOrDefault(r => r.QuerySelectorAll("th").Length > 0);
        var headerCells = headerRow != null
            ? headerRow.QuerySelectorAll("th, td").Select(c => NormalizeText(c.TextContent)).ToList()
            : [];

        var dataRows = new List<string[]>();
        foreach (var row in allRows)
        {
            if (ReferenceEquals(row, headerRow))
            {
                continue;
            }

            var cells = row.QuerySelectorAll("td, th").Select(c => NormalizeText(c.TextContent)).ToArray();
            if (cells.Length > 0)
            {
                dataRows.Add(cells);
            }
        }

        var columnCount = Math.Max(headerCells.Count, dataRows.Count > 0 ? dataRows.Max(r => r.Length) : 0);
        if (columnCount == 0)
        {
            return y;
        }

        var colWidth = printableWidth / columnCount;
        var columns = new List<PdfTableColumn>(columnCount);
        for (var i = 0; i < columnCount; i++)
        {
            var headerText = i < headerCells.Count ? headerCells[i] : string.Empty;
            var alignment = i == columnCount - 1 && columnCount > 2 ? PdfTextAlignment.Right : PdfTextAlignment.Left;
            columns.Add(new PdfTableColumn(headerText, colWidth, alignment));
        }

        y = EnsureSpace(ref document, ref page, ref graphics, pages, request, y, 48, bottomLimit);

        // Render rows in page-safe chunks so long HTML tables never clip past the footer
        var rowIndex = 0;
        while (rowIndex < dataRows.Count || (dataRows.Count == 0 && rowIndex == 0))
        {
            var availableHeight = Math.Max(40.0, bottomLimit - y - 28.0);
            var maxRowsPerChunk = Math.Max(1, (int)Math.Floor(availableHeight / 20.0));
            var chunk = dataRows.Skip(rowIndex).Take(maxRowsPerChunk).ToList();

            y = pdfService.DrawTable(graphics, y, columns, chunk, leftX, request.AccentColorHex);
            rowIndex += Math.Max(1, chunk.Count);

            if (rowIndex < dataRows.Count)
            {
                (page, graphics, y) = AddContinuationPage(document, graphics, pages, request);
            }
            else
            {
                break;
            }
        }

        return y;
    }

    private double DrawWrappedParagraph(
        string text,
        XFont font,
        XBrush brush,
        double x,
        double maxWidth,
        ref PdfDocument document,
        ref PdfPage page,
        ref XGraphics graphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request,
        double y,
        double bottomLimit)
    {
        var lineHeight = Math.Max(13.0, font.Size * 1.4);
        var paragraphs = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        foreach (var rawParagraph in paragraphs)
        {
            var remaining = rawParagraph.Trim();
            if (remaining.Length == 0)
            {
                y += lineHeight * 0.6;
                continue;
            }

            while (remaining.Length > 0)
            {
                y = EnsureSpace(ref document, ref page, ref graphics, pages, request, y, lineHeight + 2, bottomLimit);
                if (graphics.MeasureString(remaining, font).Width <= maxWidth)
                {
                    pdfService.DrawText(graphics, remaining, x, y, font, brush);
                    y += lineHeight;
                    break;
                }

                var breakIndex = FindLineBreak(remaining, maxWidth, font, graphics);
                var line = remaining[..breakIndex].TrimEnd();
                if (line.Length == 0)
                {
                    line = remaining[..1];
                    breakIndex = 1;
                }

                pdfService.DrawText(graphics, line, x, y, font, brush);
                y += lineHeight;
                remaining = breakIndex >= remaining.Length ? string.Empty : remaining[breakIndex..].TrimStart();
            }
        }

        return y;
    }

    private double EnsureSpace(
        ref PdfDocument document,
        ref PdfPage page,
        ref XGraphics graphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request,
        double currentY,
        double requiredHeight,
        double bottomLimit)
    {
        if (currentY + requiredHeight <= bottomLimit)
        {
            return currentY;
        }

        (page, graphics, var nextY) = AddContinuationPage(document, graphics, pages, request);
        return nextY;
    }

    private (PdfPage Page, XGraphics Graphics, double StartY) AddContinuationPage(
        PdfDocument document,
        XGraphics previousGraphics,
        List<PdfPage> pages,
        DocumentHtmlToPdfRequest request)
    {
        previousGraphics.Dispose();
        var (nextPage, nextGraphics) = pdfService.AddPage(document, request.PaperSize);
        pages.Add(nextPage);
        var y = pdfService.Margins.Top + 12;
        return (nextPage, nextGraphics, y);
    }

    private static int FindLineBreak(string text, double maxWidth, XFont font, XGraphics graphics)
    {
        var low = 1;
        var high = text.Length;
        var best = 1;

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (graphics.MeasureString(text[..mid], font).Width <= maxWidth)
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
            if (text[i - 1] is ' ' or '-' or '/' or ',')
            {
                return i;
            }
        }

        return best;
    }

    private static string ExtractFormattedParagraphText(IElement element)
    {
        var sb = new StringBuilder();
        AppendInlineText(element, sb);
        return sb.ToString().Trim();
    }

    private static void AppendInlineText(INode node, StringBuilder sb)
    {
        if (node.NodeType == NodeType.Text)
        {
            var cleaned = WhitespaceRegex().Replace(node.TextContent, " ");
            sb.Append(cleaned);
            return;
        }

        if (node is not IElement el)
        {
            return;
        }

        if (el.TagName.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append('\n');
            return;
        }

        foreach (var child in el.ChildNodes)
        {
            AppendInlineText(child, sb);
        }
    }

    private static bool IsElementBold(IElement element)
    {
        if (element.TagName.Equals("strong", StringComparison.OrdinalIgnoreCase) ||
            element.TagName.Equals("b", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return element.ChildElementCount == 1 &&
               element.Children[0].TagName.ToLowerInvariant() is "strong" or "b" &&
               string.Equals(NormalizeText(element.TextContent), NormalizeText(element.Children[0].TextContent), StringComparison.Ordinal);
    }

    private static string NormalizeText(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : WhitespaceRegex().Replace(text, " ").Trim();

    private static HtmlSanitizer CreateSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in AllowedPrintTags)
        {
            sanitizer.AllowedTags.Add(tag);
        }

        sanitizer.AllowedAttributes.Clear();
        foreach (var attr in AllowedPrintAttributes)
        {
            sanitizer.AllowedAttributes.Add(attr);
        }

        sanitizer.AllowedCssProperties.Clear();
        foreach (var prop in AllowedPrintCssProperties)
        {
            sanitizer.AllowedCssProperties.Add(prop);
        }

        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in AllowedSchemes)
        {
            sanitizer.AllowedSchemes.Add(scheme);
        }

        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = false;
        return sanitizer;
    }
}
