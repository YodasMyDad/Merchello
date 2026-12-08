using System.Globalization;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Default PDFsharp 6.2.4 implementation of <see cref="IOrderDocumentRenderer"/>
/// for invoices, packing slips, consolidated warehouse pick lists, and optional Razor print views.
/// </summary>
public class PdfOrderDocumentRenderer(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPdfService pdfService,
    ICurrencyService currencyService,
    IDocumentTemplateService documentTemplateService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDocumentRazorViewRenderer? razorViewRenderer = null,
    IProductBundleService? productBundleService = null) : IOrderDocumentRenderer
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderInvoicePdfAsync(
        Guid invoiceId,
        string? templateAlias = null,
        CancellationToken ct = default)
    {
        return await RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoiceId],
            TemplateAlias = string.IsNullOrWhiteSpace(templateAlias)
                ? DocumentTemplateService.InvoicePdfAlias
                : templateAlias
        }, ct);
    }

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderPackingSlipPdfAsync(
        Guid orderId,
        bool hidePrices = true,
        string? templateAlias = null,
        CancellationToken ct = default)
    {
        Invoice? invoice;
        Dictionary<Guid, string> warehouseNames;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, warehouseNames) = await scope.ExecuteWithContextAsync(async db =>
            {
                var targetInvoiceId = await db.Orders
                    .AsNoTracking()
                    .Where(o => o.Id == orderId)
                    .Select(o => o.InvoiceId)
                    .FirstOrDefaultAsync(ct);

                if (targetInvoiceId == Guid.Empty)
                {
                    return ((Invoice?)null, new Dictionary<Guid, string>());
                }

                var loaded = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.CustomOrderStatus)
                    .Include(i => i.Payments)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == targetInvoiceId && !i.IsDeleted, ct);

                var names = await db.Warehouses
                    .AsNoTracking()
                    .ToDictionaryAsync(w => w.Id, w => w.Name ?? "Warehouse", ct);

                return (loaded, names);
            });
            scope.Complete();
        }

        if (invoice == null)
        {
            return null;
        }

        var order = invoice.Orders?.FirstOrDefault(o => o.Id == orderId);
        if (order == null)
        {
            return null;
        }

        var template = await ResolveTemplateAsync(null, templateAlias ?? DocumentTemplateService.PackingSlipPdfAlias, ct);
        if (!string.IsNullOrWhiteSpace(template?.ViewPath) && razorViewRenderer != null && template.OutputFormat == DocumentOutputFormat.Html)
        {
            var html = await razorViewRenderer.RenderAsync(template.ViewPath, invoice, ct);
            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(html),
                ContentType = "text/html; charset=utf-8",
                FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.html"
            };
        }

        var (storeName, storeAddress) = await GetStoreBrandingAsync(ct);
        var bundleLookup = await BuildBundleExplosionLookupAsync([invoice], ct);
        using var document = pdfService.CreateDocument($"Packing Slip - {invoice.InvoiceNumber}");
        DrawPackingSlipPage(document, invoice, order, warehouseNames, storeName, storeAddress, hidePrices, pageNumber: 1, totalPages: 1, bundleLookup);

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.pdf"
        };
    }

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderBatchPrintAsync(
        RenderOrderDocumentParameters parameters,
        CancellationToken ct = default)
    {
        var ids = parameters.InvoiceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
        {
            return null;
        }

        var template = await ResolveTemplateAsync(parameters.TemplateId, parameters.TemplateAlias, ct);
        var effectiveAlias = template?.Alias ?? DocumentTemplateService.InvoicePdfAlias;

        List<Invoice> invoices;
        Dictionary<Guid, string> warehouseNames;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoices, warehouseNames) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loaded = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.CustomOrderStatus)
                    .Include(i => i.Payments)
                    .AsSplitQuery()
                    .Where(i => ids.Contains(i.Id) && !i.IsDeleted)
                    .ToListAsync(ct);

                var names = await db.Warehouses
                    .AsNoTracking()
                    .ToDictionaryAsync(w => w.Id, w => w.Name ?? "Warehouse", ct);

                return (loaded, names);
            });
            scope.Complete();
        }

        if (invoices.Count == 0)
        {
            return null;
        }

        // Preserve requested order
        var lookup = invoices.ToDictionary(i => i.Id);
        var orderedInvoices = ids.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();

        // Optional Razor HTML print view override
        if (!string.IsNullOrWhiteSpace(template?.ViewPath) &&
            razorViewRenderer != null &&
            template.OutputFormat == DocumentOutputFormat.Html)
        {
            object model = orderedInvoices.Count == 1 ? orderedInvoices[0] : orderedInvoices;
            var html = await razorViewRenderer.RenderAsync(template.ViewPath, model, ct);
            var htmlName = orderedInvoices.Count == 1
                ? $"{SanitizeFileName(effectiveAlias)}-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.html"
                : $"{SanitizeFileName(effectiveAlias)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.html";

            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(html),
                ContentType = "text/html; charset=utf-8",
                FileName = htmlName
            };
        }

        var (storeName, storeAddress) = await GetStoreBrandingAsync(ct);
        var bundleLookup = await BuildBundleExplosionLookupAsync(orderedInvoices, ct);

        if (string.Equals(effectiveAlias, DocumentTemplateService.PickListPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            return RenderPickListPdf(orderedInvoices, warehouseNames, storeName, storeAddress, bundleLookup);
        }

        if (string.Equals(effectiveAlias, DocumentTemplateService.PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            var slipPairs = orderedInvoices
                .SelectMany(inv => (inv.Orders ?? []).Select(ord => (Invoice: inv, Order: ord)))
                .ToList();

            if (slipPairs.Count == 0)
            {
                return null;
            }

            using var slipDoc = pdfService.CreateDocument("Packing Slips");
            for (var i = 0; i < slipPairs.Count; i++)
            {
                DrawPackingSlipPage(
                    slipDoc,
                    slipPairs[i].Invoice,
                    slipPairs[i].Order,
                    warehouseNames,
                    storeName,
                    storeAddress,
                    hidePrices: parameters.HidePrices,
                    pageNumber: i + 1,
                    totalPages: slipPairs.Count,
                    bundleLookup);
            }

            var slipFileName = orderedInvoices.Count == 1
                ? $"PackingSlip-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.pdf"
                : $"PackingSlips-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf";

            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(slipDoc),
                ContentType = "application/pdf",
                FileName = slipFileName
            };
        }

        // Default: Invoice PDF (single or multi-page batch)
        using var document = pdfService.CreateDocument(
            orderedInvoices.Count == 1
                ? $"Invoice {orderedInvoices[0].InvoiceNumber}"
                : $"Invoices ({orderedInvoices.Count})");

        for (var i = 0; i < orderedInvoices.Count; i++)
        {
            DrawInvoicePage(document, orderedInvoices[i], storeName, storeAddress, pageNumber: i + 1, totalPages: orderedInvoices.Count);
        }

        var fileName = orderedInvoices.Count == 1
            ? $"Invoice-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.pdf"
            : $"Invoices-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf";

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = fileName
        };
    }

    private void DrawInvoicePage(
        PdfDocument document,
        Invoice invoice,
        string storeName,
        string? storeAddress,
        int pageNumber,
        int totalPages)
    {
        var (page, graphics) = pdfService.AddPage(document);
        using (graphics)
        {
            var y = pdfService.DrawHeader(graphics, page, "INVOICE", storeName, storeAddress);
            y += 16;

            var leftX = pdfService.Margins.Left;
            var rightColX = page.Width.Point - pdfService.Margins.Right - 180;

            pdfService.DrawText(graphics, $"Invoice #: {invoice.InvoiceNumber}", leftX, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(graphics, $"Date: {invoice.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightColX, y);
            y += 16;

            if (!string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
            {
                pdfService.DrawText(graphics, $"PO #: {invoice.PurchaseOrder}", leftX, y);
            }
            if (invoice.DueDate.HasValue)
            {
                pdfService.DrawText(graphics, $"Due Date: {invoice.DueDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightColX, y);
            }
            y += 22;

            // Addresses side by side
            var billEndY = DrawAddressBlock(graphics, "Bill To:", invoice.BillingAddress, leftX, y);
            var shipEndY = DrawAddressBlock(graphics, "Ship To:", invoice.ShippingAddress, leftX + 250, y);
            y = Math.Max(billEndY, shipEndY) + 18;

            var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
            var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                ? invoice.CurrencySymbol
                : currencyService.GetCurrency(currencyCode).Symbol;

            var columns = new List<PdfTableColumn>
            {
                new("Item", 210, PdfTextAlignment.Left),
                new("SKU", 110, PdfTextAlignment.Left),
                new("Qty", 40, PdfTextAlignment.Right),
                new("Unit", 75, PdfTextAlignment.Right),
                new("Total", 80, PdfTextAlignment.Right)
            };

            var rows = new List<string[]>();
            foreach (var order in invoice.Orders ?? [])
            {
                foreach (var item in (order.LineItems ?? []).Where(li => li.LineItemType != LineItemType.Discount))
                {
                    rows.Add(
                    [
                        Truncate(item.Name ?? "Item", 42),
                        Truncate(item.Sku ?? string.Empty, 20),
                        item.Quantity.ToString(CultureInfo.InvariantCulture),
                        FormatMoney(item.Amount, symbol, currencyCode),
                        FormatMoney(currencyService.Round(item.Amount * item.Quantity, currencyCode), symbol, currencyCode)
                    ]);
                }
            }

            y = pdfService.DrawTable(graphics, y, columns, rows, leftX);
            y += 18;

            var totalsX = page.Width.Point - pdfService.Margins.Right - 180;
            var valuesX = totalsX + 95;

            pdfService.DrawText(graphics, "Subtotal:", totalsX, y);
            pdfService.DrawText(graphics, FormatMoney(invoice.SubTotal, symbol, currencyCode), valuesX, y);
            y += 16;

            if (invoice.Discount > 0m)
            {
                pdfService.DrawText(graphics, "Discount:", totalsX, y);
                pdfService.DrawText(graphics, $"-{FormatMoney(invoice.Discount, symbol, currencyCode)}", valuesX, y);
                y += 16;
            }

            var shippingTotal = (invoice.Orders ?? []).Sum(o => o.ShippingCost);
            if (shippingTotal > 0m)
            {
                pdfService.DrawText(graphics, "Shipping:", totalsX, y);
                pdfService.DrawText(graphics, FormatMoney(shippingTotal, symbol, currencyCode), valuesX, y);
                y += 16;
            }

            if (invoice.PaymentFee is > 0m)
            {
                pdfService.DrawText(graphics, "Payment Fee:", totalsX, y);
                pdfService.DrawText(graphics, FormatMoney(invoice.PaymentFee.Value, symbol, currencyCode), valuesX, y);
                y += 16;
            }

            if (invoice.Tax > 0m)
            {
                pdfService.DrawText(graphics, "Tax:", totalsX, y);
                pdfService.DrawText(graphics, FormatMoney(invoice.Tax, symbol, currencyCode), valuesX, y);
                y += 16;
            }

            pdfService.DrawLine(graphics, y, totalsX, pdfService.Margins.Right, page);
            y += 10;

            pdfService.DrawText(graphics, "Total:", totalsX, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(graphics, $"{FormatMoney(invoice.Total, symbol, currencyCode)} {currencyCode}", valuesX, y, pdfService.Fonts.BodyBold);

            pdfService.DrawFooter(graphics, page, pageNumber, totalPages, DateTime.UtcNow);
        }
    }

    private void DrawPackingSlipPage(
        PdfDocument document,
        Invoice invoice,
        Order order,
        Dictionary<Guid, string> warehouseNames,
        string storeName,
        string? storeAddress,
        bool hidePrices,
        int pageNumber,
        int totalPages,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var (page, graphics) = pdfService.AddPage(document);
        using (graphics)
        {
            var y = pdfService.DrawHeader(graphics, page, "PACKING SLIP", storeName, storeAddress);
            y += 16;

            var leftX = pdfService.Margins.Left;
            var rightColX = page.Width.Point - pdfService.Margins.Right - 200;

            pdfService.DrawText(graphics, $"Order / Invoice #: {invoice.InvoiceNumber}", leftX, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(graphics, $"Date: {order.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightColX, y);
            y += 16;

            if (warehouseNames.TryGetValue(order.WarehouseId, out var warehouseName))
            {
                pdfService.DrawText(graphics, $"Warehouse: {warehouseName}", leftX, y);
            }
            if (!string.IsNullOrWhiteSpace(order.ShippingServiceName))
            {
                pdfService.DrawText(graphics, $"Method: {order.ShippingServiceName}", rightColX, y);
            }
            y += 16;

            if (order.CustomOrderStatus != null)
            {
                pdfService.DrawText(graphics, $"Stage: {order.CustomOrderStatus.Name}", leftX, y);
                y += 16;
            }

            y += 8;
            y = DrawAddressBlock(graphics, "Ship To:", invoice.ShippingAddress, leftX, y) + 18;

            var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
            var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                ? invoice.CurrencySymbol
                : currencyService.GetCurrency(currencyCode).Symbol;

            var itemList = (order.LineItems ?? [])
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                .ToList();

            if (hidePrices)
            {
                var columns = new List<PdfTableColumn>
                {
                    new("[ ]", 35, PdfTextAlignment.Left),
                    new("SKU", 130, PdfTextAlignment.Left),
                    new("Item", 290, PdfTextAlignment.Left),
                    new("Qty", 60, PdfTextAlignment.Right)
                };

                var rows = new List<string[]>();
                foreach (var item in itemList)
                {
                    rows.Add([
                        "[ ]",
                        Truncate(item.Sku ?? string.Empty, 24),
                        Truncate(item.Name ?? "Item", 55),
                        item.Quantity.ToString(CultureInfo.InvariantCulture)
                    ]);

                    if (item.ProductId.HasValue &&
                        bundleLookup != null &&
                        bundleLookup.TryGetValue(item.ProductId.Value, out var comps))
                    {
                        foreach (var comp in comps)
                        {
                            rows.Add([
                                "[ ]",
                                Truncate($"  > {comp.ComponentSku}", 24),
                                Truncate($"  Component: {comp.ComponentName}", 55),
                                (comp.ComponentQuantityPerBundle * item.Quantity).ToString(CultureInfo.InvariantCulture)
                            ]);
                        }
                    }
                }

                y = pdfService.DrawTable(graphics, y, columns, rows, leftX);
            }
            else
            {
                var columns = new List<PdfTableColumn>
                {
                    new("[ ]", 30, PdfTextAlignment.Left),
                    new("SKU", 110, PdfTextAlignment.Left),
                    new("Item", 230, PdfTextAlignment.Left),
                    new("Qty", 45, PdfTextAlignment.Right),
                    new("Total", 100, PdfTextAlignment.Right)
                };

                var rows = new List<string[]>();
                foreach (var item in itemList)
                {
                    rows.Add([
                        "[ ]",
                        Truncate(item.Sku ?? string.Empty, 20),
                        Truncate(item.Name ?? "Item", 45),
                        item.Quantity.ToString(CultureInfo.InvariantCulture),
                        FormatMoney(currencyService.Round(item.Amount * item.Quantity, currencyCode), symbol, currencyCode)
                    ]);

                    if (item.ProductId.HasValue &&
                        bundleLookup != null &&
                        bundleLookup.TryGetValue(item.ProductId.Value, out var comps))
                    {
                        foreach (var comp in comps)
                        {
                            rows.Add([
                                "[ ]",
                                Truncate($"  > {comp.ComponentSku}", 20),
                                Truncate($"  Component: {comp.ComponentName}", 45),
                                (comp.ComponentQuantityPerBundle * item.Quantity).ToString(CultureInfo.InvariantCulture),
                                "-"
                            ]);
                        }
                    }
                }

                y = pdfService.DrawTable(graphics, y, columns, rows, leftX);
            }

            y += 18;
            var totalUnits = itemList.Sum(li =>
                li.ProductId.HasValue && bundleLookup != null && bundleLookup.TryGetValue(li.ProductId.Value, out var comps) && comps.Count > 0
                    ? comps.Sum(c => c.ComponentQuantityPerBundle * li.Quantity)
                    : li.Quantity);
            pdfService.DrawText(graphics, $"Total Units to Pack: {totalUnits}", leftX, y, pdfService.Fonts.BodyBold);

            pdfService.DrawFooter(graphics, page, pageNumber, totalPages, DateTime.UtcNow);
        }
    }

    private RenderedDocumentResult RenderPickListPdf(
        List<Invoice> invoices,
        Dictionary<Guid, string> warehouseNames,
        string storeName,
        string? storeAddress,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var warehouseGroups = invoices
            .SelectMany(inv => (inv.Orders ?? []).Select(ord => new { Invoice = inv, Order = ord }))
            .GroupBy(x => x.Order.WarehouseId)
            .OrderBy(g => warehouseNames.GetValueOrDefault(g.Key, "Warehouse"))
            .ToList();

        using var document = pdfService.CreateDocument($"Warehouse Pick List ({invoices.Count} orders)");
        var totalPages = Math.Max(1, warehouseGroups.Count);

        for (var i = 0; i < warehouseGroups.Count; i++)
        {
            var group = warehouseGroups[i];
            var warehouseName = warehouseNames.GetValueOrDefault(group.Key, "Default Warehouse");
            var (page, graphics) = pdfService.AddPage(document);
            using (graphics)
            {
                var y = pdfService.DrawHeader(graphics, page, $"PICK LIST - {warehouseName.ToUpperInvariant()}", storeName, storeAddress);
                y += 14;

                var leftX = pdfService.Margins.Left;
                var invoiceNumbers = group.Select(x => x.Invoice.InvoiceNumber).Distinct().ToList();
                pdfService.DrawText(graphics, $"Orders Included ({invoiceNumbers.Count}): {Truncate(string.Join(", ", invoiceNumbers), 85)}", leftX, y);
                y += 22;

                var explodedPickItems = group
                    .SelectMany(x => (x.Order.LineItems ?? [])
                        .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
                        .SelectMany(li =>
                        {
                            if (li.ProductId.HasValue &&
                                bundleLookup != null &&
                                bundleLookup.TryGetValue(li.ProductId.Value, out var comps) &&
                                comps.Count > 0)
                            {
                                return comps.Select(c => (Sku: c.ComponentSku, Name: c.ComponentName, Quantity: c.ComponentQuantityPerBundle * li.Quantity, x.Invoice.InvoiceNumber));
                            }

                            return [(Sku: li.Sku ?? string.Empty, Name: li.Name ?? "Item", Quantity: li.Quantity, x.Invoice.InvoiceNumber)];
                        }))
                    .ToList();

                var pickRows = explodedPickItems
                    .GroupBy(x => new { x.Sku, x.Name })
                    .OrderBy(g => g.Key.Sku, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(g => g.Key.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new[]
                    {
                        "[ ]",
                        Truncate(g.Key.Sku, 22),
                        Truncate(g.Key.Name, 44),
                        g.Sum(x => x.Quantity).ToString(CultureInfo.InvariantCulture),
                        Truncate(string.Join(", ", g.Select(x => x.InvoiceNumber).Distinct()), 24)
                    })
                    .ToList();

                var columns = new List<PdfTableColumn>
                {
                    new("[ ]", 30, PdfTextAlignment.Left),
                    new("SKU", 110, PdfTextAlignment.Left),
                    new("Product", 215, PdfTextAlignment.Left),
                    new("Qty", 45, PdfTextAlignment.Right),
                    new("Invoices", 115, PdfTextAlignment.Left)
                };

                y = pdfService.DrawTable(graphics, y, columns, pickRows, leftX);
                y += 16;

                var totalPickUnits = explodedPickItems.Sum(x => x.Quantity);
                pdfService.DrawText(graphics, $"Total Units to Pick: {totalPickUnits}", leftX, y, pdfService.Fonts.BodyBold);

                pdfService.DrawFooter(graphics, page, i + 1, totalPages, DateTime.UtcNow);
            }
        }

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = $"PickList-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf"
        };
    }

    private double DrawAddressBlock(XGraphics graphics, string heading, Address? address, double x, double startY)
    {
        var y = startY;
        pdfService.DrawText(graphics, heading, x, y, pdfService.Fonts.BodyBold);
        y += 15;

        if (address == null)
        {
            return y;
        }

        foreach (var line in FormatAddressLines(address))
        {
            pdfService.DrawText(graphics, line, x, y);
            y += 14;
        }

        return y;
    }

    private static IEnumerable<string> FormatAddressLines(Address address)
    {
        if (!string.IsNullOrWhiteSpace(address.Name)) yield return address.Name;
        if (!string.IsNullOrWhiteSpace(address.Company)) yield return address.Company;
        if (!string.IsNullOrWhiteSpace(address.AddressOne)) yield return address.AddressOne;
        if (!string.IsNullOrWhiteSpace(address.AddressTwo)) yield return address.AddressTwo;

        var cityRegionPostal = string.Join(", ",
            new[] { address.TownCity, address.CountyState?.Name ?? address.CountyState?.RegionCode, address.PostalCode }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(cityRegionPostal)) yield return cityRegionPostal;

        var country = !string.IsNullOrWhiteSpace(address.Country) ? address.Country : address.CountryCode;
        if (!string.IsNullOrWhiteSpace(country)) yield return country;
    }

    private async Task<DocumentTemplate?> ResolveTemplateAsync(Guid? templateId, string? templateAlias, CancellationToken ct)
    {
        if (templateId.HasValue && templateId.Value != Guid.Empty)
        {
            return await documentTemplateService.GetByIdAsync(templateId.Value, ct);
        }

        if (!string.IsNullOrWhiteSpace(templateAlias))
        {
            return await documentTemplateService.GetByAliasAsync(templateAlias, ct);
        }

        var all = await documentTemplateService.GetAllAsync(DocumentTemplateType.Print, ct);
        return all.FirstOrDefault(t => t.IsEnabled && t.IsDefault)
            ?? all.FirstOrDefault(t => t.IsEnabled);
    }

    private async Task<(string StoreName, string? StoreAddress)> GetStoreBrandingAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var store = runtime.Merchello.Store;
            return (
                string.IsNullOrWhiteSpace(store.Name) ? "Merchello Store" : store.Name,
                string.IsNullOrWhiteSpace(store.Address) ? null : store.Address);
        }

        return (
            string.IsNullOrWhiteSpace(_settings.Store.Name) ? "Merchello Store" : _settings.Store.Name,
            string.IsNullOrWhiteSpace(_settings.Store.Address) ? null : _settings.Store.Address);
    }

    private string FormatMoney(decimal amount, string symbol, string currencyCode)
    {
        var decimals = currencyService.GetDecimalPlaces(currencyCode);
        return currencyService.FormatWithSymbol(amount, symbol, decimals);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..(maxLength - 1)] + "…";
    }

    private async Task<Dictionary<Guid, List<BundleExplosionLine>>> BuildBundleExplosionLookupAsync(
        List<Invoice> invoices,
        CancellationToken ct)
    {
        var lookup = new Dictionary<Guid, List<BundleExplosionLine>>();
        if (productBundleService == null)
        {
            return lookup;
        }

        var productIds = invoices
            .SelectMany(i => i.Orders ?? [])
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue && li.LineItemType == LineItemType.Product)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        foreach (var productId in productIds)
        {
            var exploded = await productBundleService.ExplodeBundleAsync(productId, 1, ct);
            if (exploded.Count > 0)
            {
                lookup[productId] = exploded;
            }
        }

        return lookup;
    }

    private static string SanitizeFileName(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "document"
            : new string(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray());
}
