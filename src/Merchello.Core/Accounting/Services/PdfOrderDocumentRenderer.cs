using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Default PDFsharp 6.2.4 implementation of <see cref="IOrderDocumentRenderer"/>
/// for invoices, packing slips, consolidated warehouse pick lists, editable template layouts,
/// and optional Razor print views (including HTML-to-PDF conversion).
/// </summary>
public partial class PdfOrderDocumentRenderer(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPdfService pdfService,
    ICurrencyService currencyService,
    IDocumentTemplateService documentTemplateService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDocumentRazorViewRenderer? razorViewRenderer = null,
    IProductBundleService? productBundleService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMediaContentResolver? mediaContentResolver = null,
    IPaymentService? paymentService = null,
    IDocumentHtmlToPdfRenderer? htmlToPdfRenderer = null) : IOrderDocumentRenderer
{
    private const string HtmlDocumentSeparator = "\n<div style=\"page-break-after: always;\"></div>\n";

    [GeneratedRegex(@"\{\{([a-zA-Z0-9_.:-]+)\}\}", RegexOptions.Compiled)]
    private static partial Regex DocumentTokenRegex();

    [GeneratedRegex(@"\{\{block:(orderMeta|addresses|lineItems|totals|bankDetails)\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex KnownBlockPlaceholderRegex();

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IDocumentHtmlToPdfRenderer _htmlToPdfRenderer = htmlToPdfRenderer ?? new DocumentHtmlToPdfRenderer(pdfService);
    private readonly SampleDocumentFactory _sampleDocumentFactory = new();

    /// <summary>
    /// Print template and legal branding resolved inside a document's owning store scope.
    /// </summary>
    private sealed record StoreDocumentContext(
        (Guid StoreId, string? StoreKey, bool IsDefault)? ScopeTarget,
        DocumentTemplate? Template,
        string StoreName,
        string? StoreAddress,
        string? StoreEmail,
        string? StorePhone,
        string? StoreWebsiteUrl,
        byte[]? StoreLogoBytes,
        string? TaxRegistrationNumber,
        string? DocumentFooterNotes);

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

        var effectiveHidePrices = hidePrices || invoice.IsGift;
        var effectiveTemplateAlias = templateAlias ?? DocumentTemplateService.PackingSlipPdfAlias;
        var documentContext = await ResolveStoreDocumentContextAsync(
            invoice.StoreId,
            () => ResolveTemplateAsync(null, effectiveTemplateAlias, ct),
            ct);

        if (TryGetRazorHtmlViewPath(documentContext.Template) is { } htmlViewPath)
        {
            var html = await RenderViewInStoreScopeAsync(documentContext, htmlViewPath, invoice, ct);
            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(html),
                ContentType = "text/html; charset=utf-8",
                FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.html"
            };
        }

        var bundleLookup = await BuildBundleExplosionLookupAsync([invoice], ct);

        if (TryGetRazorPdfViewPath(documentContext.Template) is { } pdfViewPath)
        {
            var html = await RenderViewInStoreScopeAsync(documentContext, pdfViewPath, invoice, ct);
            var pdfSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
            using var razorPdfDoc = pdfService.CreateDocument($"Packing Slip - {invoice.InvoiceNumber}", pdfSettings.PaperSize);
            AppendCustomHtmlPdfPage(
                razorPdfDoc,
                html,
                invoice,
                order,
                warehouseNames,
                documentContext,
                effectiveHidePrices,
                defaultTitle: "PACKING SLIP",
                includeStatusStamp: false,
                bundleLookup: bundleLookup,
                scopeLineItemsToOrder: true,
                enableNativeBlocks: false);
            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(razorPdfDoc),
                ContentType = "application/pdf",
                FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.pdf"
            };
        }

        if (HasEditableTemplateContent(documentContext.Template))
        {
            if (documentContext.Template!.OutputFormat == DocumentOutputFormat.Html)
            {
                var html = BuildSanitizedHtmlDocument(
                    documentContext.Template.TemplateContent!,
                    invoice,
                    order,
                    warehouseNames,
                    documentContext,
                    effectiveHidePrices,
                    scopeLineItemsToOrder: true,
                    bundleLookup: bundleLookup);
                return new RenderedDocumentResult
                {
                    Content = Encoding.UTF8.GetBytes(html),
                    ContentType = "text/html; charset=utf-8",
                    FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.html"
                };
            }

            var pdfSettings = documentContext.Template.PdfSettings ?? new DocumentTemplatePdfSettings();
            using var customDoc = pdfService.CreateDocument($"Packing Slip - {invoice.InvoiceNumber}", pdfSettings.PaperSize);
            var withSentinels = ReplaceBlocksWithSentinels(documentContext.Template.TemplateContent!, out var sentinelPrefix);
            var resolvedContent = ResolveTemplateTokens(withSentinels, invoice, order, warehouseNames, documentContext, htmlEncodeValues: true, hidePrices: effectiveHidePrices);
            AppendCustomHtmlPdfPage(
                customDoc,
                resolvedContent,
                invoice,
                order,
                warehouseNames,
                documentContext,
                effectiveHidePrices,
                defaultTitle: "PACKING SLIP",
                includeStatusStamp: false,
                bundleLookup: bundleLookup,
                scopeLineItemsToOrder: true,
                enableNativeBlocks: true,
                blockSentinelPrefix: sentinelPrefix);
            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(customDoc),
                ContentType = "application/pdf",
                FileName = $"PackingSlip-{SanitizeFileName(invoice.InvoiceNumber)}.pdf"
            };
        }

        var slipSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        using var document = pdfService.CreateDocument($"Packing Slip - {invoice.InvoiceNumber}", slipSettings.PaperSize);
        var renderedPages = new List<(PdfPage Page, string? FooterNotes)>();
        DrawPackingSlipPage(document, invoice, order, warehouseNames, documentContext, effectiveHidePrices, renderedPages, bundleLookup);
        StampPageFooters(renderedPages, DateTime.UtcNow);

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

        // A template selected explicitly by ID is resolved (and authorized) once, under the caller's own scope.
        // Alias/default templates and the legal branding are resolved per owning store, inside that store's scope:
        // in "All Stores" mode the ambient context is anchored on a single store, which would otherwise put that
        // store's template and legal name/address on every document.
        var hasTemplateId = parameters.TemplateId is { } requestedTemplateId && requestedTemplateId != Guid.Empty;
        var templateById = hasTemplateId ? await ResolveTemplateAsync(parameters.TemplateId, null, ct) : null;

        var documentContexts = new Dictionary<Guid, StoreDocumentContext>();
        foreach (var storeId in orderedInvoices.Select(i => i.StoreId).Distinct())
        {
            documentContexts[storeId ?? Guid.Empty] = await ResolveStoreDocumentContextAsync(
                storeId,
                hasTemplateId
                    ? () => Task.FromResult(templateById)
                    : () => ResolveTemplateAsync(null, parameters.TemplateAlias, ct),
                ct);
        }

        StoreDocumentContext ContextFor(Invoice invoice) => documentContexts[invoice.StoreId ?? Guid.Empty];

        var template = ContextFor(orderedInvoices[0]).Template;
        var effectiveAlias = template?.Alias ?? DocumentTemplateService.InvoicePdfAlias;

        // 1. Optional Razor HTML print view override (OutputFormat == Html keeps raw text/html for compatibility)
        if (!parameters.ForcePdf && TryGetRazorHtmlViewPath(template) is { } batchViewPath)
        {
            var viewGroups = orderedInvoices
                .Select(invoice => (Invoice: invoice, Context: ContextFor(invoice)))
                .GroupBy(x => (
                    StoreId: x.Context.ScopeTarget?.StoreId,
                    ViewPath: TryGetRazorHtmlViewPath(x.Context.Template) ?? batchViewPath))
                .ToList();

            var htmlParts = new List<string>(viewGroups.Count);
            foreach (var viewGroup in viewGroups)
            {
                var groupInvoices = viewGroup.Select(x => x.Invoice).ToList();
                object model = orderedInvoices.Count == 1 ? groupInvoices[0] : groupInvoices;
                htmlParts.Add(await RenderViewInStoreScopeAsync(viewGroup.First().Context, viewGroup.Key.ViewPath, model, ct));
            }

            var html = string.Join(HtmlDocumentSeparator, htmlParts);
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

        var bundleLookup = await BuildBundleExplosionLookupAsync(orderedInvoices, ct);

        // 2. Optional Razor print view rendered cleanly to PDF (OutputFormat == Pdf, or ForcePdf fallback)
        if ((TryGetRazorPdfViewPath(template) ?? (parameters.ForcePdf ? TryGetRazorHtmlViewPath(template) : null)) is { } batchPdfViewPath)
        {
            var defaultPaperSize = template?.PdfSettings?.PaperSize ?? PdfPageSize.A4;
            using var razorPdfDoc = pdfService.CreateDocument(
                orderedInvoices.Count == 1
                    ? $"{template?.Name ?? "Document"} - {orderedInvoices[0].InvoiceNumber}"
                    : $"{template?.Name ?? "Documents"} ({orderedInvoices.Count})",
                defaultPaperSize);

            foreach (var invoice in orderedInvoices)
            {
                var ctx = ContextFor(invoice);
                var viewPath = TryGetRazorPdfViewPath(ctx.Template)
                    ?? (parameters.ForcePdf ? TryGetRazorHtmlViewPath(ctx.Template) : null)
                    ?? batchPdfViewPath;
                var html = await RenderViewInStoreScopeAsync(ctx, viewPath, invoice, ct);
                var isOrderScopedRazor = IsOrderScopedTemplate(ctx.Template);
                AppendCustomHtmlPdfPage(
                    razorPdfDoc,
                    html,
                    invoice,
                    invoice.Orders?.FirstOrDefault(),
                    warehouseNames,
                    ctx,
                    parameters.HidePrices || (isOrderScopedRazor && invoice.IsGift),
                    defaultTitle: ResolveDefaultDocumentTitle(ctx.Template),
                    includeStatusStamp: ctx.Template?.EntityType == DocumentEntityType.Invoice,
                    bundleLookup: bundleLookup,
                    scopeLineItemsToOrder: isOrderScopedRazor,
                    enableNativeBlocks: false);
            }

            var pdfFileName = orderedInvoices.Count == 1
                ? $"{SanitizeFileName(effectiveAlias)}-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.pdf"
                : $"{SanitizeFileName(effectiveAlias)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf";

            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(razorPdfDoc),
                ContentType = "application/pdf",
                FileName = pdfFileName
            };
        }

        // 3. Editable TemplateContent layout (rendered to real PDF or sanitized HTML)
        if (HasEditableTemplateContent(template))
        {
            var editableTemplate = template!;
            var isOrderScoped = IsOrderScopedTemplate(editableTemplate);
            var targets = isOrderScoped
                ? orderedInvoices
                    .SelectMany(inv => (inv.Orders ?? []).Count > 0
                        ? (inv.Orders ?? []).Select(ord => (Invoice: inv, Order: (Order?)ord))
                        : [(Invoice: inv, Order: (Order?)null)])
                    .ToList()
                : orderedInvoices.Select(inv => (Invoice: inv, Order: inv.Orders?.FirstOrDefault())).ToList();

            if (!parameters.ForcePdf && editableTemplate.OutputFormat == DocumentOutputFormat.Html)
            {
                var parts = targets.Select(target =>
                {
                    var ctx = ContextFor(target.Invoice);
                    var content = ctx.Template?.TemplateContent ?? editableTemplate.TemplateContent!;
                    return BuildSanitizedHtmlFragment(
                        content,
                        target.Invoice,
                        target.Order,
                        warehouseNames,
                        ctx,
                        parameters.HidePrices || (isOrderScoped && target.Invoice.IsGift),
                        scopeLineItemsToOrder: isOrderScoped,
                        bundleLookup: bundleLookup);
                });
                var combinedHtml = WrapPrintableHtmlDocument(
                    editableTemplate.Name,
                    string.Join(HtmlDocumentSeparator, parts));
                var htmlName = orderedInvoices.Count == 1
                    ? $"{SanitizeFileName(effectiveAlias)}-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.html"
                    : $"{SanitizeFileName(effectiveAlias)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.html";

                return new RenderedDocumentResult
                {
                    Content = Encoding.UTF8.GetBytes(combinedHtml),
                    ContentType = "text/html; charset=utf-8",
                    FileName = htmlName
                };
            }

            var customPaperSize = editableTemplate.PdfSettings?.PaperSize ?? PdfPageSize.A4;
            using var customDoc = pdfService.CreateDocument(
                orderedInvoices.Count == 1
                    ? $"{editableTemplate.Name} - {orderedInvoices[0].InvoiceNumber}"
                    : $"{editableTemplate.Name} ({orderedInvoices.Count})",
                customPaperSize);

            foreach (var target in targets)
            {
                var ctx = ContextFor(target.Invoice);
                var effectiveTemplate = ctx.Template ?? editableTemplate;
                var rawContent = ctx.Template?.TemplateContent ?? editableTemplate.TemplateContent!;
                var effectiveHidePrices = parameters.HidePrices || (isOrderScoped && target.Invoice.IsGift);
                var withSentinels = ReplaceBlocksWithSentinels(rawContent, out var sentinelPrefix);
                var resolvedHtml = ResolveTemplateTokens(withSentinels, target.Invoice, target.Order, warehouseNames, ctx, htmlEncodeValues: true, hidePrices: effectiveHidePrices);
                AppendCustomHtmlPdfPage(
                    customDoc,
                    resolvedHtml,
                    target.Invoice,
                    target.Order,
                    warehouseNames,
                    ctx,
                    effectiveHidePrices,
                    defaultTitle: ResolveDefaultDocumentTitle(effectiveTemplate),
                    includeStatusStamp: effectiveTemplate.EntityType == DocumentEntityType.Invoice,
                    bundleLookup: bundleLookup,
                    scopeLineItemsToOrder: isOrderScoped,
                    enableNativeBlocks: true,
                    blockSentinelPrefix: sentinelPrefix);
            }

            var customPdfName = orderedInvoices.Count == 1
                ? $"{SanitizeFileName(effectiveAlias)}-{SanitizeFileName(orderedInvoices[0].InvoiceNumber)}.pdf"
                : $"{SanitizeFileName(effectiveAlias)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf";

            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(customDoc),
                ContentType = "application/pdf",
                FileName = customPdfName
            };
        }

        // 4. Built-in Pick List PDF
        if (string.Equals(effectiveAlias, DocumentTemplateService.PickListPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            return RenderPickListPdf(orderedInvoices, warehouseNames, ContextFor, bundleLookup);
        }

        // 5. Built-in Packing Slip PDF
        if (string.Equals(effectiveAlias, DocumentTemplateService.PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            var slipPairs = orderedInvoices
                .SelectMany(inv => (inv.Orders ?? []).Select(ord => (Invoice: inv, Order: ord)))
                .ToList();

            if (slipPairs.Count == 0)
            {
                return null;
            }

            var firstSlipPaperSize = ContextFor(slipPairs[0].Invoice).Template?.PdfSettings?.PaperSize ?? PdfPageSize.A4;
            using var slipDoc = pdfService.CreateDocument("Packing Slips", firstSlipPaperSize);
            var slipPages = new List<(PdfPage Page, string? FooterNotes)>();
            for (var i = 0; i < slipPairs.Count; i++)
            {
                var slipContext = ContextFor(slipPairs[i].Invoice);
                DrawPackingSlipPage(
                    slipDoc,
                    slipPairs[i].Invoice,
                    slipPairs[i].Order,
                    warehouseNames,
                    slipContext,
                    hidePrices: parameters.HidePrices || slipPairs[i].Invoice.IsGift,
                    slipPages,
                    bundleLookup);
            }

            StampPageFooters(slipPages, DateTime.UtcNow);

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

        // 6. Default: Built-in Invoice PDF (single or multi-page batch)
        var firstInvoicePaperSize = ContextFor(orderedInvoices[0]).Template?.PdfSettings?.PaperSize ?? PdfPageSize.A4;
        using var document = pdfService.CreateDocument(
            orderedInvoices.Count == 1
                ? $"Invoice {orderedInvoices[0].InvoiceNumber}"
                : $"Invoices ({orderedInvoices.Count})",
            firstInvoicePaperSize);

        var invoicePages = new List<(PdfPage Page, string? FooterNotes)>();
        for (var i = 0; i < orderedInvoices.Count; i++)
        {
            var invoiceContext = ContextFor(orderedInvoices[i]);
            DrawInvoicePage(document, orderedInvoices[i], warehouseNames, invoiceContext, invoicePages);
        }

        StampPageFooters(invoicePages, DateTime.UtcNow);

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

    /// <inheritdoc />
    public async Task<RenderedDocumentResult?> RenderSamplePreviewAsync(
        DocumentTemplate template,
        bool hidePrices = false,
        CancellationToken ct = default)
    {
        var branding = await GetStoreBrandingAsync(ct);
        var pdfSettings = template.PdfSettings ?? new DocumentTemplatePdfSettings();
        var effectiveLogoKey = pdfSettings.ShowLogo
            ? (pdfSettings.LogoMediaKey ?? branding.LogoMediaKey)
            : null;
        var logoBytes = mediaContentResolver != null && effectiveLogoKey.HasValue
            ? await mediaContentResolver.ReadMediaBytesAsync(effectiveLogoKey, ct)
            : null;

        var currencyCode = branding.CurrencyCode;
        var symbol = currencyService.GetCurrency(currencyCode).Symbol;
        var (sampleInvoice, sampleOrder, warehouseNames) = _sampleDocumentFactory.CreateSampleInvoice(currencyCode, symbol);

        var ctx = new StoreDocumentContext(
            ScopeTarget: null,
            Template: template,
            StoreName: branding.StoreName,
            StoreAddress: branding.StoreAddress,
            StoreEmail: branding.StoreEmail,
            StorePhone: branding.StorePhone,
            StoreWebsiteUrl: branding.StoreWebsiteUrl,
            StoreLogoBytes: logoBytes,
            TaxRegistrationNumber: ResolveEffectiveTaxRegistrationNumber(pdfSettings, branding.TaxRegistrationNumber),
            DocumentFooterNotes: branding.DocumentFooterNotes);

        if (TryGetRazorHtmlViewPath(template) is { } htmlViewPath)
        {
            var html = await razorViewRenderer!.RenderAsync(htmlViewPath, sampleInvoice, ct);
            return new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes(html),
                ContentType = "text/html; charset=utf-8",
                FileName = $"Preview-{SanitizeFileName(template.Alias)}.html"
            };
        }

        if (TryGetRazorPdfViewPath(template) is { } pdfViewPath)
        {
            var html = await razorViewRenderer!.RenderAsync(pdfViewPath, sampleInvoice, ct);
            using var razorPdfDoc = pdfService.CreateDocument($"Preview - {template.Name}", pdfSettings.PaperSize);
            AppendCustomHtmlPdfPage(
                razorPdfDoc,
                html,
                sampleInvoice,
                sampleOrder,
                warehouseNames,
                ctx,
                hidePrices,
                ResolveDefaultDocumentTitle(template),
                template.EntityType == DocumentEntityType.Invoice,
                scopeLineItemsToOrder: IsOrderScopedTemplate(template),
                enableNativeBlocks: false);
            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(razorPdfDoc),
                ContentType = "application/pdf",
                FileName = $"Preview-{SanitizeFileName(template.Alias)}.pdf"
            };
        }

        if (HasEditableTemplateContent(template))
        {
            var isOrderScoped = IsOrderScopedTemplate(template);
            if (template.OutputFormat == DocumentOutputFormat.Html)
            {
                var html = BuildSanitizedHtmlDocument(
                    template.TemplateContent!,
                    sampleInvoice,
                    sampleOrder,
                    warehouseNames,
                    ctx,
                    hidePrices,
                    scopeLineItemsToOrder: isOrderScoped);
                return new RenderedDocumentResult
                {
                    Content = Encoding.UTF8.GetBytes(html),
                    ContentType = "text/html; charset=utf-8",
                    FileName = $"Preview-{SanitizeFileName(template.Alias)}.html"
                };
            }

            using var customDoc = pdfService.CreateDocument($"Preview - {template.Name}", pdfSettings.PaperSize);
            var withSentinels = ReplaceBlocksWithSentinels(template.TemplateContent!, out var sentinelPrefix);
            var resolvedHtml = ResolveTemplateTokens(withSentinels, sampleInvoice, sampleOrder, warehouseNames, ctx, htmlEncodeValues: true, hidePrices: hidePrices);
            AppendCustomHtmlPdfPage(
                customDoc,
                resolvedHtml,
                sampleInvoice,
                sampleOrder,
                warehouseNames,
                ctx,
                hidePrices,
                ResolveDefaultDocumentTitle(template),
                template.EntityType == DocumentEntityType.Invoice,
                scopeLineItemsToOrder: isOrderScoped,
                enableNativeBlocks: true,
                blockSentinelPrefix: sentinelPrefix);
            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(customDoc),
                ContentType = "application/pdf",
                FileName = $"Preview-{SanitizeFileName(template.Alias)}.pdf"
            };
        }

        if (string.Equals(template.Alias, DocumentTemplateService.PickListPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            return RenderPickListPdf([sampleInvoice], warehouseNames, _ => ctx);
        }

        if (string.Equals(template.Alias, DocumentTemplateService.PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase))
        {
            using var slipDoc = pdfService.CreateDocument($"Preview - {template.Name}", pdfSettings.PaperSize);
            var previewSlipPages = new List<(PdfPage Page, string? FooterNotes)>();
            DrawPackingSlipPage(slipDoc, sampleInvoice, sampleOrder, warehouseNames, ctx, hidePrices, previewSlipPages);
            StampPageFooters(previewSlipPages, DateTime.UtcNow);
            return new RenderedDocumentResult
            {
                Content = pdfService.SaveToBytes(slipDoc),
                ContentType = "application/pdf",
                FileName = $"Preview-{SanitizeFileName(template.Alias)}.pdf"
            };
        }

        using var invoiceDoc = pdfService.CreateDocument($"Preview - {template.Name}", pdfSettings.PaperSize);
        var previewInvoicePages = new List<(PdfPage Page, string? FooterNotes)>();
        DrawInvoicePage(invoiceDoc, sampleInvoice, warehouseNames, ctx, previewInvoicePages);
        StampPageFooters(previewInvoicePages, DateTime.UtcNow);
        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(invoiceDoc),
            ContentType = "application/pdf",
            FileName = $"Preview-{SanitizeFileName(template.Alias)}.pdf"
        };
    }

    private void AppendCustomHtmlPdfPage(
        PdfDocument document,
        string htmlContent,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        bool hidePrices,
        string defaultTitle,
        bool includeStatusStamp,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null,
        bool scopeLineItemsToOrder = false,
        bool enableNativeBlocks = true,
        string? blockSentinelPrefix = null)
    {
        var pdfSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
        var headerTitle = !string.IsNullOrWhiteSpace(pdfSettings.DocumentTitle)
            ? ResolveTemplateTokens(pdfSettings.DocumentTitle, invoice, order, warehouseNames, documentContext, htmlEncodeValues: false, hidePrices: hidePrices)
            : defaultTitle;
        var customHeader = !string.IsNullOrWhiteSpace(pdfSettings.CustomHeaderText)
            ? ResolveTemplateTokens(pdfSettings.CustomHeaderText, invoice, order, warehouseNames, documentContext, htmlEncodeValues: false, hidePrices: hidePrices)
            : null;
        var footerNotes = ResolveEffectiveFooterNotes(pdfSettings, documentContext, invoice, order, warehouseNames, hidePrices);

        var statusStamp = includeStatusStamp && pdfSettings.ShowStatusStamp
            ? ResolveInvoiceStatusStamp(invoice, currencyCode)
            : null;
        var headerBranding = new PdfHeaderBranding(
            LogoBytes: pdfSettings.ShowLogo ? documentContext.StoreLogoBytes : null,
            TaxRegistrationNumber: documentContext.TaxRegistrationNumber,
            StatusStamp: statusStamp);

        _htmlToPdfRenderer.AppendHtmlPages(document, new DocumentHtmlToPdfRequest
        {
            DocumentTitle = headerTitle,
            HeaderTitle = headerTitle,
            CompanyName = documentContext.StoreName,
            CompanyAddress = documentContext.StoreAddress,
            HeaderBranding = headerBranding,
            CustomHeaderText = customHeader,
            FooterNotes = footerNotes,
            PaperSize = pdfSettings.PaperSize,
            AccentColorHex = pdfSettings.AccentColorHex,
            HtmlContent = htmlContent,
            BlockPlaceholderTokenPrefix = blockSentinelPrefix,
            RenderNativeBlock = enableNativeBlocks
                ? (blockKey, doc, page, graphics, currentY) =>
                    RenderNativeBlockForCustomPdf(
                        blockKey,
                        doc,
                        page,
                        graphics,
                        currentY,
                        invoice,
                        order,
                        warehouseNames,
                        documentContext,
                        pdfSettings,
                        hidePrices,
                        headerTitle,
                        footerNotes,
                        scopeLineItemsToOrder,
                        bundleLookup)
                : null
        });
    }

    private (PdfPage Page, XGraphics Graphics, double NextY) RenderNativeBlockForCustomPdf(
        string blockKey,
        PdfDocument document,
        PdfPage page,
        XGraphics graphics,
        double currentY,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        DocumentTemplatePdfSettings pdfSettings,
        bool hidePrices,
        string headerTitle,
        string? footerNotes,
        bool scopeLineItemsToOrder,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup)
    {
        var leftX = pdfService.Margins.Left;
        var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
        var footerReservedHeight = pdfService.MeasureFooterHeight(graphics, page, footerNotes);
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
        var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? invoice.CurrencySymbol
            : currencyService.GetCurrency(currencyCode).Symbol;

        (PdfPage Page, XGraphics Graphics, double Y) EnsureBlockSpace(double requiredHeight)
        {
            if (currentY + requiredHeight <= page.Height.Point - footerReservedHeight)
            {
                return (page, graphics, currentY);
            }

            graphics.Dispose();
            var (nextPage, nextGfx) = pdfService.AddPage(document, pdfSettings.PaperSize);
            var contY = DrawContinuationBanner(nextGfx, nextPage, $"{headerTitle} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName);
            return (nextPage, nextGfx, contY);
        }

        switch (blockKey)
        {
            case "ordermeta":
            {
                if (!pdfSettings.ShowOrderMeta)
                {
                    return (page, graphics, currentY);
                }

                (page, graphics, currentY) = EnsureBlockSpace(68.0);
                var y = currentY;
                var rightColX = page.Width.Point - pdfService.Margins.Right - 190;
                var targetOrder = order ?? invoice.Orders?.FirstOrDefault();

                pdfService.DrawText(graphics, $"Invoice #: {invoice.InvoiceNumber}", leftX, y, pdfService.Fonts.BodyBold);
                pdfService.DrawText(graphics, $"Date: {invoice.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightColX, y);
                y += 16;

                if (!string.IsNullOrWhiteSpace(invoice.PurchaseOrder) || invoice.DueDate.HasValue)
                {
                    if (!string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
                    {
                        pdfService.DrawText(graphics, $"PO #: {invoice.PurchaseOrder}", leftX, y);
                    }
                    if (invoice.DueDate.HasValue)
                    {
                        pdfService.DrawText(graphics, $"Due Date: {invoice.DueDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightColX, y);
                    }
                    y += 16;
                }

                if (targetOrder != null)
                {
                    var hasWarehouse = warehouseNames.TryGetValue(targetOrder.WarehouseId, out var whName) && !string.IsNullOrWhiteSpace(whName);
                    var hasShipping = !string.IsNullOrWhiteSpace(targetOrder.ShippingServiceName);
                    if (hasWarehouse || hasShipping)
                    {
                        if (hasWarehouse)
                        {
                            pdfService.DrawText(graphics, $"Warehouse: {whName}", leftX, y);
                        }
                        if (hasShipping)
                        {
                            pdfService.DrawText(graphics, $"Method: {targetOrder.ShippingServiceName}", rightColX, y);
                        }
                        y += 16;
                    }

                    if (targetOrder.CustomOrderStatus != null)
                    {
                        pdfService.DrawText(graphics, $"Stage: {targetOrder.CustomOrderStatus.Name}", leftX, y);
                        y += 16;
                    }
                }

                return (page, graphics, y + 6);
            }

            case "addresses":
            {
                if (!pdfSettings.ShowAddresses)
                {
                    return (page, graphics, currentY);
                }

                var billLines = invoice.BillingAddress != null ? FormatAddressLines(invoice.BillingAddress).Count() : 0;
                var shipLines = invoice.ShippingAddress != null ? FormatAddressLines(invoice.ShippingAddress).Count() : 0;
                var estimatedHeight = 20.0 + (Math.Max(billLines, shipLines) * 14.0) + 14.0;
                (page, graphics, currentY) = EnsureBlockSpace(estimatedHeight);

                var halfWidth = printableWidth / 2.0;
                var billEndY = DrawAddressBlock(graphics, "Bill To:", invoice.BillingAddress, leftX, currentY);
                var shipHeading = IsLocalPickupDestination(invoice, order) ? "Pickup Location:" : "Ship To:";
                var shipEndY = DrawAddressBlock(graphics, shipHeading, invoice.ShippingAddress, leftX + halfWidth, currentY);
                return (page, graphics, Math.Max(billEndY, shipEndY) + 14);
            }

            case "lineitems":
            {
                var (columns, rows) = BuildCustomLineItemsTable(
                    invoice,
                    order,
                    pdfSettings,
                    currencyCode,
                    symbol,
                    printableWidth,
                    hidePrices,
                    scopeLineItemsToOrder,
                    bundleLookup);
                var (nextPage, nextGfx, nextY) = pdfService.DrawPaginatedTable(
                    document,
                    page,
                    graphics,
                    currentY,
                    columns,
                    rows,
                    leftX,
                    pdfSettings.AccentColorHex,
                    footerReservedHeight,
                    (contPage, contGfx) => DrawContinuationBanner(contGfx, contPage, $"{headerTitle} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName));
                return (nextPage, nextGfx, nextY + 10);
            }

            case "totals":
            {
                if (!pdfSettings.ShowTotals || hidePrices)
                {
                    return (page, graphics, currentY);
                }

                var creditCount = GetAppliedGiftCardOrStoreCreditPayments(invoice).Count;
                var totalsHeight = 125.0 + (creditCount > 0 ? (creditCount + 1) * 16.0 + 10.0 : 0.0);
                (page, graphics, currentY) = EnsureBlockSpace(totalsHeight);
                var nextY = DrawInvoiceTotalsBlock(graphics, page, invoice, currencyCode, symbol, currentY);
                return (page, graphics, nextY + 10);
            }

            case "bankdetails":
            {
                if (string.IsNullOrWhiteSpace(pdfSettings.BankDetails))
                {
                    return (page, graphics, currentY);
                }

                var bankLinesCount = Math.Min(8, pdfSettings.BankDetails
                    .Replace("\r\n", "\n")
                    .Replace('\r', '\n')
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Length);
                var estimatedHeight = 34.0 + (bankLinesCount * 12.0) + 10.0;
                (page, graphics, currentY) = EnsureBlockSpace(estimatedHeight);

                var nextY = DrawBankDetailsBlock(graphics, page, pdfSettings.BankDetails, leftX, currentY, pdfSettings.AccentColorHex);
                return (page, graphics, nextY + 10);
            }

            default:
                return (page, graphics, currentY);
        }
    }

    private void DrawInvoicePage(
        PdfDocument document,
        Invoice invoice,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        List<(PdfPage Page, string? FooterNotes)> renderedPages)
    {
        var pdfSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        var (page, graphics) = pdfService.AddPage(document, pdfSettings.PaperSize);
        var primaryOrder = invoice.Orders?.FirstOrDefault();
        var footerNotes = ResolveEffectiveFooterNotes(pdfSettings, documentContext, invoice, primaryOrder, warehouseNames);
        renderedPages.Add((page, footerNotes));

        try
        {
            var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
            var statusStamp = pdfSettings.ShowStatusStamp ? ResolveInvoiceStatusStamp(invoice, currencyCode) : null;
            var headerBranding = new PdfHeaderBranding(
                LogoBytes: pdfSettings.ShowLogo ? documentContext.StoreLogoBytes : null,
                TaxRegistrationNumber: documentContext.TaxRegistrationNumber,
                StatusStamp: statusStamp);

            var title = !string.IsNullOrWhiteSpace(pdfSettings.DocumentTitle)
                ? ResolveTemplateTokens(pdfSettings.DocumentTitle, invoice, primaryOrder, warehouseNames, documentContext, htmlEncodeValues: false)
                : "INVOICE";

            var y = pdfService.DrawHeader(
                graphics,
                page,
                title,
                documentContext.StoreName,
                documentContext.StoreAddress,
                headerBranding);
            y += 14;

            var leftX = pdfService.Margins.Left;
            var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
            var rightColX = page.Width.Point - pdfService.Margins.Right - 180;
            var footerReservedHeight = pdfService.MeasureFooterHeight(graphics, page, footerNotes);

            if (!string.IsNullOrWhiteSpace(pdfSettings.CustomHeaderText))
            {
                var headerText = ResolveTemplateTokens(pdfSettings.CustomHeaderText, invoice, primaryOrder, warehouseNames, documentContext, htmlEncodeValues: false);
                y = DrawSimpleWrappedText(graphics, headerText, leftX, y, printableWidth, pdfService.Fonts.Body, XBrushes.DimGray) + 10;
            }

            if (pdfSettings.ShowOrderMeta)
            {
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
                y += 20;
            }

            if (pdfSettings.ShowAddresses)
            {
                var halfWidth = printableWidth / 2.0;
                var billEndY = DrawAddressBlock(graphics, "Bill To:", invoice.BillingAddress, leftX, y);
                var shipHeading = IsLocalPickupDestination(invoice, order: null) ? "Pickup Location:" : "Ship To:";
                var shipEndY = DrawAddressBlock(graphics, shipHeading, invoice.ShippingAddress, leftX + halfWidth, y);
                y = Math.Max(billEndY, shipEndY) + 16;
            }

            var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                ? invoice.CurrencySymbol
                : currencyService.GetCurrency(currencyCode).Symbol;

            var (columns, rows) = BuildInvoiceLineItemsTable(invoice, pdfSettings, currencyCode, symbol, printableWidth, hidePrices: false);
            (page, graphics, y) = pdfService.DrawPaginatedTable(
                document,
                page,
                graphics,
                y,
                columns,
                rows,
                leftX,
                pdfSettings.AccentColorHex,
                footerReservedHeight,
                (contPage, contGfx) => DrawContinuationBanner(contGfx, contPage, $"{title} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName),
                contPage => renderedPages.Add((contPage, footerNotes)));
            y += 16;

            var appliedCreditCount = GetAppliedGiftCardOrStoreCreditPayments(invoice).Count;
            var totalsEstimatedHeight = pdfSettings.ShowTotals
                ? 120.0 + (appliedCreditCount > 0 ? (appliedCreditCount + 1) * 16.0 + 10.0 : 0.0)
                : 0.0;
            var bankLinesCount = string.IsNullOrWhiteSpace(pdfSettings.BankDetails)
                ? 0
                : Math.Min(8, pdfSettings.BankDetails.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            var bankEstimatedHeight = bankLinesCount > 0 ? 34.0 + (bankLinesCount * 12.0) : 0.0;
            var bottomBlockHeight = Math.Max(totalsEstimatedHeight, bankEstimatedHeight);

            if (bottomBlockHeight > 0 && y + bottomBlockHeight > page.Height.Point - footerReservedHeight)
            {
                graphics.Dispose();
                (page, graphics) = pdfService.AddPage(document, pdfSettings.PaperSize);
                renderedPages.Add((page, footerNotes));
                y = DrawContinuationBanner(graphics, page, $"{title} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName);
            }

            var bankStartY = y;
            if (pdfSettings.ShowTotals)
            {
                _ = DrawInvoiceTotalsBlock(graphics, page, invoice, currencyCode, symbol, y);
            }

            if (!string.IsNullOrWhiteSpace(pdfSettings.BankDetails))
            {
                var bankWidth = pdfSettings.ShowTotals ? Math.Max(180.0, printableWidth - 235.0) : printableWidth;
                _ = DrawBankDetailsBlock(graphics, page, pdfSettings.BankDetails, leftX, bankStartY, pdfSettings.AccentColorHex, bankWidth);
            }
        }
        finally
        {
            graphics.Dispose();
        }
    }

    private double DrawInvoiceTotalsBlock(
        XGraphics graphics,
        PdfPage page,
        Invoice invoice,
        string currencyCode,
        string symbol,
        double startY)
    {
        var y = startY;
        var totalsX = page.Width.Point - pdfService.Margins.Right - 220;
        var valuesX = totalsX + 130;

        var shippingTotal = (invoice.Orders ?? []).Sum(o => o.ShippingCost);
        var (effectiveSubTotal, effectiveDiscount) = ResolveReconciledSubTotalAndDiscount(invoice, currencyCode, shippingTotal);

        pdfService.DrawText(graphics, "Subtotal:", totalsX, y);
        pdfService.DrawText(graphics, FormatMoney(effectiveSubTotal, symbol, currencyCode), valuesX, y);
        y += 16;

        if (effectiveDiscount > 0m)
        {
            pdfService.DrawText(graphics, "Discount:", totalsX, y);
            pdfService.DrawText(graphics, $"-{FormatMoney(effectiveDiscount, symbol, currencyCode)}", valuesX, y);
            y += 16;
        }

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
            var taxLabel = invoice.PricesIncludeTax ? "Tax (included):" : "Tax:";
            pdfService.DrawText(graphics, taxLabel, totalsX, y);
            pdfService.DrawText(graphics, FormatMoney(invoice.Tax, symbol, currencyCode), valuesX, y);
            y += 16;
        }

        pdfService.DrawLine(graphics, y, totalsX, pdfService.Margins.Right, page);
        y += 10;

        pdfService.DrawText(graphics, "Total:", totalsX, y, pdfService.Fonts.BodyBold);
        pdfService.DrawText(graphics, $"{FormatMoney(invoice.Total, symbol, currencyCode)} {currencyCode}", valuesX, y, pdfService.Fonts.BodyBold);
        y += 16;

        var appliedCredits = GetAppliedGiftCardOrStoreCreditPayments(invoice);
        if (appliedCredits.Count > 0)
        {
            foreach (var credit in appliedCredits)
            {
                var creditLabel = !string.IsNullOrWhiteSpace(credit.PaymentMethod)
                    ? Truncate(credit.PaymentMethod, 22)
                    : "Gift Card";
                pdfService.DrawText(graphics, $"{creditLabel}:", totalsX, y);
                pdfService.DrawText(graphics, $"-{FormatMoney(credit.Amount, symbol, currencyCode)}", valuesX, y);
                y += 16;
            }

            var remainingBalance = Math.Max(0m, invoice.Total - appliedCredits.Sum(c => c.Amount));
            pdfService.DrawLine(graphics, y - 4, totalsX, pdfService.Margins.Right, page);
            y += 6;
            pdfService.DrawText(graphics, "Balance After Credit:", totalsX, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(graphics, $"{FormatMoney(remainingBalance, symbol, currencyCode)} {currencyCode}", valuesX, y, pdfService.Fonts.BodyBold);
            y += 16;
        }

        return y;
    }

    private double DrawBankDetailsBlock(
        XGraphics graphics,
        PdfPage page,
        string bankDetails,
        double leftX,
        double startY,
        string? accentColorHex,
        double? maxWidthOverride = null)
    {
        var maxWidth = maxWidthOverride ?? Math.Max(140.0, page.Width.Point - leftX - pdfService.Margins.Right);
        var lines = bankDetails
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(8)
            .ToList();

        if (lines.Count == 0)
        {
            return startY;
        }

        const double padding = 8.0;
        const double lineHeight = 12.0;
        var boxHeight = padding + 14.0 + (lines.Count * lineHeight) + padding;

        var borderColor = PdfService.TryParseHexColor(accentColorHex, out var accent)
            ? accent
            : XColors.LightGray;
        graphics.DrawRoundedRectangle(
            new XPen(borderColor, 0.7),
            new XSolidBrush(XColor.FromGrayScale(0.98)),
            leftX,
            startY - 6,
            maxWidth,
            boxHeight,
            3,
            3);

        var y = startY + 8;
        pdfService.DrawText(graphics, "Payment / Bank Details", leftX + padding, y, pdfService.Fonts.TableHeader);
        y += 14;

        foreach (var line in lines)
        {
            pdfService.DrawText(graphics, Truncate(line, 64), leftX + padding, y, pdfService.Fonts.Small, XBrushes.DimGray);
            y += lineHeight;
        }

        return startY - 6 + boxHeight + 4;
    }

    private (List<PdfTableColumn> Columns, List<string[]> Rows) BuildInvoiceLineItemsTable(
        Invoice invoice,
        DocumentTemplatePdfSettings pdfSettings,
        string currencyCode,
        string symbol,
        double printableWidth,
        bool hidePrices)
    {
        var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode);
        var specs = new List<(string Header, double Weight, PdfTextAlignment Align, Func<LineItem, string> Value)>
        {
            ("Item", 210, PdfTextAlignment.Left, li => FormatLineItemDisplayPlain(li, invoiceCulture, 48))
        };

        if (pdfSettings.ShowSkuColumn)
        {
            specs.Add(("SKU", 105, PdfTextAlignment.Left, li => Truncate(li.Sku ?? string.Empty, 20)));
        }

        if (pdfSettings.ShowQuantityColumn)
        {
            specs.Add(("Qty", 40, PdfTextAlignment.Right, li => li.Quantity.ToString(CultureInfo.InvariantCulture)));
        }

        if (!hidePrices && pdfSettings.ShowUnitPriceColumn)
        {
            specs.Add(("Unit", 75, PdfTextAlignment.Right, li => FormatMoney(prices.UnitPrice(li), symbol, currencyCode)));
        }

        if (!hidePrices && pdfSettings.ShowTaxColumn)
        {
            specs.Add(("Tax %", 50, PdfTextAlignment.Right, li => li.IsTaxable ? $"{li.TaxRate:0.##}%" : "0%"));
        }

        if (!hidePrices && pdfSettings.ShowLineTotalColumn)
        {
            specs.Add(("Total", 85, PdfTextAlignment.Right, li => FormatMoney(currencyService.Round(prices.LineTotal(li), currencyCode), symbol, currencyCode)));
        }

        var totalWeight = specs.Sum(s => s.Weight);
        var columns = specs
            .Select(s => new PdfTableColumn(s.Header, Math.Round((s.Weight / totalWeight) * printableWidth, 2), s.Align))
            .ToList();

        var rows = new List<string[]>();
        foreach (var order in invoice.Orders ?? [])
        {
            foreach (var item in (order.LineItems ?? []).Where(li => li.LineItemType != LineItemType.Discount))
            {
                rows.Add(specs.Select(s => s.Value(item)).ToArray());
            }
        }

        return (columns, rows);
    }

    private (List<PdfTableColumn> Columns, List<string[]> Rows) BuildCustomLineItemsTable(
        Invoice invoice,
        Order? order,
        DocumentTemplatePdfSettings pdfSettings,
        string currencyCode,
        string symbol,
        double printableWidth,
        bool hidePrices,
        bool scopeLineItemsToOrder,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup)
    {
        if (!scopeLineItemsToOrder || order == null)
        {
            return BuildInvoiceLineItemsTable(invoice, pdfSettings, currencyCode, symbol, printableWidth, hidePrices);
        }

        var includeUnitPrice = !hidePrices && pdfSettings.ShowUnitPriceColumn;
        var includeTax = !hidePrices && pdfSettings.ShowTaxColumn;
        var includeLineTotal = !hidePrices && pdfSettings.ShowLineTotalColumn;

        var colSpecs = new List<(string Header, double Weight, PdfTextAlignment Align)>
        {
            ("Item", 220, PdfTextAlignment.Left)
        };
        if (pdfSettings.ShowSkuColumn) colSpecs.Add(("SKU", 105, PdfTextAlignment.Left));
        if (pdfSettings.ShowQuantityColumn) colSpecs.Add(("Qty", 45, PdfTextAlignment.Right));
        if (includeUnitPrice) colSpecs.Add(("Unit", 75, PdfTextAlignment.Right));
        if (includeTax) colSpecs.Add(("Tax %", 50, PdfTextAlignment.Right));
        if (includeLineTotal) colSpecs.Add(("Total", 85, PdfTextAlignment.Right));

        var totalWeight = colSpecs.Sum(c => c.Weight);
        var columns = colSpecs
            .Select(c => new PdfTableColumn(c.Header, Math.Round((c.Weight / totalWeight) * printableWidth, 2), c.Align))
            .ToList();

        var itemList = (order.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode, itemList);
        var rows = new List<string[]>();
        foreach (var item in itemList)
        {
            var row = new List<string> { FormatLineItemDisplayPlain(item, invoiceCulture, 52) };
            if (pdfSettings.ShowSkuColumn) row.Add(Truncate(item.Sku ?? string.Empty, 22));
            if (pdfSettings.ShowQuantityColumn) row.Add(item.Quantity.ToString(CultureInfo.InvariantCulture));
            if (includeUnitPrice) row.Add(FormatMoney(prices.UnitPrice(item), symbol, currencyCode));
            if (includeTax) row.Add(item.IsTaxable ? $"{item.TaxRate:0.##}%" : "0%");
            if (includeLineTotal) row.Add(FormatMoney(currencyService.Round(prices.LineTotal(item), currencyCode), symbol, currencyCode));
            rows.Add(row.ToArray());

            if (item.ProductId.HasValue &&
                bundleLookup != null &&
                bundleLookup.TryGetValue(item.ProductId.Value, out var comps))
            {
                foreach (var comp in comps)
                {
                    var compRow = new List<string> { Truncate($"  Component: {comp.ComponentName}", 48) };
                    if (pdfSettings.ShowSkuColumn) compRow.Add(Truncate($"  > {comp.ComponentSku}", 22));
                    if (pdfSettings.ShowQuantityColumn) compRow.Add((comp.ComponentQuantityPerBundle * item.Quantity).ToString(CultureInfo.InvariantCulture));
                    if (includeUnitPrice) compRow.Add("-");
                    if (includeTax) compRow.Add("-");
                    if (includeLineTotal) compRow.Add("-");
                    rows.Add(compRow.ToArray());
                }
            }
        }

        return (columns, rows);
    }

    private (decimal EffectiveSubTotal, decimal EffectiveDiscount) ResolveReconciledSubTotalAndDiscount(
        Invoice invoice,
        string currencyCode,
        decimal shippingTotal)
    {
        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode);
        if (prices.IsMixed)
        {
            return (prices.SubTotal, prices.Discount);
        }

        var effectiveSubTotal = invoice.SubTotal;
        var effectiveDiscount = invoice.Discount;
        if (InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice) &&
            invoice.PricesIncludeTax &&
            invoice.AdjustedSubTotal < invoice.SubTotal)
        {
            var allInvoiceLines = (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []).ToList();
            var rawShippingDiscount = allInvoiceLines
                .Where(li => li.LineItemType == LineItemType.Discount && li.IsShippingDiscount())
                .Sum(li => Math.Abs(li.Amount));
            var rawPaymentFeeDiscount = allInvoiceLines
                .Where(li => li.LineItemType == LineItemType.Discount && li.IsPaymentFeeDiscount())
                .Sum(li => Math.Abs(li.Amount));
            var nonProductDiscount = Math.Min(rawPaymentFeeDiscount, invoice.Discount) +
                (shippingTotal > 0m ? Math.Min(rawShippingDiscount, Math.Max(0m, invoice.Discount - Math.Min(rawPaymentFeeDiscount, invoice.Discount))) : 0m);
            (effectiveSubTotal, effectiveDiscount) = InvoiceTaxShippingHelper.ReconcileTaxExemptGrossSubTotalAndDiscount(
                invoice.SubTotal,
                invoice.Discount,
                invoice.AdjustedSubTotal,
                nonProductDiscount,
                currencyCode,
                currencyService);
        }

        return (effectiveSubTotal, effectiveDiscount);
    }

    private void DrawPackingSlipPage(
        PdfDocument document,
        Invoice invoice,
        Order order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        bool hidePrices,
        List<(PdfPage Page, string? FooterNotes)> renderedPages,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var pdfSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        var (page, graphics) = pdfService.AddPage(document, pdfSettings.PaperSize);
        var footerNotes = ResolveEffectiveFooterNotes(pdfSettings, documentContext, invoice, order, warehouseNames, hidePrices);
        renderedPages.Add((page, footerNotes));

        try
        {
            var headerBranding = new PdfHeaderBranding(
                LogoBytes: pdfSettings.ShowLogo ? documentContext.StoreLogoBytes : null,
                TaxRegistrationNumber: documentContext.TaxRegistrationNumber);
            var title = !string.IsNullOrWhiteSpace(pdfSettings.DocumentTitle)
                ? ResolveTemplateTokens(pdfSettings.DocumentTitle, invoice, order, warehouseNames, documentContext, htmlEncodeValues: false, hidePrices: hidePrices)
                : "PACKING SLIP";

            var y = pdfService.DrawHeader(
                graphics,
                page,
                title,
                documentContext.StoreName,
                documentContext.StoreAddress,
                headerBranding);
            y += 14;

            var leftX = pdfService.Margins.Left;
            var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
            var rightColX = page.Width.Point - pdfService.Margins.Right - 200;
            var footerReservedHeight = pdfService.MeasureFooterHeight(graphics, page, footerNotes);

            if (!string.IsNullOrWhiteSpace(pdfSettings.CustomHeaderText))
            {
                var headerText = ResolveTemplateTokens(pdfSettings.CustomHeaderText, invoice, order, warehouseNames, documentContext, htmlEncodeValues: false, hidePrices: hidePrices);
                y = DrawSimpleWrappedText(graphics, headerText, leftX, y, printableWidth, pdfService.Fonts.Body, XBrushes.DimGray) + 10;
            }

            if (pdfSettings.ShowOrderMeta)
            {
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

                y += 6;
            }

            if (pdfSettings.ShowAddresses)
            {
                var shipHeading = IsLocalPickupDestination(invoice, order) ? "Pickup Location:" : "Ship To:";
                y = DrawAddressBlock(graphics, shipHeading, invoice.ShippingAddress, leftX, y) + 16;
            }

            var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
                ? invoice.CurrencyCode
                : _settings.StoreCurrencyCode;
            var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
                ? invoice.CurrencySymbol
                : currencyService.GetCurrency(currencyCode).Symbol;

            var itemList = (order.LineItems ?? [])
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                .ToList();

            var includePrices = !hidePrices && pdfSettings.ShowLineTotalColumn;
            var colSpecs = new List<(string Header, double Weight, PdfTextAlignment Align)>
            {
                ("[ ]", 32, PdfTextAlignment.Left)
            };
            if (pdfSettings.ShowSkuColumn) colSpecs.Add(("SKU", 115, PdfTextAlignment.Left));
            colSpecs.Add(("Item", 250, PdfTextAlignment.Left));
            if (pdfSettings.ShowQuantityColumn) colSpecs.Add(("Qty", 50, PdfTextAlignment.Right));
            if (includePrices) colSpecs.Add(("Total", 90, PdfTextAlignment.Right));

            var totalWeight = colSpecs.Sum(c => c.Weight);
            var columns = colSpecs
                .Select(c => new PdfTableColumn(c.Header, Math.Round((c.Weight / totalWeight) * printableWidth, 2), c.Align))
                .ToList();

            var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
            var prices = ShownLinePrices.For(invoice, currencyService, currencyCode, itemList);
            var rows = new List<string[]>();
            foreach (var item in itemList)
            {
                var row = new List<string> { "[ ]" };
                if (pdfSettings.ShowSkuColumn) row.Add(Truncate(item.Sku ?? string.Empty, 24));
                row.Add(FormatLineItemDisplayPlain(item, invoiceCulture, 55));
                if (pdfSettings.ShowQuantityColumn) row.Add(item.Quantity.ToString(CultureInfo.InvariantCulture));
                if (includePrices) row.Add(FormatMoney(currencyService.Round(prices.LineTotal(item), currencyCode), symbol, currencyCode));
                rows.Add(row.ToArray());

                if (item.ProductId.HasValue &&
                    bundleLookup != null &&
                    bundleLookup.TryGetValue(item.ProductId.Value, out var comps))
                {
                    foreach (var comp in comps)
                    {
                        var compRow = new List<string> { "[ ]" };
                        if (pdfSettings.ShowSkuColumn) compRow.Add(Truncate($"  > {comp.ComponentSku}", 24));
                        compRow.Add(Truncate($"  Component: {comp.ComponentName}", 55));
                        if (pdfSettings.ShowQuantityColumn) compRow.Add((comp.ComponentQuantityPerBundle * item.Quantity).ToString(CultureInfo.InvariantCulture));
                        if (includePrices) compRow.Add("-");
                        rows.Add(compRow.ToArray());
                    }
                }
            }

            (page, graphics, y) = pdfService.DrawPaginatedTable(
                document,
                page,
                graphics,
                y,
                columns,
                rows,
                leftX,
                pdfSettings.AccentColorHex,
                footerReservedHeight,
                (contPage, contGfx) => DrawContinuationBanner(contGfx, contPage, $"{title} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName),
                contPage => renderedPages.Add((contPage, footerNotes)));

            y += 18;
            if (y + 20 > page.Height.Point - footerReservedHeight)
            {
                graphics.Dispose();
                (page, graphics) = pdfService.AddPage(document, pdfSettings.PaperSize);
                renderedPages.Add((page, footerNotes));
                y = DrawContinuationBanner(graphics, page, $"{title} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName);
            }

            var totalUnits = itemList.Sum(li =>
                li.ProductId.HasValue && bundleLookup != null && bundleLookup.TryGetValue(li.ProductId.Value, out var comps) && comps.Count > 0
                    ? comps.Sum(c => c.ComponentQuantityPerBundle * li.Quantity)
                    : li.Quantity);
            pdfService.DrawText(graphics, $"Total Units to Pack: {totalUnits}", leftX, y, pdfService.Fonts.BodyBold);
            y += 18;

            var slipNotes = new List<(string Heading, string Body)>();
            if (invoice.IsGift)
            {
                slipNotes.Add((
                    "GIFT ORDER",
                    !string.IsNullOrWhiteSpace(invoice.GiftMessage)
                        ? invoice.GiftMessage.Trim()
                        : "This order is a gift (prices hidden)."));
            }
            if (!string.IsNullOrWhiteSpace(invoice.DeliveryInstructions))
            {
                slipNotes.Add(("DELIVERY INSTRUCTIONS", invoice.DeliveryInstructions.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(invoice.CustomerNote))
            {
                slipNotes.Add(("CUSTOMER NOTE", invoice.CustomerNote.Trim()));
            }

            foreach (var (noteHeading, noteBody) in slipNotes)
            {
                if (y + 36 > page.Height.Point - footerReservedHeight)
                {
                    graphics.Dispose();
                    (page, graphics) = pdfService.AddPage(document, pdfSettings.PaperSize);
                    renderedPages.Add((page, footerNotes));
                    y = DrawContinuationBanner(graphics, page, $"{title} — {invoice.InvoiceNumber} (continued)", documentContext.StoreName);
                }

                pdfService.DrawText(graphics, noteHeading, leftX, y, pdfService.Fonts.BodyBold);
                y += 13;
                y = DrawSimpleWrappedText(graphics, noteBody, leftX, y, printableWidth, pdfService.Fonts.Body, XBrushes.Black) + 12;
            }
        }
        finally
        {
            graphics.Dispose();
        }
    }

    private RenderedDocumentResult RenderPickListPdf(
        List<Invoice> invoices,
        Dictionary<Guid, string> warehouseNames,
        Func<Invoice, StoreDocumentContext> contextFor,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var warehouseGroups = invoices
            .SelectMany(inv => (inv.Orders ?? []).Select(ord => new { Invoice = inv, Order = ord }))
            .GroupBy(x => x.Order.WarehouseId)
            .OrderBy(g => warehouseNames.GetValueOrDefault(g.Key, "Warehouse"))
            .ToList();

        var firstSettings = contextFor(invoices[0]).Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        using var document = pdfService.CreateDocument($"Warehouse Pick List ({invoices.Count} orders)", firstSettings.PaperSize);
        var renderedPages = new List<(PdfPage Page, string? FooterNotes)>();

        for (var i = 0; i < warehouseGroups.Count; i++)
        {
            var group = warehouseGroups[i];
            var warehouseName = warehouseNames.GetValueOrDefault(group.Key, "Default Warehouse");
            var groupContexts = group.Select(x => contextFor(x.Invoice)).ToList();
            var repEntry = group.First();
            var repContext = groupContexts[0];
            var pageSettings = repContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
            var (storeName, storeAddress, storeLogoBytes, taxRegNumber, footerNotes) = ResolveSharedBranding(groupContexts);
            var rawFooter = !string.IsNullOrWhiteSpace(pageSettings.CustomFooterText)
                ? pageSettings.CustomFooterText
                : footerNotes;
            var effectiveFooter = !string.IsNullOrWhiteSpace(rawFooter)
                ? ResolveTemplateTokens(rawFooter, repEntry.Invoice, repEntry.Order, warehouseNames, repContext, htmlEncodeValues: false)
                : null;
            var (page, graphics) = pdfService.AddPage(document, pageSettings.PaperSize);
            renderedPages.Add((page, effectiveFooter));

            try
            {
                var headerBranding = new PdfHeaderBranding(
                    LogoBytes: pageSettings.ShowLogo ? storeLogoBytes : null,
                    TaxRegistrationNumber: taxRegNumber);
                var resolvedTitle = !string.IsNullOrWhiteSpace(pageSettings.DocumentTitle)
                    ? ResolveTemplateTokens(pageSettings.DocumentTitle, repEntry.Invoice, repEntry.Order, warehouseNames, repContext, htmlEncodeValues: false)
                    : null;
                var headerTitle = !string.IsNullOrWhiteSpace(resolvedTitle)
                    ? $"{resolvedTitle} - {warehouseName.ToUpperInvariant()}"
                    : $"PICK LIST - {warehouseName.ToUpperInvariant()}";

                var y = pdfService.DrawHeader(graphics, page, headerTitle, storeName, storeAddress, headerBranding);
                y += 14;

                var leftX = pdfService.Margins.Left;
                var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
                var footerReservedHeight = pdfService.MeasureFooterHeight(graphics, page, effectiveFooter);

                if (!string.IsNullOrWhiteSpace(pageSettings.CustomHeaderText))
                {
                    var headerText = ResolveTemplateTokens(pageSettings.CustomHeaderText, repEntry.Invoice, repEntry.Order, warehouseNames, repContext, htmlEncodeValues: false);
                    y = DrawSimpleWrappedText(graphics, headerText, leftX, y, printableWidth, pdfService.Fonts.Body, XBrushes.DimGray) + 10;
                }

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

                var colSpecs = new List<(string Header, double Weight, PdfTextAlignment Align)>
                {
                    ("[ ]", 30, PdfTextAlignment.Left)
                };
                if (pageSettings.ShowSkuColumn) colSpecs.Add(("SKU", 110, PdfTextAlignment.Left));
                colSpecs.Add(("Product", 215, PdfTextAlignment.Left));
                if (pageSettings.ShowQuantityColumn) colSpecs.Add(("Qty", 45, PdfTextAlignment.Right));
                colSpecs.Add(("Invoices", 115, PdfTextAlignment.Left));

                var totalWeight = colSpecs.Sum(c => c.Weight);
                var columns = colSpecs
                    .Select(c => new PdfTableColumn(c.Header, Math.Round((c.Weight / totalWeight) * printableWidth, 2), c.Align))
                    .ToList();

                var pickRows = explodedPickItems
                    .GroupBy(x => new { x.Sku, x.Name })
                    .OrderBy(g => g.Key.Sku, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(g => g.Key.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var row = new List<string> { "[ ]" };
                        if (pageSettings.ShowSkuColumn) row.Add(Truncate(g.Key.Sku, 22));
                        row.Add(Truncate(g.Key.Name, 44));
                        if (pageSettings.ShowQuantityColumn) row.Add(g.Sum(x => x.Quantity).ToString(CultureInfo.InvariantCulture));
                        row.Add(Truncate(string.Join(", ", g.Select(x => x.InvoiceNumber).Distinct()), 24));
                        return row.ToArray();
                    })
                    .ToList();

                (page, graphics, y) = pdfService.DrawPaginatedTable(
                    document,
                    page,
                    graphics,
                    y,
                    columns,
                    pickRows,
                    leftX,
                    pageSettings.AccentColorHex,
                    footerReservedHeight,
                    (contPage, contGfx) => DrawContinuationBanner(contGfx, contPage, $"{headerTitle} (continued)", storeName),
                    contPage => renderedPages.Add((contPage, effectiveFooter)));

                y += 16;
                if (y + 20 > page.Height.Point - footerReservedHeight)
                {
                    graphics.Dispose();
                    (page, graphics) = pdfService.AddPage(document, pageSettings.PaperSize);
                    renderedPages.Add((page, effectiveFooter));
                    y = DrawContinuationBanner(graphics, page, $"{headerTitle} (continued)", storeName);
                }

                var totalPickUnits = explodedPickItems.Sum(x => x.Quantity);
                pdfService.DrawText(graphics, $"Total Units to Pick: {totalPickUnits}", leftX, y, pdfService.Fonts.BodyBold);
            }
            finally
            {
                graphics.Dispose();
            }
        }

        StampPageFooters(renderedPages, DateTime.UtcNow);

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = $"PickList-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf"
        };
    }

    private double DrawContinuationBanner(XGraphics graphics, PdfPage page, string heading, string companyName)
    {
        var y = pdfService.Margins.Top;
        var leftX = pdfService.Margins.Left;
        var contentWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
        var rightWidth = graphics.MeasureString(companyName, pdfService.Fonts.Small).Width;
        var maxHeadingWidth = Math.Max(120.0, contentWidth - rightWidth - 16.0);

        pdfService.DrawText(graphics, companyName, page.Width.Point - pdfService.Margins.Right - rightWidth, y, pdfService.Fonts.Small, XBrushes.DimGray);
        var nextY = pdfService.DrawWrappedText(graphics, heading, leftX, y, maxHeadingWidth, pdfService.Fonts.BodyBold, XBrushes.Black, lineHeight: 14.0);
        var lineY = Math.Max(nextY, y + 10) + 4;
        pdfService.DrawLine(graphics, lineY, pdfService.Margins.Left, pdfService.Margins.Right, page);
        return lineY + 14;
    }

    private void StampPageFooters(List<(PdfPage Page, string? FooterNotes)> renderedPages, DateTime generatedUtc)
    {
        var totalPages = Math.Max(1, renderedPages.Count);
        for (var i = 0; i < renderedPages.Count; i++)
        {
            var (page, footerNotes) = renderedPages[i];
            using var footerGfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            pdfService.DrawFooter(footerGfx, page, i + 1, totalPages, generatedUtc, footerNotes);
        }
    }

    private double DrawSimpleWrappedText(
        XGraphics graphics,
        string text,
        double leftX,
        double startY,
        double maxWidth,
        XFont font,
        XBrush brush)
    {
        var y = startY;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var rawLine in lines)
        {
            var remaining = rawLine.Trim();
            if (remaining.Length == 0)
            {
                y += 10;
                continue;
            }

            while (remaining.Length > 0)
            {
                if (graphics.MeasureString(remaining, font).Width <= maxWidth)
                {
                    pdfService.DrawText(graphics, remaining, leftX, y, font, brush);
                    y += 14;
                    break;
                }

                var cut = remaining.Length;
                while (cut > 1 && graphics.MeasureString(remaining[..cut], font).Width > maxWidth)
                {
                    cut--;
                }

                var spaceIdx = remaining.LastIndexOf(' ', Math.Min(cut, remaining.Length - 1));
                if (spaceIdx > 0)
                {
                    cut = spaceIdx;
                }

                pdfService.DrawText(graphics, remaining[..cut].TrimEnd(), leftX, y, font, brush);
                y += 14;
                remaining = remaining[cut..].TrimStart();
            }
        }

        return y;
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

    private string BuildSanitizedHtmlDocument(
        string templateContent,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        bool hidePrices,
        bool scopeLineItemsToOrder = false,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var fragment = BuildSanitizedHtmlFragment(
            templateContent,
            invoice,
            order,
            warehouseNames,
            documentContext,
            hidePrices,
            scopeLineItemsToOrder,
            bundleLookup);
        return WrapPrintableHtmlDocument(ResolveDefaultDocumentTitle(documentContext.Template), fragment);
    }

    private string BuildSanitizedHtmlFragment(
        string templateContent,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        bool hidePrices,
        bool scopeLineItemsToOrder = false,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var pdfSettings = documentContext.Template?.PdfSettings ?? new DocumentTemplatePdfSettings();
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
        var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? invoice.CurrencySymbol
            : currencyService.GetCurrency(currencyCode).Symbol;

        // Replace template-authored {{block:...}} placeholders with a per-render cryptographic sentinel BEFORE
        // resolving shopper-controlled tokens so untrusted fields containing "{{block:totals}}" render literally.
        var withSentinels = ReplaceBlocksWithSentinels(templateContent, out var sentinelPrefix);
        var resolved = ResolveTemplateTokens(withSentinels, invoice, order, warehouseNames, documentContext, htmlEncodeValues: true, hidePrices: hidePrices);
        var sanitized = _htmlToPdfRenderer.SanitizePrintHtml(resolved);

        // Expand sentinel markers into clean sanitized HTML fragments
        sanitized = sanitized
            .Replace($"{sentinelPrefix}ordermeta_END", BuildOrderMetaHtmlBlock(invoice, order, warehouseNames, pdfSettings), StringComparison.OrdinalIgnoreCase)
            .Replace($"{sentinelPrefix}addresses_END", BuildAddressesHtmlBlock(invoice, order, pdfSettings), StringComparison.OrdinalIgnoreCase)
            .Replace($"{sentinelPrefix}lineitems_END", BuildLineItemsHtmlBlock(invoice, order, pdfSettings, currencyCode, symbol, hidePrices, scopeLineItemsToOrder, bundleLookup), StringComparison.OrdinalIgnoreCase)
            .Replace($"{sentinelPrefix}totals_END", BuildTotalsHtmlBlock(invoice, pdfSettings, currencyCode, symbol, hidePrices), StringComparison.OrdinalIgnoreCase)
            .Replace($"{sentinelPrefix}bankdetails_END", BuildBankDetailsHtmlBlock(pdfSettings), StringComparison.OrdinalIgnoreCase);

        return sanitized;
    }

    private static string ReplaceBlocksWithSentinels(string templateContent, out string sentinelPrefix)
    {
        sentinelPrefix = $"MERCHELLO_BLK_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}_";
        var prefix = sentinelPrefix;
        return KnownBlockPlaceholderRegex().Replace(
            templateContent,
            match => $"{prefix}{match.Groups[1].Value.ToLowerInvariant()}_END");
    }

    private static bool IsOrderScopedTemplate(DocumentTemplate? template) =>
        template != null && (
            string.Equals(template.Alias, DocumentTemplateService.PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase) ||
            template.EntityType == DocumentEntityType.Order);

    private static string BuildOrderMetaHtmlBlock(
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        DocumentTemplatePdfSettings pdfSettings)
    {
        if (!pdfSettings.ShowOrderMeta) return string.Empty;

        var targetOrder = order ?? invoice.Orders?.FirstOrDefault();
        var sb = new StringBuilder();
        sb.Append("<div class=\"cols order-meta\">");
        sb.Append("<div class=\"col\">");
        sb.Append($"<p><strong>Invoice #:</strong> {WebUtility.HtmlEncode(invoice.InvoiceNumber)}");
        if (!string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
        {
            sb.Append($"<br/><strong>PO #:</strong> {WebUtility.HtmlEncode(invoice.PurchaseOrder)}");
        }
        if (targetOrder != null && warehouseNames.TryGetValue(targetOrder.WarehouseId, out var whName) && !string.IsNullOrWhiteSpace(whName))
        {
            sb.Append($"<br/><strong>Warehouse:</strong> {WebUtility.HtmlEncode(whName)}");
        }
        if (targetOrder?.CustomOrderStatus != null)
        {
            sb.Append($"<br/><strong>Stage:</strong> {WebUtility.HtmlEncode(targetOrder.CustomOrderStatus.Name)}");
        }
        sb.Append("</p></div>");

        sb.Append("<div class=\"col\">");
        sb.Append($"<p><strong>Date:</strong> {WebUtility.HtmlEncode(invoice.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}");
        if (invoice.DueDate.HasValue)
        {
            sb.Append($"<br/><strong>Due Date:</strong> {WebUtility.HtmlEncode(invoice.DueDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}");
        }
        if (!string.IsNullOrWhiteSpace(targetOrder?.ShippingServiceName))
        {
            sb.Append($"<br/><strong>Method:</strong> {WebUtility.HtmlEncode(targetOrder.ShippingServiceName)}");
        }
        sb.Append("</p></div></div>");
        return sb.ToString();
    }

    private static string WrapPrintableHtmlDocument(string title, string bodyFragment)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        return $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"/><title>{safeTitle}</title><style>body{{font-family:system-ui,-apple-system,sans-serif;color:#111;margin:24px;line-height:1.5;}}table{{width:100%;border-collapse:collapse;margin:12px 0;}}th,td{{padding:8px;border-bottom:1px solid #e5e7eb;text-align:left;}}th{{background:#f3f4f6;font-weight:600;}}.num{{text-align:right;}}.cols{{display:flex;gap:32px;margin:12px 0;}}.col{{flex:1;}}.bank-box{{border:1px solid #d1d5db;border-radius:4px;padding:12px;background:#f9fafb;margin:12px 0;}}</style></head><body>{bodyFragment}</body></html>";
    }

    private static string BuildAddressesHtmlBlock(Invoice invoice, Order? order, DocumentTemplatePdfSettings pdfSettings)
    {
        if (!pdfSettings.ShowAddresses) return string.Empty;

        static string FormatBlock(string heading, Address? addr)
        {
            if (addr == null) return $"<div class=\"col\"><strong>{WebUtility.HtmlEncode(heading)}</strong></div>";
            var lines = string.Join("<br/>", FormatAddressLines(addr).Select(WebUtility.HtmlEncode));
            return $"<div class=\"col\"><strong>{WebUtility.HtmlEncode(heading)}</strong><p>{lines}</p></div>";
        }

        var shipHeading = IsLocalPickupDestination(invoice, order) ? "Pickup Location" : "Ship To";
        return $"<div class=\"cols\">{FormatBlock("Bill To", invoice.BillingAddress)}{FormatBlock(shipHeading, invoice.ShippingAddress)}</div>";
    }

    private string BuildLineItemsHtmlBlock(
        Invoice invoice,
        Order? order,
        DocumentTemplatePdfSettings pdfSettings,
        string currencyCode,
        string symbol,
        bool hidePrices,
        bool scopeLineItemsToOrder = false,
        Dictionary<Guid, List<BundleExplosionLine>>? bundleLookup = null)
    {
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr><th>Item</th>");
        if (pdfSettings.ShowSkuColumn) sb.Append("<th>SKU</th>");
        if (pdfSettings.ShowQuantityColumn) sb.Append("<th class=\"num\">Qty</th>");
        if (!hidePrices && pdfSettings.ShowUnitPriceColumn) sb.Append("<th class=\"num\">Unit</th>");
        if (!hidePrices && pdfSettings.ShowTaxColumn) sb.Append("<th class=\"num\">Tax %</th>");
        if (!hidePrices && pdfSettings.ShowLineTotalColumn) sb.Append("<th class=\"num\">Total</th>");
        sb.Append("</tr></thead><tbody>");

        IEnumerable<Order> sourceOrders = scopeLineItemsToOrder && order != null
            ? [order]
            : (invoice.Orders ?? []);

        var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode, sourceOrders.SelectMany(o => o.LineItems ?? []));
        foreach (var sourceOrder in sourceOrders)
        {
            var items = scopeLineItemsToOrder
                ? (sourceOrder.LineItems ?? []).Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                : (sourceOrder.LineItems ?? []).Where(li => li.LineItemType != LineItemType.Discount);

            foreach (var item in items)
            {
                sb.Append($"<tr><td>{FormatLineItemDisplayHtml(item, invoiceCulture)}</td>");
                if (pdfSettings.ShowSkuColumn) sb.Append($"<td>{WebUtility.HtmlEncode(item.Sku ?? string.Empty)}</td>");
                if (pdfSettings.ShowQuantityColumn) sb.Append($"<td class=\"num\">{item.Quantity}</td>");
                if (!hidePrices && pdfSettings.ShowUnitPriceColumn) sb.Append($"<td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(prices.UnitPrice(item), symbol, currencyCode))}</td>");
                if (!hidePrices && pdfSettings.ShowTaxColumn) sb.Append($"<td class=\"num\">{(item.IsTaxable ? $"{item.TaxRate:0.##}%" : "0%")}</td>");
                if (!hidePrices && pdfSettings.ShowLineTotalColumn) sb.Append($"<td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(currencyService.Round(prices.LineTotal(item), currencyCode), symbol, currencyCode))}</td>");
                sb.Append("</tr>");

                if (scopeLineItemsToOrder &&
                    item.ProductId.HasValue &&
                    bundleLookup != null &&
                    bundleLookup.TryGetValue(item.ProductId.Value, out var comps))
                {
                    foreach (var comp in comps)
                    {
                        sb.Append($"<tr><td>&nbsp;&nbsp;Component: {WebUtility.HtmlEncode(comp.ComponentName)}</td>");
                        if (pdfSettings.ShowSkuColumn) sb.Append($"<td>&nbsp;&nbsp;&gt; {WebUtility.HtmlEncode(comp.ComponentSku)}</td>");
                        if (pdfSettings.ShowQuantityColumn) sb.Append($"<td class=\"num\">{(long)comp.ComponentQuantityPerBundle * item.Quantity}</td>");
                        if (!hidePrices && pdfSettings.ShowUnitPriceColumn) sb.Append("<td class=\"num\">-</td>");
                        if (!hidePrices && pdfSettings.ShowTaxColumn) sb.Append("<td class=\"num\">-</td>");
                        if (!hidePrices && pdfSettings.ShowLineTotalColumn) sb.Append("<td class=\"num\">-</td>");
                        sb.Append("</tr>");
                    }
                }
            }
        }

        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private string BuildTotalsHtmlBlock(
        Invoice invoice,
        DocumentTemplatePdfSettings pdfSettings,
        string currencyCode,
        string symbol,
        bool hidePrices)
    {
        if (!pdfSettings.ShowTotals || hidePrices) return string.Empty;
        var shippingTotal = (invoice.Orders ?? []).Sum(o => o.ShippingCost);
        var (effectiveSubTotal, effectiveDiscount) = ResolveReconciledSubTotalAndDiscount(invoice, currencyCode, shippingTotal);
        var sb = new StringBuilder();
        sb.Append("<table><tbody>");
        sb.Append($"<tr><td>Subtotal</td><td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(effectiveSubTotal, symbol, currencyCode))}</td></tr>");
        if (effectiveDiscount > 0m) sb.Append($"<tr><td>Discount</td><td class=\"num\">-{WebUtility.HtmlEncode(FormatMoney(effectiveDiscount, symbol, currencyCode))}</td></tr>");
        if (shippingTotal > 0m) sb.Append($"<tr><td>Shipping</td><td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(shippingTotal, symbol, currencyCode))}</td></tr>");
        if (invoice.PaymentFee is > 0m) sb.Append($"<tr><td>Payment Fee</td><td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(invoice.PaymentFee.Value, symbol, currencyCode))}</td></tr>");
        if (invoice.Tax > 0m)
        {
            var taxLabel = invoice.PricesIncludeTax ? "Tax (included)" : "Tax";
            sb.Append($"<tr><td>{taxLabel}</td><td class=\"num\">{WebUtility.HtmlEncode(FormatMoney(invoice.Tax, symbol, currencyCode))}</td></tr>");
        }
        sb.Append($"<tr><td><strong>Total</strong></td><td class=\"num\"><strong>{WebUtility.HtmlEncode(FormatMoney(invoice.Total, symbol, currencyCode))} {WebUtility.HtmlEncode(currencyCode)}</strong></td></tr>");

        var appliedCredits = GetAppliedGiftCardOrStoreCreditPayments(invoice);
        if (appliedCredits.Count > 0)
        {
            foreach (var credit in appliedCredits)
            {
                var creditLabel = !string.IsNullOrWhiteSpace(credit.PaymentMethod)
                    ? credit.PaymentMethod
                    : "Gift Card / Store Credit";
                sb.Append($"<tr><td>{WebUtility.HtmlEncode(creditLabel)}</td><td class=\"num\">-{WebUtility.HtmlEncode(FormatMoney(credit.Amount, symbol, currencyCode))}</td></tr>");
            }

            var remainingBalance = Math.Max(0m, invoice.Total - appliedCredits.Sum(c => c.Amount));
            sb.Append($"<tr><td><strong>Balance After Credit</strong></td><td class=\"num\"><strong>{WebUtility.HtmlEncode(FormatMoney(remainingBalance, symbol, currencyCode))} {WebUtility.HtmlEncode(currencyCode)}</strong></td></tr>");
        }
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private static string BuildBankDetailsHtmlBlock(DocumentTemplatePdfSettings pdfSettings)
    {
        if (string.IsNullOrWhiteSpace(pdfSettings.BankDetails)) return string.Empty;
        var lines = string.Join("<br/>", pdfSettings.BankDetails.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(WebUtility.HtmlEncode));
        return $"<div class=\"bank-box\"><strong>Payment / Bank Details</strong><p>{lines}</p></div>";
    }

    private string ResolveTemplateTokens(
        string template,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        StoreDocumentContext documentContext,
        bool htmlEncodeValues,
        bool hidePrices = false)
    {
        if (string.IsNullOrEmpty(template))
        {
            return string.Empty;
        }

        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? invoice.CurrencyCode : _settings.StoreCurrencyCode;
        var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? invoice.CurrencySymbol
            : currencyService.GetCurrency(currencyCode).Symbol;
        var shippingTotal = (invoice.Orders ?? []).Sum(o => o.ShippingCost);
        var (effectiveSubTotal, effectiveDiscount) = ResolveReconciledSubTotalAndDiscount(invoice, currencyCode, shippingTotal);
        var primaryOrder = order ?? invoice.Orders?.FirstOrDefault();
        var totalUnits = (primaryOrder?.LineItems ?? (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []))
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .Sum(li => li.Quantity);
        var warehouseName = primaryOrder != null && warehouseNames.TryGetValue(primaryOrder.WarehouseId, out var wh)
            ? wh
            : string.Empty;
        var statusLabel = ResolveInvoiceStatusStamp(invoice, currencyCode).Label;
        var pdfSettings = documentContext.Template?.PdfSettings;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["store.name"] = documentContext.StoreName,
            ["store.address"] = documentContext.StoreAddress ?? string.Empty,
            ["store.email"] = documentContext.StoreEmail ?? string.Empty,
            ["store.phone"] = documentContext.StorePhone ?? string.Empty,
            ["store.websiteUrl"] = documentContext.StoreWebsiteUrl ?? string.Empty,
            ["store.taxRegistrationNumber"] = documentContext.TaxRegistrationNumber ?? string.Empty,
            ["invoice.invoiceNumber"] = invoice.InvoiceNumber,
            ["invoice.dateCreated"] = invoice.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["invoice.dueDate"] = invoice.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            ["invoice.purchaseOrder"] = invoice.PurchaseOrder ?? string.Empty,
            ["invoice.customerNote"] = invoice.CustomerNote ?? string.Empty,
            ["invoice.deliveryInstructions"] = invoice.DeliveryInstructions ?? string.Empty,
            ["invoice.isGift"] = invoice.IsGift ? "Yes" : "No",
            ["invoice.giftMessage"] = invoice.IsGift ? (invoice.GiftMessage ?? string.Empty) : string.Empty,
            ["invoice.currencyCode"] = currencyCode,
            ["invoice.subTotal"] = hidePrices ? string.Empty : FormatMoney(effectiveSubTotal, symbol, currencyCode),
            ["invoice.discount"] = hidePrices ? string.Empty : FormatMoney(effectiveDiscount, symbol, currencyCode),
            ["invoice.shipping"] = hidePrices ? string.Empty : FormatMoney(shippingTotal, symbol, currencyCode),
            ["invoice.paymentFee"] = hidePrices ? string.Empty : FormatMoney(invoice.PaymentFee ?? 0m, symbol, currencyCode),
            ["invoice.tax"] = hidePrices ? string.Empty : FormatMoney(invoice.Tax, symbol, currencyCode),
            ["invoice.total"] = hidePrices ? string.Empty : $"{FormatMoney(invoice.Total, symbol, currencyCode)} {currencyCode}",
            ["invoice.paymentStatus"] = statusLabel,
            ["customer.name"] = invoice.BillingAddress?.Name ?? string.Empty,
            ["customer.email"] = invoice.BillingAddress?.Email ?? string.Empty,
            ["customer.company"] = invoice.BillingAddress?.Company ?? string.Empty,
            ["customer.phone"] = invoice.BillingAddress?.Phone ?? string.Empty,
            ["order.warehouseName"] = warehouseName,
            ["order.shippingMethod"] = primaryOrder?.ShippingServiceName ?? string.Empty,
            ["order.status"] = primaryOrder?.Status.ToString() ?? string.Empty,
            ["order.customStatus"] = primaryOrder?.CustomOrderStatus?.Name ?? string.Empty,
            ["order.totalUnits"] = totalUnits.ToString(CultureInfo.InvariantCulture),
            ["template.bankDetails"] = pdfSettings?.BankDetails ?? string.Empty
        };

        return DocumentTokenRegex().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            // Preserve {{block:...}} placeholders for native PDF or HTML block rendering
            if (key.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            if (!values.TryGetValue(key, out var val))
            {
                return match.Value;
            }

            return htmlEncodeValues ? WebUtility.HtmlEncode(val) : val;
        });
    }

    private string? ResolveEffectiveFooterNotes(
        DocumentTemplatePdfSettings pdfSettings,
        StoreDocumentContext documentContext,
        Invoice invoice,
        Order? order,
        Dictionary<Guid, string> warehouseNames,
        bool hidePrices = false)
    {
        var rawFooter = !string.IsNullOrWhiteSpace(pdfSettings.CustomFooterText)
            ? pdfSettings.CustomFooterText
            : documentContext.DocumentFooterNotes;

        if (string.IsNullOrWhiteSpace(rawFooter))
        {
            return null;
        }

        return ResolveTemplateTokens(rawFooter, invoice, order, warehouseNames, documentContext, htmlEncodeValues: false, hidePrices: hidePrices);
    }

    private static bool IsLocalPickupDestination(Invoice invoice, Order? order)
    {
        if (order != null)
        {
            return order.FulfillmentType == ShipmentType.LocalPickup;
        }

        var orders = invoice.Orders?.ToList();
        return orders is { Count: > 0 } && orders.All(o => o.FulfillmentType == ShipmentType.LocalPickup);
    }

    private static List<Payment> GetAppliedGiftCardOrStoreCreditPayments(Invoice invoice) =>
        (invoice.Payments ?? [])
            .Where(p => p.PaymentType == PaymentType.Payment &&
                        p.PaymentSuccess &&
                        p.CaptureStatus != PaymentCaptureStatus.Voided &&
                        string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase) &&
                        p.Amount > 0m)
            .ToList();

    private static string FormatLineItemDisplayPlain(LineItem item, CultureInfo culture, int maxTitleLength)
    {
        var rootName = item.GetProductRootName();
        var title = !string.IsNullOrWhiteSpace(rootName) ? rootName : (item.Name ?? "Item");
        var lines = new List<string> { Truncate(title, maxTitleLength) };

        var options = item.GetSelectedOptions();
        if (options.Count > 0)
        {
            lines.Add(options.FormatOptionsCommaSeparated());
        }

        var customProperties = item.GetCustomProperties();
        foreach (var prop in customProperties)
        {
            var key = FormatCustomPropertyKey(prop.Key);
            var val = FormatCustomPropertyValue(prop.Value);
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
            {
                lines.Add($"{key}: {val}");
            }
        }

        var backorderNote = item.GetBackorderOrPreOrderNote(culture);
        if (!string.IsNullOrWhiteSpace(backorderNote))
        {
            lines.Add(backorderNote);
        }

        return string.Join('\n', lines);
    }

    private static string FormatLineItemDisplayHtml(LineItem item, CultureInfo culture)
    {
        var rootName = item.GetProductRootName();
        var title = !string.IsNullOrWhiteSpace(rootName) ? rootName : (item.Name ?? "Item");
        var sb = new StringBuilder();
        sb.Append(WebUtility.HtmlEncode(title));

        var options = item.GetSelectedOptions();
        if (options.Count > 0)
        {
            sb.Append($"<div style=\"font-size:12px;color:#555;\">{WebUtility.HtmlEncode(options.FormatOptionsCommaSeparated())}</div>");
        }

        var customProperties = item.GetCustomProperties();
        foreach (var prop in customProperties)
        {
            var key = FormatCustomPropertyKey(prop.Key);
            var val = FormatCustomPropertyValue(prop.Value);
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
            {
                sb.Append($"<div style=\"font-size:12px;color:#555;\">{WebUtility.HtmlEncode(key)}: {WebUtility.HtmlEncode(val)}</div>");
            }
        }

        var backorderNote = item.GetBackorderOrPreOrderNote(culture);
        if (!string.IsNullOrWhiteSpace(backorderNote))
        {
            sb.Append($"<div style=\"font-size:12px;color:#8a6500;font-weight:600;\">{WebUtility.HtmlEncode(backorderNote)}</div>");
        }

        return sb.ToString();
    }

    private static string FormatCustomPropertyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var normalized = Regex.Replace(key.Trim(), @"[_-]+", " ");
        normalized = Regex.Replace(normalized, @"([a-z0-9])([A-Z])", "$1 $2");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        return string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..] : string.Empty)));
    }

    private static string FormatCustomPropertyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("merchello-upload:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = trimmed.Split(':', 3);
            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                var fileName = Path.GetFileName(parts[2].Trim());
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    return fileName;
                }
            }

            return "Uploaded file";
        }

        var hashMatch = Regex.Match(trimmed, @"^[0-9a-fA-F]{32}(?:\.([a-zA-Z0-9]{1,8}))?$");
        if (hashMatch.Success)
        {
            var ext = hashMatch.Groups[1].Value;
            return !string.IsNullOrWhiteSpace(ext)
                ? $"Uploaded file ({ext.ToUpperInvariant()})"
                : "Uploaded file";
        }

        return trimmed;
    }

    private static string? ResolveEffectiveTaxRegistrationNumber(
        DocumentTemplatePdfSettings? pdfSettings,
        string? storeTaxRegistrationNumber)
    {
        if (pdfSettings is { ShowTaxRegistrationNumber: false })
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(pdfSettings?.TaxRegistrationNumber)
            ? pdfSettings.TaxRegistrationNumber.Trim()
            : storeTaxRegistrationNumber;
    }

    private static string ResolveDefaultDocumentTitle(DocumentTemplate? template)
    {
        if (template == null) return "INVOICE";
        if (string.Equals(template.Alias, DocumentTemplateService.PackingSlipPdfAlias, StringComparison.OrdinalIgnoreCase)) return "PACKING SLIP";
        if (string.Equals(template.Alias, DocumentTemplateService.PickListPdfAlias, StringComparison.OrdinalIgnoreCase)) return "PICK LIST";
        if (string.Equals(template.Alias, DocumentTemplateService.InvoicePdfAlias, StringComparison.OrdinalIgnoreCase)) return "INVOICE";
        return string.IsNullOrWhiteSpace(template.Name) ? "DOCUMENT" : template.Name.Trim().ToUpperInvariant();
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

    private async Task<StoreDocumentContext> ResolveStoreDocumentContextAsync(
        Guid? entityStoreId,
        Func<Task<DocumentTemplate?>> resolveTemplate,
        CancellationToken ct)
    {
        var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(entityStoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(scopeTarget);

        var template = await resolveTemplate();
        var pdfSettings = template?.PdfSettings;
        var branding = await GetStoreBrandingAsync(ct);

        var effectiveLogoKey = pdfSettings is { ShowLogo: false }
            ? null
            : (pdfSettings?.LogoMediaKey ?? branding.LogoMediaKey);
        var logoBytes = mediaContentResolver != null && effectiveLogoKey.HasValue
            ? await mediaContentResolver.ReadMediaBytesAsync(effectiveLogoKey, ct)
            : null;

        return new StoreDocumentContext(
            scopeTarget,
            template,
            branding.StoreName,
            branding.StoreAddress,
            branding.StoreEmail,
            branding.StorePhone,
            branding.StoreWebsiteUrl,
            logoBytes,
            ResolveEffectiveTaxRegistrationNumber(pdfSettings, branding.TaxRegistrationNumber),
            branding.DocumentFooterNotes);
    }

    private async Task<string> RenderViewInStoreScopeAsync(
        StoreDocumentContext documentContext,
        string viewPath,
        object model,
        CancellationToken ct)
    {
        using var storeScope = storeContext.BeginResolvedStoreScope(documentContext.ScopeTarget);
        return await razorViewRenderer!.RenderAsync(viewPath, model, ct);
    }

    private string? TryGetRazorHtmlViewPath(DocumentTemplate? template) =>
        razorViewRenderer != null &&
        template is { OutputFormat: DocumentOutputFormat.Html } &&
        !string.IsNullOrWhiteSpace(template.ViewPath)
            ? template.ViewPath
            : null;

    private string? TryGetRazorPdfViewPath(DocumentTemplate? template) =>
        razorViewRenderer != null &&
        template is { OutputFormat: DocumentOutputFormat.Pdf } &&
        !string.IsNullOrWhiteSpace(template.ViewPath)
            ? template.ViewPath
            : null;

    private static bool HasEditableTemplateContent(DocumentTemplate? template) =>
        template != null &&
        template.TemplateType == DocumentTemplateType.Print &&
        string.IsNullOrWhiteSpace(template.ViewPath) &&
        !string.IsNullOrWhiteSpace(template.TemplateContent);

    private static (string StoreName, string? StoreAddress, byte[]? LogoBytes, string? TaxRegistrationNumber, string? FooterNotes) ResolveSharedBranding(
        IEnumerable<StoreDocumentContext> contexts)
    {
        var contextList = contexts.ToList();
        var distinctStores = contextList
            .Select(c => (c.StoreName, c.StoreAddress, c.TaxRegistrationNumber, c.DocumentFooterNotes))
            .Distinct()
            .ToList();
        if (distinctStores.Count == 1)
        {
            var first = contextList[0];
            return (first.StoreName, first.StoreAddress, first.StoreLogoBytes, first.TaxRegistrationNumber, first.DocumentFooterNotes);
        }

        return (string.Join(" / ", distinctStores.Select(b => b.StoreName).Distinct()), null, null, null, null);
    }

    private PdfStatusStamp ResolveInvoiceStatusStamp(Invoice invoice, string currencyCode)
    {
        if (invoice.IsCancelled)
        {
            return new PdfStatusStamp("CANCELLED", PdfStatusStampTone.Neutral);
        }

        InvoicePaymentStatus status;
        if (paymentService != null)
        {
            status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = currencyCode
            }).Status;
        }
        else
        {
            var netPaid = (invoice.Payments ?? [])
                .Where(p => p.PaymentSuccess)
                .Sum(p => p.PaymentType == PaymentType.Payment ? p.Amount : -Math.Abs(p.Amount));
            status = netPaid >= invoice.Total && invoice.Total > 0m
                ? InvoicePaymentStatus.Paid
                : netPaid > 0m
                    ? InvoicePaymentStatus.PartiallyPaid
                    : InvoicePaymentStatus.Unpaid;
        }

        return status switch
        {
            InvoicePaymentStatus.Paid => new PdfStatusStamp("PAID", PdfStatusStampTone.Positive),
            InvoicePaymentStatus.PartiallyPaid => new PdfStatusStamp("PARTIALLY PAID", PdfStatusStampTone.Warning),
            InvoicePaymentStatus.Authorized => new PdfStatusStamp("AUTHORIZED", PdfStatusStampTone.Warning),
            InvoicePaymentStatus.AwaitingPayment => new PdfStatusStamp("AWAITING PAYMENT", PdfStatusStampTone.Warning),
            InvoicePaymentStatus.Refunded => new PdfStatusStamp("REFUNDED", PdfStatusStampTone.Neutral),
            InvoicePaymentStatus.PartiallyRefunded => new PdfStatusStamp("PARTIALLY REFUNDED", PdfStatusStampTone.Warning),
            InvoicePaymentStatus.ChargedBack => new PdfStatusStamp("CHARGED BACK", PdfStatusStampTone.Danger),
            _ => new PdfStatusStamp("UNPAID", PdfStatusStampTone.Danger)
        };
    }

    private async Task<(string StoreName, string? StoreAddress, string? StoreEmail, string? StorePhone, string? StoreWebsiteUrl, Guid? LogoMediaKey, string? TaxRegistrationNumber, string? DocumentFooterNotes, string CurrencyCode)> GetStoreBrandingAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var store = runtime.Merchello.Store;
            return (
                string.IsNullOrWhiteSpace(store.Name) ? "Merchello Store" : store.Name,
                string.IsNullOrWhiteSpace(store.Address) ? null : store.Address,
                string.IsNullOrWhiteSpace(store.Email) ? null : store.Email,
                string.IsNullOrWhiteSpace(store.Phone) ? null : store.Phone,
                string.IsNullOrWhiteSpace(store.WebsiteUrl) ? null : store.WebsiteUrl,
                store.LogoMediaKey,
                string.IsNullOrWhiteSpace(store.TaxRegistrationNumber) ? null : store.TaxRegistrationNumber,
                string.IsNullOrWhiteSpace(store.DocumentFooterNotes) ? null : store.DocumentFooterNotes,
                string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode) ? "USD" : runtime.Merchello.StoreCurrencyCode);
        }

        return (
            string.IsNullOrWhiteSpace(_settings.Store.Name) ? "Merchello Store" : _settings.Store.Name,
            string.IsNullOrWhiteSpace(_settings.Store.Address) ? null : _settings.Store.Address,
            string.IsNullOrWhiteSpace(_settings.Store.Email) ? null : _settings.Store.Email,
            string.IsNullOrWhiteSpace(_settings.Store.Phone) ? null : _settings.Store.Phone,
            string.IsNullOrWhiteSpace(_settings.Store.WebsiteUrl) ? null : _settings.Store.WebsiteUrl,
            _settings.Store.LogoMediaKey,
            string.IsNullOrWhiteSpace(_settings.Store.TaxRegistrationNumber) ? null : _settings.Store.TaxRegistrationNumber,
            string.IsNullOrWhiteSpace(_settings.Store.DocumentFooterNotes) ? null : _settings.Store.DocumentFooterNotes,
            string.IsNullOrWhiteSpace(_settings.StoreCurrencyCode) ? "USD" : _settings.StoreCurrencyCode);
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
            if (exploded is { Count: > 0 })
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
