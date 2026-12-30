using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Default CSV / XML / JSON / custom Razor implementation of <see cref="IOrderExportRenderer"/>.
/// </summary>
public class DefaultOrderExportRenderer(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IDocumentTemplateService documentTemplateService,
    IPaymentService paymentService,
    IDocumentRazorViewRenderer? razorViewRenderer = null) : IOrderExportRenderer
{
    private const int SqlInClauseChunkSize = 500;
    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));
    private readonly SampleDocumentFactory _sampleDocumentFactory = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderExportAsync(
        RenderOrderExportParameters parameters,
        CancellationToken ct = default)
    {
        var ids = parameters.InvoiceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
        {
            return null;
        }

        var template = await ResolveTemplateAsync(parameters.TemplateId, parameters.TemplateAlias, ct);
        var format = parameters.FormatOverride ?? template?.OutputFormat ?? DocumentOutputFormat.Csv;

        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
            {
                var loaded = new List<Invoice>(ids.Count);
                foreach (var chunk in ids.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Invoices
                        .AsNoTracking()
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.CustomOrderStatus)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .AsSplitQuery()
                        .Where(i => chunkIds.Contains(i.Id) && !i.IsDeleted)
                        .ToListAsync(ct);
                    loaded.AddRange(batch);
                }

                return loaded;
            });
            scope.Complete();
        }

        if (invoices.Count == 0)
        {
            return null;
        }

        var lookup = invoices.ToDictionary(i => i.Id);
        var orderedInvoices = ids.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();

        // Optional Razor export view override
        if (!string.IsNullOrWhiteSpace(template?.ViewPath) && razorViewRenderer != null)
        {
            var rendered = await razorViewRenderer.RenderAsync(template.ViewPath, orderedInvoices, ct);
            var (contentType, extension) = GetContentTypeAndExtension(format);
            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(rendered),
                ContentType = contentType,
                FileName = $"Orders-{DateTime.UtcNow:yyyyMMdd-HHmm}.{extension}"
            };
        }

        return format switch
        {
            DocumentOutputFormat.Xml => RenderXml(orderedInvoices),
            DocumentOutputFormat.Json => RenderJson(orderedInvoices),
            _ => RenderCsv(orderedInvoices, template?.TemplateContent)
        };
    }

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderSamplePreviewAsync(
        DocumentTemplate template,
        CancellationToken ct = default)
    {
        var (sampleInvoice, _, _) = _sampleDocumentFactory.CreateSampleInvoice("USD", "$");
        var invoices = new List<Invoice> { sampleInvoice };

        if (!string.IsNullOrWhiteSpace(template.ViewPath) && razorViewRenderer != null)
        {
            var rendered = await razorViewRenderer.RenderAsync(template.ViewPath, invoices, ct);
            var (contentType, extension) = GetContentTypeAndExtension(template.OutputFormat);
            var safeAlias = CsvSanitizer.SanitizeFileName(template.Alias);
            if (string.IsNullOrWhiteSpace(safeAlias))
            {
                safeAlias = "export";
            }

            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(rendered),
                ContentType = contentType,
                FileName = $"Preview-{safeAlias}.{extension}"
            };
        }

        return template.OutputFormat switch
        {
            DocumentOutputFormat.Csv => RenderCsv(invoices, template.TemplateContent),
            DocumentOutputFormat.Xml => RenderXml(invoices),
            DocumentOutputFormat.Json => RenderJson(invoices),
            _ => null
        };
    }

    private RenderedDocumentResult RenderCsv(List<Invoice> invoices, string? templateContent = null)
    {
        var selectedColumns = ResolveCsvColumns(templateContent);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", selectedColumns));

        foreach (var invoice in invoices)
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var prices = ShownLinePrices.For(invoice, currencyService: null);
            var charges = ShownInvoiceCharges.For(invoice, prices, currencyService: null);
            var orders = invoice.Orders?.ToList() ?? [];
            var shippingTotal = charges.Shipping;
            var primaryOrder = orders.FirstOrDefault();
            var itemCount = orders
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon)
                .Sum(li => li.Quantity);
            var trackingNumbers = string.Join("; ", orders
                .SelectMany(o => o.Shipments ?? [])
                .OrderBy(s => s.DateCreated)
                .ThenBy(s => s.TrackingNumber, StringComparer.OrdinalIgnoreCase)
                .Select(s => s.TrackingNumber?.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            var columnValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["InvoiceNumber"] = CsvSanitizer.EscapeCsvField(invoice.InvoiceNumber),
                ["DateCreatedUtc"] = CsvSanitizer.EscapeCsvField(invoice.DateCreated.ToString("O", CultureInfo.InvariantCulture)),
                ["CustomerName"] = CsvSanitizer.EscapeCsvField(invoice.BillingAddress?.Name),
                ["CustomerEmail"] = CsvSanitizer.EscapeCsvField(invoice.BillingAddress?.Email),
                ["CurrencyCode"] = CsvSanitizer.EscapeCsvField(invoice.CurrencyCode),
                ["SubTotal"] = FormatAmount(prices.SubTotal, invoice.CurrencyCode),
                ["Discount"] = FormatAmount(prices.Discount, invoice.CurrencyCode),
                ["Shipping"] = FormatAmount(shippingTotal, invoice.CurrencyCode),
                ["PaymentFee"] = FormatAmount(charges.PaymentFee, invoice.CurrencyCode),
                ["Tax"] = FormatAmount(invoice.Tax, invoice.CurrencyCode),
                ["Total"] = FormatAmount(invoice.Total, invoice.CurrencyCode),
                ["PaymentStatus"] = CsvSanitizer.EscapeCsvField(paymentStatus.Status.ToString()),
                ["OrderStatus"] = CsvSanitizer.EscapeCsvField(primaryOrder?.Status.ToString()),
                ["CustomOrderStatus"] = CsvSanitizer.EscapeCsvField(primaryOrder?.CustomOrderStatus?.Name),
                ["ItemCount"] = itemCount.ToString(CultureInfo.InvariantCulture),
                ["TrackingNumbers"] = CsvSanitizer.EscapeCsvField(trackingNumbers),
                ["BillingCountry"] = CsvSanitizer.EscapeCsvField(invoice.BillingAddress?.CountryCode),
                ["ShippingCountry"] = CsvSanitizer.EscapeCsvField(invoice.ShippingAddress?.CountryCode),
                ["PricesIncludeTax"] = invoice.PricesIncludeTax ? "true" : "false",
                ["AdjustmentsAfterTax"] = FormatAmount(charges.AdjustmentsAfterTax, invoice.CurrencyCode)
            };

            sb.AppendLine(string.Join(",", selectedColumns.Select(col => columnValues.GetValueOrDefault(col, string.Empty))));
        }

        return new RenderedDocumentResult
        {
            Content = Encoding.UTF8.GetBytes(sb.ToString()),
            ContentType = "text/csv; charset=utf-8",
            FileName = $"Orders-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv"
        };
    }

    /// <summary>
    /// Two decimals, or more when the currency has more (such as KWD).
    /// </summary>
    private static string FormatAmount(decimal amount, string? currencyCode) =>
        amount.ToString($"F{Math.Max(2, Currencies.GetDecimalPlaces(currencyCode ?? string.Empty))}", CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> ResolveCsvColumns(string? templateContent)
    {
        if (string.IsNullOrWhiteSpace(templateContent))
        {
            return DocumentTemplateTokenCatalog.StandardCsvColumns;
        }

        var canonical = DocumentTemplateTokenCatalog.StandardCsvColumns
            .ToDictionary(c => c, c => c, StringComparer.OrdinalIgnoreCase);

        var requested = templateContent
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => canonical.TryGetValue(token, out var match) ? match : null)
            .Where(match => match != null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return requested.Count > 0 ? requested : DocumentTemplateTokenCatalog.StandardCsvColumns;
    }

    private RenderedDocumentResult RenderXml(List<Invoice> invoices)
    {
        var root = new XElement("Orders",
            invoices.Select(invoice =>
            {
                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });

                var prices = ShownLinePrices.For(invoice, currencyService: null);
                var charges = ShownInvoiceCharges.For(invoice, prices, currencyService: null);
                var orders = invoice.Orders?.ToList() ?? [];
                var shippingTotal = charges.Shipping;
                var primaryOrder = orders.FirstOrDefault();

                return new XElement("Order",
                    new XElement("Id", invoice.Id),
                    new XElement("InvoiceNumber", invoice.InvoiceNumber),
                    new XElement("DateCreatedUtc", invoice.DateCreated.ToString("O", CultureInfo.InvariantCulture)),
                    new XElement("CustomerName", invoice.BillingAddress?.Name ?? string.Empty),
                    new XElement("CustomerEmail", invoice.BillingAddress?.Email ?? string.Empty),
                    new XElement("CurrencyCode", invoice.CurrencyCode),
                    new XElement("PricesIncludeTax", invoice.PricesIncludeTax),
                    new XElement("SubTotal", prices.SubTotal),
                    new XElement("Discount", prices.Discount),
                    new XElement("Shipping", shippingTotal),
                    new XElement("PaymentFee", charges.PaymentFee),
                    new XElement("Tax", invoice.Tax),
                    new XElement("AdjustmentsAfterTax", charges.AdjustmentsAfterTax),
                    new XElement("Total", invoice.Total),
                    new XElement("PaymentStatus", paymentStatus.Status.ToString()),
                    new XElement("OrderStatus", primaryOrder?.Status.ToString() ?? string.Empty),
                    new XElement("CustomOrderStatus", primaryOrder?.CustomOrderStatus?.Alias ?? string.Empty),
                    new XElement("LineItems",
                        orders.SelectMany(o => o.LineItems ?? []).Select(li =>
                            new XElement("LineItem",
                                new XElement("Sku", li.Sku ?? string.Empty),
                                new XElement("Name", li.Name ?? string.Empty),
                                new XElement("Type", li.LineItemType.ToString()),
                                new XElement("Quantity", li.Quantity),
                                new XElement("UnitAmount", prices.UnitAmount(li)),
                                new XElement("LineTotal", prices.TotalAmount(li)),
                                new XElement("TaxRate", li.TaxRate)))));
            }));

        // One character that XML cannot hold would make the export of all orders fail
        foreach (var text in root.DescendantNodes().OfType<XText>())
        {
            text.Value = XmlTextHelper.RemoveInvalidCharacters(text.Value);
        }

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
        return new RenderedDocumentResult
        {
            Content = Encoding.UTF8.GetBytes(doc.ToString()),
            ContentType = "application/xml; charset=utf-8",
            FileName = $"Orders-{DateTime.UtcNow:yyyyMMdd-HHmm}.xml"
        };
    }

    private RenderedDocumentResult RenderJson(List<Invoice> invoices)
    {
        var payload = invoices.Select(invoice =>
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var prices = ShownLinePrices.For(invoice, currencyService: null);
            var charges = ShownInvoiceCharges.For(invoice, prices, currencyService: null);
            var orders = invoice.Orders?.ToList() ?? [];
            var shippingTotal = charges.Shipping;
            var primaryOrder = orders.FirstOrDefault();

            return new
            {
                invoice.Id,
                invoice.InvoiceNumber,
                DateCreatedUtc = invoice.DateCreated,
                CustomerName = invoice.BillingAddress?.Name,
                CustomerEmail = invoice.BillingAddress?.Email,
                invoice.CurrencyCode,
                invoice.PricesIncludeTax,
                prices.SubTotal,
                prices.Discount,
                Shipping = shippingTotal,
                PaymentFee = charges.PaymentFee,
                invoice.Tax,
                charges.AdjustmentsAfterTax,
                invoice.Total,
                PaymentStatus = paymentStatus.Status.ToString(),
                OrderStatus = primaryOrder?.Status.ToString(),
                CustomOrderStatus = primaryOrder?.CustomOrderStatus?.Alias,
                BillingCountry = invoice.BillingAddress?.CountryCode,
                ShippingCountry = invoice.ShippingAddress?.CountryCode,
                LineItems = orders.SelectMany(o => o.LineItems ?? []).Select(li => new
                {
                    li.Sku,
                    li.Name,
                    Type = li.LineItemType.ToString(),
                    li.Quantity,
                    UnitAmount = prices.UnitAmount(li),
                    LineTotal = prices.TotalAmount(li),
                    li.TaxRate
                }).ToList()
            };
        }).ToList();

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new RenderedDocumentResult
        {
            Content = Encoding.UTF8.GetBytes(json),
            ContentType = "application/json; charset=utf-8",
            FileName = $"Orders-{DateTime.UtcNow:yyyyMMdd-HHmm}.json"
        };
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

        var all = await documentTemplateService.GetAllAsync(DocumentTemplateType.Export, ct) ?? [];
        return all.FindDefaultForOrders();
    }

    private static (string ContentType, string Extension) GetContentTypeAndExtension(DocumentOutputFormat format) => format switch
    {
        DocumentOutputFormat.Xml => ("application/xml; charset=utf-8", "xml"),
        DocumentOutputFormat.Json => ("application/json; charset=utf-8", "json"),
        DocumentOutputFormat.Html => ("text/html; charset=utf-8", "html"),
        DocumentOutputFormat.Pdf => ("application/pdf", "pdf"),
        _ => ("text/csv; charset=utf-8", "csv")
    };
}
