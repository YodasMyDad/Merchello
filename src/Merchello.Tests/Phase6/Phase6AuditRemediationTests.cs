using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Helpers;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Phase6;

[Collection("Integration Tests")]
public class Phase6AuditRemediationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase6AuditRemediationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private IMerchelloStoreSettingsService CreateRealStoreSettingsService(
        Guid? headerLogoKey = null,
        string? headerLogoUrl = null)
    {
        var cacheStore = new Dictionary<string, object?>();
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (
                string key,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) =>
            {
                var value = await factory(ct);
                cacheStore[key] = value;
                return value;
            });

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>())).Returns((Guid? key) =>
            headerLogoKey.HasValue && key == headerLogoKey ? headerLogoUrl : null);
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? _) => null);

        static IOptionsMonitor<T> MonitorOf<T>(T value) where T : class
        {
            var m = new Mock<IOptionsMonitor<T>>();
            m.Setup(x => x.CurrentValue).Returns(value);
            return m.Object;
        }

        return new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            cacheMock.Object,
            MonitorOf(new MerchelloSettings()),
            MonitorOf(new CheckoutSettings()),
            MonitorOf(new AbandonedCheckoutSettings()),
            MonitorOf(new InvoiceReminderSettings()),
            MonitorOf(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);
    }

    [Fact]
    public async Task StarterCopy_AllRegisteredTopics_ResolveWithoutUnresolvedTokensOrClrNames()
    {
        var topicRegistry = _fixture.GetService<IEmailTopicRegistry>();
        var emailService = _fixture.GetService<IEmailService>();
        var allTopics = topicRegistry.GetAllTopics();
        allTopics.Count.ShouldBeGreaterThanOrEqualTo(51);

        var unresolvedTokenRegex = new Regex(@"\{\{[^}]+\}\}", RegexOptions.Compiled);

        foreach (var topicInfo in allTopics)
        {
            var starter = EmailStarterCopyProvider.GetStarterCopy(topicInfo.Topic);
            var preview = await emailService.PreviewDraftAsync(new PreviewEmailDraftParameters
            {
                Topic = topicInfo.Topic,
                TemplatePath = string.Empty,
                ToExpression = "buyer@example.com",
                SubjectExpression = $"Preview {topicInfo.Topic}",
                UseCustomCopy = true,
                HeadingExpression = starter.HeadingExpression,
                BodyContent = starter.BodyContent,
                CtaLabelExpression = starter.CtaLabelExpression,
                CtaUrlExpression = starter.CtaUrlExpression,
                FooterCopyExpression = starter.FooterCopyExpression,
                IncludeOrderSummary = starter.IncludeOrderSummary
            });

            preview.Success.ShouldBeTrue($"Topic '{topicInfo.Topic}' failed preview: {preview.ErrorMessage}");
            preview.Body.ShouldNotBeNullOrWhiteSpace($"Topic '{topicInfo.Topic}' produced empty body");
            unresolvedTokenRegex.IsMatch(preview.Body!).ShouldBeFalse(
                $"Topic '{topicInfo.Topic}' still contained unresolved tokens in rendered body.");
            preview.Body!.ShouldNotContain(
                "Merchello.Core.",
                Case.Sensitive,
                $"Topic '{topicInfo.Topic}' leaked a raw CLR type name into rendered body.");
            preview.Warnings.ShouldNotContain(
                w => w.Contains("unresolved", StringComparison.OrdinalIgnoreCase),
                $"Topic '{topicInfo.Topic}' emitted unresolved token warning: {string.Join("; ", preview.Warnings)}");
        }

        // Spot-check specific previously broken topics
        (EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.InvoicePaid).BodyContent ?? string.Empty)
            .ShouldContain("{{payment.invoice.invoiceNumber}}");
        (EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.OrderCustomStatusChanged).BodyContent ?? string.Empty)
            .ShouldContain("{{newStatus.name | Updated}}");
        (EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.InvoiceRefunded).HeadingExpression ?? string.Empty)
            .ShouldContain("refund");
        (EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.ReturnStatusChanged).HeadingExpression ?? string.Empty)
            .ShouldContain("return");
        (EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.CustomerMarketingConfirmation).CtaUrlExpression ?? string.Empty)
            .ShouldContain("{{confirmationUrl}}");
    }

    [Fact]
    public async Task DocumentRenderer_SecondOrderBlockInjection_DoesNotExpandNativeBlocks_AndRendersOrderMetaBlock()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Security WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var customer = builder.CreateCustomer("attacker@example.com", "Mallory", "Inject");
        var invoice = builder.CreateInvoice("attacker@example.com", total: 105m, customer: customer);
        invoice.BillingAddress.Name = "{{block:totals}} {{block:bankDetails}} Mallory";
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var line = builder.CreateLineItem(order, name: "Item", quantity: 1, amount: 100m);
        line.Sku = "SEC-1";
        await builder.SaveChangesAsync();

        // 1. HTML print mode: attacker BillingAddress.Name must stay literal text; {{block:orderMeta}} renders cleanly
        var htmlTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "sec-order-meta-html",
            Name = "Security HTML",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "<p>Customer: {{customer.name}}</p>{{block:orderMeta}}",
            PdfSettings = new DocumentTemplatePdfSettings
            {
                BankDetails = "SECRET-BANK-9999",
                ShowOrderMeta = true
            }
        });
        htmlTpl.Success.ShouldBeTrue();

        var htmlDoc = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = htmlTpl.ResultObject!.Id
        });
        htmlDoc.ShouldNotBeNull();
        var html = Encoding.UTF8.GetString(htmlDoc!.Content);
        html.ShouldContain("{{block:totals}} {{block:bankDetails}} Mallory");
        html.ShouldNotContain("SECRET-BANK-9999");
        html.ShouldNotContain("class=\"totals\"");
        html.ShouldContain("order-meta");
        html.ShouldContain("<strong>Invoice #:</strong>");
        html.ShouldContain(invoice.InvoiceNumber);

        // 2. PDF print mode with {{block:orderMeta}} + attacker BillingAddress.Name renders valid PDF without expanding injected blocks
        var pdfTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "sec-order-meta-pdf",
            Name = "Security PDF",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            TemplateContent = "<p>Customer: {{customer.name}}</p>{{block:orderMeta}}",
            PdfSettings = new DocumentTemplatePdfSettings
            {
                BankDetails = "SECRET-BANK-9999",
                ShowOrderMeta = true
            }
        });
        pdfTpl.Success.ShouldBeTrue();

        var pdfDoc = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = pdfTpl.ResultObject!.Id
        });
        pdfDoc.ShouldNotBeNull();
        Encoding.ASCII.GetString(pdfDoc!.Content, 0, 5).ShouldBe("%PDF-");

        // 3. Razor .cshtml PDF view must NOT expand {{block:...}} sentinels emitted from shopper values
        var razorMock = new Mock<IDocumentRazorViewRenderer>();
        razorMock
            .Setup(r => r.RenderAsync("~/Views/Merchello/Print/Untrusted.cshtml", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<p>Buyer: {{block:bankDetails}}</p>");

        var htmlToPdfMock = new Mock<IDocumentHtmlToPdfRenderer>();
        DocumentHtmlToPdfRequest? capturedRequest = null;
        htmlToPdfMock
            .Setup(x => x.AppendHtmlPages(It.IsAny<PdfDocument>(), It.IsAny<DocumentHtmlToPdfRequest>()))
            .Callback<PdfDocument, DocumentHtmlToPdfRequest>((doc, req) =>
            {
                capturedRequest = req;
                doc.AddPage();
            });

        var razorTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "sec-razor-pdf",
            Name = "Security Razor PDF",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            ViewPath = "~/Views/Merchello/Print/Untrusted.cshtml"
        });
        razorTpl.Success.ShouldBeTrue();

        var razorRenderer = new PdfOrderDocumentRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPdfService>(),
            _fixture.GetService<ICurrencyService>(),
            templateService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            razorViewRenderer: razorMock.Object,
            paymentService: _fixture.GetService<IPaymentService>(),
            htmlToPdfRenderer: htmlToPdfMock.Object);

        await razorRenderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = razorTpl.ResultObject!.Id
        });
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.RenderNativeBlock.ShouldBeNull();
        capturedRequest.BlockPlaceholderTokenPrefix.ShouldBeNull();
    }

    [Fact]
    public async Task CsvExport_SupportsAllCanonicalColumnsIncludingTrackingNumbers_AndRejectsUnknownColumns()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var exportRenderer = _fixture.GetService<IOrderExportRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Dispatch WH", "US");
        var shippingOption = builder.CreateShippingOption("FedEx", warehouse, fixedCost: 15m);
        var customer = builder.CreateCustomer("csv@example.com", "Casey", "Track");
        var invoice = builder.CreateInvoice("csv@example.com", total: 115m, customer: customer);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Shipped);
        builder.CreateLineItem(order, name: "Widget", quantity: 2, amount: 50m);
        builder.CreateShipment(order, warehouse, trackingNumber: "TRK-111", carrier: "FedEx");
        builder.CreateShipment(order, warehouse, trackingNumber: "TRK-222", carrier: "UPS");
        await builder.SaveChangesAsync();

        // Unknown / legacy columns must be rejected by template validation
        var invalidCsv = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "bad-csv-columns",
            Name = "Bad CSV",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Csv,
            TemplateContent = "InvoiceNumber, InvoiceDateUtc, DiscountTotal"
        });
        invalidCsv.Success.ShouldBeFalse();

        // All canonical columns succeed and export TrackingNumbers cleanly
        var allColumnsCsv = string.Join(", ", DocumentTemplateTokenCatalog.StandardCsvColumns);
        var validCsv = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "all-canonical-csv",
            Name = "All Canonical CSV",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Csv,
            TemplateContent = allColumnsCsv
        });
        validCsv.Success.ShouldBeTrue();

        var exported = await exportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = validCsv.ResultObject!.Id
        });
        exported.ShouldNotBeNull();
        var lines = Encoding.UTF8.GetString(exported!.Content)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBeGreaterThanOrEqualTo(2);
        lines[0].ShouldBe(string.Join(",", DocumentTemplateTokenCatalog.StandardCsvColumns));
        lines[1].ShouldContain("TRK-111; TRK-222");
        // Last, so that files read by column position keep working
        lines[0].ShouldEndWith(",ShippingCountry,PricesIncludeTax,AdjustmentsAfterTax");
        lines[1].ShouldEndWith(invoice.PricesIncludeTax ? ",true,0.00" : ",false,0.00");

        // Controller csv-columns endpoint matches catalog identically
        var controller = new DocumentTemplatesApiController(templateService, orderExportRenderer: exportRenderer);
        controller.GetDocumentTemplateCsvColumns().ShouldBe(DocumentTemplateTokenCatalog.StandardCsvColumns.ToList());
    }

    [Fact]
    public async Task HtmlToPdf_PaginatesMultiPageLineItemsTablesAndBlockquotes_AndScopesPackingSlipWithExplodedBundles()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouseA = builder.CreateWarehouse("Warehouse North", "GB");
        var warehouseB = builder.CreateWarehouse("Warehouse South", "GB");
        var shipA = builder.CreateShippingOption("Express A", warehouseA, fixedCost: 5m);
        var shipB = builder.CreateShippingOption("Express B", warehouseB, fixedCost: 5m);
        var customer = builder.CreateCustomer("multi@example.com", "Morgan", "Bulk");
        var invoice = builder.CreateInvoice("multi@example.com", total: 500m, customer: customer);
        var orderA = builder.CreateOrder(invoice, warehouseA, shipA, OrderStatus.ReadyToFulfill);
        var orderB = builder.CreateOrder(invoice, warehouseB, shipB, OrderStatus.ReadyToFulfill);

        var bundleProductId = Guid.NewGuid();
        var bundleLine = builder.CreateLineItem(orderA, name: "Starter Bundle", quantity: 2, amount: 100m);
        bundleLine.ProductId = bundleProductId;
        bundleLine.Sku = "BND-01";

        for (var i = 1; i <= 40; i++)
        {
            var li = builder.CreateLineItem(orderA, name: $"Bulk Component Item #{i:D2}", quantity: 1, amount: 5m);
            li.Sku = $"SKU-{i:D3}";
        }

        var orderBLine = builder.CreateLineItem(orderB, name: "WAREHOUSE-B-ONLY-ITEM", quantity: 1, amount: 90m);
        orderBLine.Sku = "WHB-999";
        await builder.SaveChangesAsync();

        // Part A: Multi-page custom HTML-to-PDF with 41 line items, 45-row HTML table, and long blockquote
        var tableRows = string.Concat(Enumerable.Range(1, 45).Select(i => $"<tr><td>Row {i}</td><td>Value {i}</td></tr>"));
        var longQuote = string.Join(" ", Enumerable.Repeat("Important shipping and handling instructions for multi-page delivery verification.", 35));
        var longPdfTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "multipage-stress-pdf",
            Name = "Multi-page Stress PDF",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            TemplateContent = $"<h2>Order #{{{{invoice.invoiceNumber}}}}</h2>{{{{block:lineItems}}}}<table><tr><th>Col A</th><th>Col B</th></tr>{tableRows}</table><blockquote><p>{longQuote}</p></blockquote>"
        });
        longPdfTpl.Success.ShouldBeTrue();

        var longPdf = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = longPdfTpl.ResultObject!.Id
        });
        longPdf.ShouldNotBeNull();
        using (var ms = new MemoryStream(longPdf!.Content))
        using (var parsed = PdfReader.Open(ms, PdfDocumentOpenMode.Import))
        {
            parsed.PageCount.ShouldBeGreaterThanOrEqualTo(3);
            foreach (var page in parsed.Pages)
            {
                Math.Round(page.Width.Point).ShouldBe(595);
                Math.Round(page.Height.Point).ShouldBe(842);
            }
        }

        // Part B: Order-scoped custom Packing Slip scopes strictly to each order and explodes bundles
        var bundleServiceMock = new Mock<IProductBundleService>();
        bundleServiceMock
            .Setup(b => b.ExplodeBundleAsync(bundleProductId, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new BundleExplosionLine(bundleProductId, Guid.NewGuid(), "COMP-ALPHA", "Alpha Component", 1, 1, 10m),
                new BundleExplosionLine(bundleProductId, Guid.NewGuid(), "COMP-BETA", "Beta Component", 2, 2, 5m)
            ]);

        var bundleRenderer = new PdfOrderDocumentRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPdfService>(),
            _fixture.GetService<ICurrencyService>(),
            templateService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            productBundleService: bundleServiceMock.Object,
            paymentService: _fixture.GetService<IPaymentService>());

        var customOrderHtmlTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "custom-packing-html",
            Name = "Custom Packing HTML",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "<h2>Packing Slip — {{order.warehouseName}}</h2>{{block:lineItems}}"
        });
        customOrderHtmlTpl.Success.ShouldBeTrue();

        // Batch print on 2-order invoice emits separate sections per order, each scoped to its own warehouse & items
        var batchHtml = await bundleRenderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = customOrderHtmlTpl.ResultObject!.Id
        });
        batchHtml.ShouldNotBeNull();
        var combinedHtml = Encoding.UTF8.GetString(batchHtml!.Content);
        var sections = combinedHtml.Split("page-break-after: always;", StringSplitOptions.RemoveEmptyEntries);
        sections.Length.ShouldBe(2);
        var northSection = sections.Single(s => s.Contains("Warehouse North"));
        var southSection = sections.Single(s => s.Contains("Warehouse South"));

        northSection.ShouldContain("COMP-ALPHA");
        northSection.ShouldContain("COMP-BETA");
        northSection.ShouldNotContain("WAREHOUSE-B-ONLY-ITEM");
        southSection.ShouldContain("WAREHOUSE-B-ONLY-ITEM");
        southSection.ShouldNotContain("COMP-ALPHA");
    }

    [Fact]
    public async Task EmailConfigurationService_AllowsNoCodeWithoutTemplatePath_AndRequiresContentOrSummary()
    {
        var configService = _fixture.GetService<IEmailConfigurationService>();

        // 1. No-code email with empty TemplatePath succeeds
        var created = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Pure No-Code Welcome",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = string.Empty,
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Welcome!",
            UseCustomCopy = true,
            HeadingExpression = "Hello!",
            BodyContent = "<p>Welcome to our store.</p>",
            IncludeOrderSummary = false
        });
        created.Success.ShouldBeTrue();
        created.ResultObject!.TemplatePath.ShouldBe(string.Empty);

        // 2. Updating with empty TemplatePath stays valid
        var updated = await configService.UpdateAsync(new UpdateEmailConfigurationParameters
        {
            Id = created.ResultObject.Id,
            Name = "Pure No-Code Welcome v2",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = string.Empty,
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Welcome v2!",
            UseCustomCopy = true,
            HeadingExpression = "Hello again!",
            BodyContent = "<p>Updated copy.</p>",
            IncludeOrderSummary = false
        });
        updated.Success.ShouldBeTrue();

        // 3. Custom copy with empty heading, empty body, and IncludeOrderSummary = false fails
        var emptyCustom = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Empty Custom Copy",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = string.Empty,
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Empty",
            UseCustomCopy = true,
            HeadingExpression = "",
            BodyContent = "",
            IncludeOrderSummary = false
        });
        emptyCustom.Success.ShouldBeFalse();

        // 4. Razor mode with empty TemplatePath fails
        var razorNoTemplate = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Razor Missing Path",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = string.Empty,
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Missing",
            UseCustomCopy = false
        });
        razorNoTemplate.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task DocumentTemplateService_AllStoresRejectsMutations_BuiltInLocksOutputFormat_AndValidatesCompatibility()
    {
        // 1. All Stores scope rejects Create, Update, Delete, ResetBuiltIn
        var allStoresContext = new Mock<IStoreContext>();
        allStoresContext.SetupGet(x => x.IsAllStoresScope).Returns(true);

        var scopedService = new DocumentTemplateService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<DocumentTemplateFactory>(),
            allStoresContext.Object);

        (await scopedService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "blocked-all-stores",
            Name = "Blocked",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf
        })).Success.ShouldBeFalse();

        var builtInInvoice = (await scopedService.GetAllAsync(DocumentTemplateType.Print))
            .Single(t => t.Alias == DocumentTemplateService.InvoicePdfAlias);

        (await scopedService.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = builtInInvoice.Id,
            Alias = DocumentTemplateService.InvoicePdfAlias,
            Name = "Blocked Update",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf
        })).Success.ShouldBeFalse();

        (await scopedService.DeleteAsync(Guid.NewGuid())).Success.ShouldBeFalse();
        (await scopedService.ResetBuiltInAsync(DocumentTemplateService.InvoicePdfAlias)).Success.ShouldBeFalse();

        // 2. Single-store service enforces Print/Export format compatibility and locks OutputFormat on built-ins
        var templateService = _fixture.GetService<IDocumentTemplateService>();

        (await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "invalid-print-csv",
            Name = "Invalid Print CSV",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Csv
        })).Success.ShouldBeFalse();

        (await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "invalid-export-pdf",
            Name = "Invalid Export PDF",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Pdf
        })).Success.ShouldBeFalse();

        var builtInInvoiceSingle = (await templateService.GetAllAsync(DocumentTemplateType.Print))
            .Single(t => t.Alias == DocumentTemplateService.InvoicePdfAlias);

        var builtInUpdate = await templateService.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = builtInInvoiceSingle.Id,
            Alias = DocumentTemplateService.InvoicePdfAlias,
            Name = "Invoice Custom",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html
        });
        builtInUpdate.Success.ShouldBeTrue();
        builtInUpdate.ResultObject!.OutputFormat.ShouldBe(DocumentOutputFormat.Pdf);
    }

    [Fact]
    public async Task ConfigSync_RoundTripsEmailBrandingPreservingSenderAddresses_AndRejectsInvalidSnapshots()
    {
        var settingsService = CreateRealStoreSettingsService();
        var cfg = await settingsService.GetStoreConfigurationAsync();
        cfg.Email.DefaultFromAddress = "prod-sender@example.com";
        cfg.Email.DefaultFromName = "Prod Store";
        cfg.Email.HeaderBackgroundColor = "#112233";
        cfg.Email.LogoMaxWidth = 220;
        cfg.Email.DefaultFooterText = "Registered in London, UK.";
        cfg.Email.SocialLinks =
        [
            new StoreConfigurationEmailSocialLinkDto { Platform = "Website", Label = "Store", Url = "https://store.example.com" }
        ];
        (await settingsService.SaveStoreConfigurationAsync(cfg)).Success.ShouldBeTrue();

        var syncService = new StoreConfigSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            cacheService: _fixture.GetService<ICacheService>());

        var exported = await syncService.ExportAsync();
        exported.StoreSettings.ShouldNotBeNull();
        exported.StoreSettings!.EmailBranding.ShouldNotBeNull();
        exported.StoreSettings.EmailBranding!.HeaderBackgroundColor.ShouldBe("#112233");
        exported.StoreSettings.EmailBranding.LogoMaxWidth.ShouldBe(220);
        exported.StoreSettings.EmailBranding.DefaultFooterText.ShouldBe("Registered in London, UK.");
        exported.StoreSettings.EmailBranding.SocialLinks.Count.ShouldBe(1);

        // Mutate branding in DB while preserving prod sender address, then re-import
        var mutated = await settingsService.GetStoreConfigurationAsync();
        mutated.Email.HeaderBackgroundColor = "#999999";
        mutated.Email.LogoMaxWidth = 100;
        mutated.Email.DefaultFooterText = "Changed";
        (await settingsService.SaveStoreConfigurationAsync(mutated)).Success.ShouldBeTrue();

        var importResult = await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = exported,
            DryRun = false,
            IncludeStoreSettings = true,
            IncludeTaxGroups = false,
            IncludeMarkets = false,
            IncludeCustomOrderStatuses = false,
            IncludeReturnReasons = false,
            IncludeEmailTemplates = false,
            IncludeDocumentTemplates = false
        });
        importResult.Success.ShouldBeTrue();

        var restored = await settingsService.GetStoreConfigurationAsync();
        restored.Email.HeaderBackgroundColor.ShouldBe("#112233");
        restored.Email.LogoMaxWidth.ShouldBe(220);
        restored.Email.DefaultFooterText.ShouldBe("Registered in London, UK.");
        restored.Email.DefaultFromAddress.ShouldBe("prod-sender@example.com");

        // Reject invalid EmailBranding, invalid DocumentTemplate PdfSettings, and oversized EmailConfiguration copy
        var badBrandingSnapshot = await syncService.ExportAsync();
        badBrandingSnapshot.StoreSettings!.EmailBranding!.LogoMaxWidth = 999;
        (await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = badBrandingSnapshot,
            DryRun = true,
            IncludeStoreSettings = true
        })).Success.ShouldBeFalse();

        var badDocSnapshot = await syncService.ExportAsync();
        badDocSnapshot.DocumentTemplates.Add(new ConfigSyncDocumentTemplateDto
        {
            Alias = "bad-import-doc",
            Name = "Bad Doc",
            TemplateType = nameof(DocumentTemplateType.Print),
            EntityType = nameof(DocumentEntityType.Invoice),
            OutputFormat = nameof(DocumentOutputFormat.Pdf),
            PdfSettings = new DocumentTemplatePdfSettings { AccentColorHex = "not-a-hex" }
        });
        (await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = badDocSnapshot,
            DryRun = true,
            IncludeStoreSettings = false,
            IncludeDocumentTemplates = true
        })).Success.ShouldBeFalse();

        var badEmailSnapshot = await syncService.ExportAsync();
        badEmailSnapshot.EmailTemplates.Add(new ConfigSyncEmailTemplateDto
        {
            Id = Guid.NewGuid(),
            Name = "Oversized Email",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = string.Empty,
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Test",
            UseCustomCopy = true,
            BodyContent = new string('x', 70_000)
        });
        (await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = badEmailSnapshot,
            DryRun = true,
            IncludeStoreSettings = false,
            IncludeEmailTemplates = true
        })).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task DocumentTemplatesApiController_Preview_ValidatesDraftPreviewsCsvAndRejectsInvalidRazorOrXml()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var exportRenderer = _fixture.GetService<IOrderExportRenderer>();
        var factory = _fixture.GetService<DocumentTemplateFactory>();

        var failingRazorMock = new Mock<IDocumentRazorViewRenderer>();
        failingRazorMock
            .Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileNotFoundException("View '~/Views/Merchello/Print/Missing.cshtml' was not found."));

        var rendererWithMissingView = new PdfOrderDocumentRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPdfService>(),
            _fixture.GetService<ICurrencyService>(),
            templateService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            razorViewRenderer: failingRazorMock.Object,
            paymentService: _fixture.GetService<IPaymentService>());

        var controller = new DocumentTemplatesApiController(
            templateService,
            rendererWithMissingView,
            factory,
            exportRenderer)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        // 1. Export + Csv preview returns text/csv sample including TrackingNumbers
        var csvResult = await controller.PreviewDocumentTemplate(new PreviewDocumentTemplateDto
        {
            Alias = "sample-csv",
            Name = "Sample CSV",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Csv,
            TemplateContent = "InvoiceNumber, TrackingNumbers, Total"
        });
        var fileResult = csvResult.ShouldBeOfType<FileContentResult>();
        fileResult.ContentType.ShouldContain("text/csv");
        var csvText = Encoding.UTF8.GetString(fileResult.FileContents);
        csvText.ShouldContain("InvoiceNumber,TrackingNumbers,Total");
        csvText.ShouldContain("1Z999AA10123456784");

        // 2. Export + Xml preview rejected cleanly with 400
        var xmlResult = await controller.PreviewDocumentTemplate(new PreviewDocumentTemplateDto
        {
            Alias = "sample-xml",
            Name = "Sample XML",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Xml
        });
        xmlResult.ShouldBeOfType<BadRequestObjectResult>();

        // 3. Incompatible Print + Csv rejected with 400
        var incompatibleResult = await controller.PreviewDocumentTemplate(new PreviewDocumentTemplateDto
        {
            Alias = "bad-combo",
            Name = "Bad Combo",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Csv
        });
        incompatibleResult.ShouldBeOfType<BadRequestObjectResult>();

        // 4. Missing Razor view returns 400 BadRequest (never 500)
        var missingViewResult = await controller.PreviewDocumentTemplate(new PreviewDocumentTemplateDto
        {
            Alias = "missing-view",
            Name = "Missing View",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            ViewPath = "~/Views/Merchello/Print/Missing.cshtml"
        });
        missingViewResult.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task CustomEmailCopyRenderer_ContrastVariantsAddonsPaymentFeeAbandonedCurrencyShipmentsMailtoTitleAndCachedStoreContext()
    {
        var copyRenderer = _fixture.GetService<ICustomEmailCopyRenderer>();
        var configService = _fixture.GetService<IEmailConfigurationService>();
        var storeSettingsService = CreateRealStoreSettingsService();

        // Populate cached DB email branding and verify sync EmailService.GetStoreContext() picks it up
        var storeCfg = await storeSettingsService.GetStoreConfigurationAsync();
        storeCfg.Store.Name = "Contrast Atelier";
        storeCfg.Email.HeaderBackgroundColor = "#ffffff";
        storeCfg.Email.LogoMaxWidth = 175;
        storeCfg.Email.DefaultFooterText = "Cached Footer Copy";
        (await storeSettingsService.SaveStoreConfigurationAsync(storeCfg)).Success.ShouldBeTrue();
        await storeSettingsService.GetRuntimeSettingsAsync();

        var emailService = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configService,
            _fixture.GetService<IEmailTokenResolver>(),
            _fixture.GetService<IEmailAttachmentResolver>(),
            _fixture.GetService<IEmailAttachmentStorageService>(),
            new Mock<IEmailTemplateRenderer>().Object,
            new Mock<IEmailSender>().Object,
            _fixture.GetService<ISampleNotificationFactory>(),
            Options.Create(new EmailSettings()),
            Options.Create(new MerchelloSettings()),
            new Mock<ILogger<EmailService>>().Object,
            storeSettingsService: storeSettingsService,
            mjmlCompiler: _fixture.GetService<IMjmlCompiler>(),
            customEmailCopyRenderer: copyRenderer);

        var syncStoreCtx = emailService.GetStoreContext();
        syncStoreCtx.HeaderBackgroundColor.ShouldBe("#ffffff");
        syncStoreCtx.LogoMaxWidth.ShouldBe(175);
        syncStoreCtx.FooterText.ShouldBe("Cached Footer Copy");

        // Verify WCAG contrasting color helper directly
        EmailColorContrastHelper.GetContrastingTextColor("#ffffff").ShouldBe("#111827");
        EmailColorContrastHelper.GetContrastingTextColor("#111827").ShouldBe("#ffffff");

        // 1. Order summary with variant options, linked add-on, PaymentFee, mailto CTA, light header contrast, resolved subject title
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var shipOpt = builder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var customer = builder.CreateCustomer("vip@example.com", "Dana", "Light");
        var invoice = builder.CreateInvoice("vip@example.com", total: 135m, customer: customer);
        invoice.SubTotal = 120m;
        invoice.PaymentFee = 5m;
        var order = builder.CreateOrder(invoice, warehouse, shipOpt, OrderStatus.Pending);
        var parentItem = builder.CreateLineItem(order, name: "Merino Sweater", quantity: 1, amount: 100m);
        parentItem.ExtendedData[Constants.ExtendedDataKeys.ProductRootName] = "Merino Sweater";
        parentItem.ExtendedData[Constants.ExtendedDataKeys.SelectedOptions] = JsonSerializer.Serialize(new[]
        {
            new SelectedOption { OptionName = "Size", ValueName = "Large" },
            new SelectedOption { OptionName = "Color", ValueName = "Navy" }
        });
        var addonItem = builder.CreateLineItem(order, name: "Gift Wrapping", quantity: 1, amount: 20m, lineItemType: LineItemType.Addon);
        addonItem.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = parentItem.Id.ToString();

        var invoiceNotification = new InvoiceSavedNotification(invoice);
        var emailConfig = new EmailConfiguration
        {
            Name = "Order Test",
            Topic = Constants.EmailTopics.InvoiceCreated,
            UseCustomCopy = true,
            HeadingExpression = "Order Confirmed",
            BodyContent = "<p>Thank you!</p>",
            CtaLabelExpression = "Email Support",
            CtaUrlExpression = "mailto:support@atelier.example",
            IncludeOrderSummary = true
        };
        var emailModel = new EmailModel<InvoiceSavedNotification>
        {
            Notification = invoiceNotification,
            Store = syncStoreCtx,
            Configuration = emailConfig
        };
        var lightTheme = new EmailThemeSettings
        {
            PrimaryColor = "#f8fafc",
            TextColor = "#1f2937",
            BackgroundColor = "#f3f4f6",
            ContentBackgroundColor = "#ffffff"
        };

        var (orderHtml, orderWarnings) = copyRenderer.Render(
            emailConfig,
            emailModel,
            typeof(InvoiceSavedNotification),
            syncStoreCtx,
            lightTheme,
            resolvedSubject: "Order #INV-42 Confirmed");

        orderWarnings.ShouldBeEmpty();
        orderHtml.ShouldContain("<title>Order #INV-42 Confirmed</title>");
        orderHtml.ShouldContain("mailto:support@atelier.example");
        orderHtml.ShouldContain("#111827");
        orderHtml.ShouldContain("Large");
        orderHtml.ShouldContain("Navy");
        orderHtml.ShouldContain("Gift Wrapping");
        orderHtml.ShouldContain("Payment Fee");

        // 2. Abandoned checkout renders abandoned cart's own EUR currency (not store USD)
        var abandonedNotification = new CheckoutAbandonedFirstNotification
        {
            CustomerEmail = "eu@example.com",
            CustomerName = "Lukas",
            CurrencyCode = "EUR",
            CurrencySymbol = "€",
            BasketTotal = 89.50m,
            FormattedTotal = "€89.50",
            LineItems =
            [
                new AbandonedCheckoutLineItemSnapshot
                {
                    Name = "Espresso Grinder",
                    Quantity = 1,
                    UnitPrice = 89.50m,
                    LineTotal = 89.50m
                }
            ]
        };
        var abandonedModel = new EmailModel<CheckoutAbandonedFirstNotification>
        {
            Notification = abandonedNotification,
            Store = syncStoreCtx,
            Configuration = emailConfig
        };
        var (abandonedHtml, _) = copyRenderer.Render(
            emailConfig,
            abandonedModel,
            typeof(CheckoutAbandonedFirstNotification),
            syncStoreCtx,
            lightTheme);
        abandonedHtml.ShouldContain("Espresso Grinder");
        abandonedHtml.ShouldContain("€");

        // 3. ShipmentCreatedNotification renders shipment tracking summary
        var shipment = builder.CreateShipment(order, warehouse, trackingNumber: "SHIP-CREATED-999", carrier: "DHL Express");
        var shipmentNotification = new ShipmentCreatedNotification(shipment);
        var shipmentModel = new EmailModel<ShipmentCreatedNotification>
        {
            Notification = shipmentNotification,
            Store = syncStoreCtx,
            Configuration = emailConfig
        };
        var (shipmentHtml, _) = copyRenderer.Render(
            emailConfig,
            shipmentModel,
            typeof(ShipmentCreatedNotification),
            syncStoreCtx,
            lightTheme);
        shipmentHtml.ShouldContain("SHIP-CREATED-999");
        shipmentHtml.ShouldContain("DHL Express");
    }

    [Fact]
    public async Task BuiltInPrintRenderers_ResolveWarehouseNamePickListTokensAndReconciledTaxExemptTotals()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Bristol Fulfilment Hub", "GB");
        var shipOpt = builder.CreateShippingOption("Royal Mail", warehouse, fixedCost: 10m);
        var customer = builder.CreateCustomer("b2b@example.com", "B2B", "Buyer");
        var invoice = builder.CreateInvoice("b2b@example.com", total: 90m, customer: customer);
        invoice.PricesIncludeTax = true;
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        invoice.SubTotal = 120m;        // Gross subtotal prior to VAT strip
        invoice.Discount = 24m;         // Gross discount prior to VAT strip
        invoice.AdjustedSubTotal = 80m; // Net post-discount subtotal after 20% VAT stripped (100 - 20)
        invoice.Tax = 0m;
        invoice.Total = 90m;            // 80 + 10 shipping
        var order = builder.CreateOrder(invoice, warehouse, shipOpt, OrderStatus.ReadyToFulfill);
        var line = builder.CreateLineItem(order, name: "Industrial Valve", quantity: 1, amount: 100m);
        line.Sku = "VALVE-01";
        await builder.SaveChangesAsync();

        // 1. HTML template verifies reconciled SubTotal (100.00) & Discount (20.00) in tokens AND {{block:totals}}
        var htmlTpl = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "b2b-reconciled-html",
            Name = "B2B Reconciled HTML",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "<p>Warehouse: {{order.warehouseName}}</p><p>Sub: {{invoice.subTotal}} Disc: {{invoice.discount}}</p>{{block:totals}}",
            PdfSettings = new DocumentTemplatePdfSettings { ShowTotals = true }
        });
        htmlTpl.Success.ShouldBeTrue();

        var htmlDoc = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = htmlTpl.ResultObject!.Id
        });
        htmlDoc.ShouldNotBeNull();
        var html = Encoding.UTF8.GetString(htmlDoc!.Content);
        html.ShouldContain("Bristol Fulfilment Hub");
        html.ShouldContain("100.00");
        html.ShouldContain("20.00");

        // 2. Built-in Pick List override resolves tokens in DocumentTitle, CustomHeaderText, and CustomFooterText cleanly
        var builtInPickList = (await templateService.GetAllAsync(DocumentTemplateType.Print))
            .Single(t => t.Alias == DocumentTemplateService.PickListPdfAlias);

        var pickListUpdate = await templateService.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = builtInPickList.Id,
            Alias = DocumentTemplateService.PickListPdfAlias,
            Name = "Custom Pick List",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Pdf,
            PdfSettings = new DocumentTemplatePdfSettings
            {
                DocumentTitle = "PICK {{invoice.invoiceNumber}}",
                CustomHeaderText = "Hub: {{order.warehouseName}}",
                CustomFooterText = "Store: {{store.name}}"
            }
        });
        pickListUpdate.Success.ShouldBeTrue();

        var pickPdf = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = pickListUpdate.ResultObject!.Id
        });
        pickPdf.ShouldNotBeNull();
        pickPdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(pickPdf.Content, 0, 5).ShouldBe("%PDF-");
    }
}
