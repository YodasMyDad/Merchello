using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PdfSharp.Pdf.IO;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Phase6;

[Collection("Integration Tests")]
public class Phase6EmailAndDocumentTemplateCustomizerTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase6EmailAndDocumentTemplateCustomizerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private IMerchelloStoreSettingsService CreateRealStoreSettingsService(
        Guid? headerLogoKey = null,
        string? headerLogoUrl = null)
    {
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) => factory(ct));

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
    public void EmailContentSanitizer_StripsXssMjmlBreakoutAndUnsafeSchemes_WhilePreservingSafeFormatting()
    {
        var sanitizer = new EmailContentSanitizer();
        var template = """
            <p>Hello <strong>{{customerName}}</strong>!</p>
            <script>alert('xss')</script>
            <img src="x" onerror="alert('img-xss')" />
            <iframe src="https://evil.example/frame"></iframe>
            </mj-text><mj-raw><script>alert('mjml-breakout')</script></mj-raw><mj-text>
            <p><a href="javascript:alert(1)">Bad Link</a> and <a href="{{safeLink}}">Good Link</a></p>
            <ul><li>First item</li><li>Second item</li></ul>
            """;

        var rendered = sanitizer.RenderAndSanitizeBodyHtml(
            template,
            path => path switch
            {
                "customerName" => "<script>steal()</script>Jane",
                "safeLink" => "https://shop.example.com/orders/123",
                _ => null
            },
            fallbackWebsiteUrl: "https://shop.example.com");

        rendered.ShouldNotContain("<script");
        rendered.ShouldNotContain("onerror");
        rendered.ShouldNotContain("<iframe");
        rendered.ShouldNotContain("javascript:");
        rendered.ShouldNotContain("<mj-raw");
        rendered.ShouldNotContain("</mj-text>");
        rendered.ShouldContain("&lt;script&gt;steal()&lt;/script&gt;Jane");
        rendered.ShouldContain("<strong>");
        rendered.ShouldContain("href=\"https://shop.example.com/orders/123\"");
        rendered.ShouldContain("<ul>");
        rendered.ShouldContain("<li>First item</li>");
    }

    [Fact]
    public async Task EmailCopyCustomizer_PersistsRendersBrandedMjml_AndPreservesRazorHostOverrideWhenDisabled()
    {
        var headerLogoKey = Guid.NewGuid();
        var settingsService = CreateRealStoreSettingsService(headerLogoKey, "https://cdn.example.com/email-logo.png");

        var storeCfg = await settingsService.GetStoreConfigurationAsync();
        storeCfg.Store.Name = "Atelier Goods";
        storeCfg.Store.Email = "hello@atelier.example";
        storeCfg.Store.WebsiteUrl = "https://atelier.example";
        storeCfg.Email.HeaderLogoMediaKey = headerLogoKey;
        storeCfg.Email.HeaderBackgroundColor = "#1f2937";
        storeCfg.Email.LogoMaxWidth = 180;
        storeCfg.Email.DefaultFooterText = "Handmade in Manchester, UK.";
        storeCfg.Email.SocialLinks =
        [
            new StoreConfigurationEmailSocialLinkDto { Platform = "instagram", Label = "Instagram", Url = "https://instagram.com/ateliergoods" },
            new StoreConfigurationEmailSocialLinkDto { Platform = "website", Label = "Shop Online", Url = "https://atelier.example" }
        ];
        (await settingsService.SaveStoreConfigurationAsync(storeCfg)).Success.ShouldBeTrue();

        // Validation rejects unsafe social URL & invalid hex color
        var badCfg = await settingsService.GetStoreConfigurationAsync();
        badCfg.Email.SocialLinks.Add(new StoreConfigurationEmailSocialLinkDto { Platform = "x", Url = "javascript:alert(1)" });
        (await settingsService.SaveStoreConfigurationAsync(badCfg)).Success.ShouldBeFalse();

        var badHexCfg = await settingsService.GetStoreConfigurationAsync();
        badHexCfg.Email.HeaderBackgroundColor = "not-a-hex";
        (await settingsService.SaveStoreConfigurationAsync(badHexCfg)).Success.ShouldBeFalse();

        var configService = _fixture.GetService<IEmailConfigurationService>();
        var created = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Custom Order Confirmation",
            Topic = Constants.EmailTopics.InvoiceCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            SubjectExpression = "Thanks for order #{{invoice.invoiceNumber}}",
            UseCustomCopy = true,
            HeadingExpression = "We've got your order, {{invoice.billingAddress.name | friend}}!",
            BodyContent = "<p>Your order <strong>#{{invoice.invoiceNumber}}</strong> is now confirmed.</p><script>alert(1)</script>",
            CtaLabelExpression = "View Order",
            CtaUrlExpression = "{{store.websiteUrl}}/account/orders/{{invoice.id}}",
            FooterCopyExpression = "Need help? Email {{store.email}}.",
            IncludeOrderSummary = true
        });
        created.Success.ShouldBeTrue();
        var config = created.ResultObject!;
        config.UseCustomCopy.ShouldBeTrue();
        config.HeadingExpression.ShouldBe("We've got your order, {{invoice.billingAddress.name | friend}}!");

        var rendererMock = new Mock<IEmailTemplateRenderer>();
        rendererMock
            .Setup(r => r.RenderWithWarningsAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("<html><body>HOST-RAZOR-OVERRIDE</body></html>", Array.Empty<string>()));
        rendererMock
            .Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<html><body>HOST-RAZOR-OVERRIDE</body></html>");

        var emailService = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configService,
            _fixture.GetService<IEmailTokenResolver>(),
            _fixture.GetService<IEmailAttachmentResolver>(),
            _fixture.GetService<IEmailAttachmentStorageService>(),
            rendererMock.Object,
            new Mock<IEmailSender>().Object,
            _fixture.GetService<ISampleNotificationFactory>(),
            Options.Create(new EmailSettings()),
            Options.Create(new MerchelloSettings()),
            new Mock<ILogger<EmailService>>().Object,
            storeSettingsService: settingsService,
            mjmlCompiler: _fixture.GetService<IMjmlCompiler>(),
            customEmailCopyRenderer: _fixture.GetService<ICustomEmailCopyRenderer>());

        // Preview custom copy -> renders compiled responsive HTML with branding, sanitized body, CTA, social links, order summary
        var preview = await emailService.PreviewAsync(config.Id);
        preview.Success.ShouldBeTrue();
        preview.Body.ShouldNotContain("<script>");
        preview.Body.ShouldNotContain("<mjml>");
        preview.Body.ShouldContain("https://cdn.example.com/email-logo.png");
        preview.Body.ShouldContain("#1f2937");
        preview.Body.ShouldContain("View Order");
        preview.Body.ShouldContain("https://instagram.com/ateliergoods");
        preview.Body.ShouldContain("Handmade in Manchester, UK.");
        preview.Body.ShouldContain("Order Summary");
        rendererMock.Verify(r => r.RenderWithWarningsAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);

        // Preview draft with unsafe CTA URL emits warning and omits javascript: link
        var unsafeDraftPreview = await emailService.PreviewDraftAsync(new PreviewEmailDraftParameters
        {
            Topic = Constants.EmailTopics.InvoiceCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Test",
            UseCustomCopy = true,
            HeadingExpression = "Heading",
            BodyContent = "<p>Body</p>",
            CtaLabelExpression = "Click",
            CtaUrlExpression = "javascript:alert(1)"
        });
        unsafeDraftPreview.Success.ShouldBeTrue();
        unsafeDraftPreview.Body.ShouldNotContain("javascript:");
        unsafeDraftPreview.Warnings.ShouldContain(w => w.Contains("CTA URL", StringComparison.OrdinalIgnoreCase));

        // Upgrade / host-override compatibility: legacy config with UseCustomCopy = false delegates directly to IEmailTemplateRenderer
        var legacyCreated = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Host Override Email",
            Topic = Constants.EmailTopics.InvoiceCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            SubjectExpression = "Order #{{invoice.invoiceNumber}}",
            UseCustomCopy = false
        });
        legacyCreated.Success.ShouldBeTrue();

        var hostPreview = await emailService.PreviewAsync(legacyCreated.ResultObject!.Id);
        hostPreview.Success.ShouldBeTrue();
        hostPreview.Body.ShouldContain("HOST-RAZOR-OVERRIDE");
        rendererMock.Verify(r => r.RenderWithWarningsAsync("OrderConfirmation.cshtml", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DocumentTemplateCustomizer_CustomizesBuiltInWithLetterSizeAndSettings_AndResetsCleanly()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        // Seed invoice + order
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Central WH", "US");
        var shippingOption = builder.CreateShippingOption("UPS Ground", warehouse, fixedCost: 12m);
        var customer = builder.CreateCustomer("letterbuyer@example.com", "Taylor", "Reed");
        var invoice = builder.CreateInvoice("letterbuyer@example.com", total: 112m, customer: customer);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var item = builder.CreateLineItem(order, name: "Canvas Backpack", quantity: 1, amount: 100m);
        item.Sku = "PACK-001";
        item.IsTaxable = true;
        item.TaxRate = 10m;
        await builder.SaveChangesAsync();

        // Customize built-in invoice-pdf using its virtual ID -> persists store override with US Letter paper size
        var allBefore = await templateService.GetAllAsync(DocumentTemplateType.Print);
        var builtInInvoice = allBefore.Single(t => t.Alias == DocumentTemplateService.InvoicePdfAlias);
        DocumentTemplateService.IsBuiltInId(builtInInvoice.Id).ShouldBeTrue();

        var updateResult = await templateService.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = builtInInvoice.Id,
            Alias = builtInInvoice.Alias,
            Name = "US Tax Invoice (PDF)",
            Description = "Customized Letter invoice with bank transfer details",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            IsDefault = true,
            IsEnabled = true,
            SortOrder = 10,
            PdfSettings = new DocumentTemplatePdfSettings
            {
                PaperSize = PdfPageSize.Letter,
                ShowLogo = true,
                DocumentTitle = "TAX INVOICE",
                CustomHeaderText = "Reference: {{invoice.invoiceNumber}}",
                TaxRegistrationNumber = "US-EIN-99-1234567",
                ShowTaxRegistrationNumber = true,
                ShowStatusStamp = true,
                BankDetails = "First National Bank\nRouting: 021000021\nAccount: 1234567890",
                CustomFooterText = "Payment due within 14 days for {{store.name}}.",
                AccentColorHex = "#0f172a",
                ShowSkuColumn = false,
                ShowQuantityColumn = true,
                ShowUnitPriceColumn = true,
                ShowLineTotalColumn = true,
                ShowTaxColumn = true
            }
        });
        updateResult.Success.ShouldBeTrue();
        var customized = updateResult.ResultObject!;
        DocumentTemplateService.IsBuiltInId(customized.Id).ShouldBeFalse();
        DocumentTemplateService.IsBuiltInAlias(customized.Alias).ShouldBeTrue();
        customized.PdfSettings.ShouldNotBeNull();
        customized.PdfSettings!.PaperSize.ShouldBe(PdfPageSize.Letter);

        // Built-in override still cannot be hard-deleted
        (await templateService.DeleteAsync(customized.Id)).Success.ShouldBeFalse();

        // Render customized invoice PDF and verify actual US Letter dimensions (612 x 792 pt)
        var letterPdf = await renderer.RenderInvoicePdfAsync(invoice.Id);
        letterPdf.ShouldNotBeNull();
        letterPdf!.ContentType.ShouldBe("application/pdf");
        using (var ms = new MemoryStream(letterPdf.Content))
        using (var parsedDoc = PdfReader.Open(ms, PdfDocumentOpenMode.Import))
        {
            parsedDoc.PageCount.ShouldBe(1);
            Math.Round(parsedDoc.Pages[0].Width.Point).ShouldBe(612);
            Math.Round(parsedDoc.Pages[0].Height.Point).ShouldBe(792);
        }

        // Reset built-in back to default -> reverts to A4 (595 x 842 pt)
        var resetResult = await templateService.ResetBuiltInAsync(DocumentTemplateService.InvoicePdfAlias);
        resetResult.Success.ShouldBeTrue();
        DocumentTemplateService.IsBuiltInId(resetResult.ResultObject!.Id).ShouldBeTrue();

        var a4Pdf = await renderer.RenderInvoicePdfAsync(invoice.Id);
        a4Pdf.ShouldNotBeNull();
        using (var ms = new MemoryStream(a4Pdf!.Content))
        using (var parsedDoc = PdfReader.Open(ms, PdfDocumentOpenMode.Import))
        {
            parsedDoc.PageCount.ShouldBe(1);
            Math.Round(parsedDoc.Pages[0].Width.Point).ShouldBe(595);
            Math.Round(parsedDoc.Pages[0].Height.Point).ShouldBe(842);
        }
    }

    [Fact]
    public async Task DocumentTemplate_EditableTemplateContentAndRazorToPdf_RenderPdfAndStripXss()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("London WH", "GB");
        var shippingOption = builder.CreateShippingOption("Tracked", warehouse, fixedCost: 5m);
        var customer = builder.CreateCustomer("gift@example.com", "Alex", "Gift");
        var invoice = builder.CreateInvoice("gift@example.com", total: 65m, customer: customer);
        invoice.BillingAddress.Name = "<script>alert('xss')</script>Alex Gift";
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var line = builder.CreateLineItem(order, name: "Ceramic Mug", quantity: 2, amount: 30m);
        line.Sku = "MUG-01";
        await builder.SaveChangesAsync();

        // 1. Custom Print template with editable TemplateContent + {{block:...}} + OutputFormat.Pdf -> real PDF!
        var giftReceipt = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "gift-receipt-pdf",
            Name = "Gift Receipt (PDF)",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            TemplateContent = """
                <h2>Gift Receipt for Order #{{invoice.invoiceNumber}}</h2>
                <p>Prepared for <strong>{{customer.name}}</strong> on {{invoice.dateCreated}}.</p>
                <script>alert('should-be-stripped')</script>
                {{block:addresses}}
                {{block:lineItems}}
                <blockquote>Thank you for celebrating with {{store.name}}!</blockquote>
                {{block:bankDetails}}
                """,
            PdfSettings = new DocumentTemplatePdfSettings
            {
                PaperSize = PdfPageSize.A4,
                DocumentTitle = "GIFT RECEIPT",
                ShowStatusStamp = false,
                BankDetails = "Returns accepted within 30 days with this gift receipt."
            }
        });
        giftReceipt.Success.ShouldBeTrue();

        var giftPdf = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = giftReceipt.ResultObject!.Id,
            HidePrices = true
        });
        giftPdf.ShouldNotBeNull();
        giftPdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(giftPdf.Content, 0, 5).ShouldBe("%PDF-");

        // 2. HTML output mode with TemplateContent sanitizes XSS and HTML-encodes untrusted customer data
        var htmlTemplate = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "gift-receipt-html",
            Name = "Gift Receipt (HTML)",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "<h1>Receipt {{invoice.invoiceNumber}}</h1><p>Buyer: {{customer.name}}</p><script>alert(1)</script><img src=x onerror=alert(2)>"
        });
        htmlTemplate.Success.ShouldBeTrue();

        var htmlResult = await renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = htmlTemplate.ResultObject!.Id
        });
        htmlResult.ShouldNotBeNull();
        htmlResult!.ContentType.ShouldBe("text/html; charset=utf-8");
        var htmlText = Encoding.UTF8.GetString(htmlResult.Content);
        htmlText.ShouldNotContain("<script>");
        htmlText.ShouldNotContain("onerror");
        htmlText.ShouldContain("&lt;script&gt;alert('xss')&lt;/script&gt;Alex Gift");

        // 3. Razor ViewPath + OutputFormat.Pdf renders HTML-to-PDF (application/pdf) instead of returning raw text/html!
        var razorMock = new Mock<IDocumentRazorViewRenderer>();
        razorMock
            .Setup(r => r.RenderAsync("~/Views/Merchello/Print/CustomStatement.cshtml", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<h1>Custom Razor Print</h1><p>Rendered cleanly to PDF.</p><table><tr><th>Col</th><th>Val</th></tr><tr><td>Ref</td><td>100</td></tr></table>");

        var razorPdfTemplate = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "custom-razor-pdf",
            Name = "Custom Razor PDF",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            ViewPath = "~/Views/Merchello/Print/CustomStatement.cshtml"
        });
        razorPdfTemplate.Success.ShouldBeTrue();

        var razorAwareRenderer = new PdfOrderDocumentRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPdfService>(),
            _fixture.GetService<ICurrencyService>(),
            templateService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            razorViewRenderer: razorMock.Object,
            paymentService: _fixture.GetService<IPaymentService>());

        var razorPdfResult = await razorAwareRenderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = razorPdfTemplate.ResultObject!.Id
        });
        razorPdfResult.ShouldNotBeNull();
        razorPdfResult!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(razorPdfResult.Content, 0, 5).ShouldBe("%PDF-");
        razorPdfResult.FileName.ShouldEndWith(".pdf");

        // 4. Sample live preview works for unsaved draft templates
        var previewPdf = await renderer.RenderSamplePreviewAsync(giftReceipt.ResultObject!);
        previewPdf.ShouldNotBeNull();
        previewPdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(previewPdf.Content, 0, 5).ShouldBe("%PDF-");

        // 5. Export template with custom CSV column list in TemplateContent honors requested columns
        var customCsv = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "accounting-csv",
            Name = "Accounting CSV",
            TemplateType = DocumentTemplateType.Export,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Csv,
            TemplateContent = "InvoiceNumber,CurrencyCode,Total"
        });
        customCsv.Success.ShouldBeTrue();

        var exportRenderer = _fixture.GetService<IOrderExportRenderer>();
        var csvRendered = await exportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            TemplateId = customCsv.ResultObject!.Id
        });
        csvRendered.ShouldNotBeNull();
        var csvLines = Encoding.UTF8.GetString(csvRendered!.Content)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        csvLines[0].ShouldBe("InvoiceNumber,CurrencyCode,Total");
        csvLines[1].ShouldContain(invoice.InvoiceNumber);
        csvLines[1].ShouldContain("65.00");
    }

    [Fact]
    public async Task ConfigSync_RoundTripsEmailCustomCopyAndDocumentTemplatePdfSettings()
    {
        var emailConfigService = _fixture.GetService<IEmailConfigurationService>();
        var docTemplateService = _fixture.GetService<IDocumentTemplateService>();
        var syncService = new StoreConfigSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            cacheService: _fixture.GetService<ICacheService>());

        var emailCreated = await emailConfigService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Synced Custom Email",
            Topic = Constants.EmailTopics.CustomerCreated,
            TemplatePath = "CustomerWelcome.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Welcome to {{store.name}}",
            UseCustomCopy = true,
            HeadingExpression = "Welcome aboard!",
            BodyContent = "<p>Glad you joined.</p>",
            CtaLabelExpression = "Shop Now",
            CtaUrlExpression = "https://shop.example.com",
            FooterCopyExpression = "Team Merchello",
            IncludeOrderSummary = false
        });
        emailCreated.Success.ShouldBeTrue();

        var docCreated = await docTemplateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "synced-invoice",
            Name = "Synced Invoice",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Pdf,
            TemplateContent = "<p>Order {{invoice.invoiceNumber}}</p>",
            PdfSettings = new DocumentTemplatePdfSettings
            {
                PaperSize = PdfPageSize.Letter,
                BankDetails = "IBAN: GB00TEST1234",
                ShowTaxColumn = true
            }
        });
        docCreated.Success.ShouldBeTrue();

        var exported = await syncService.ExportAsync();
        var exportedEmail = exported.EmailTemplates.Single(e => e.Id == emailCreated.ResultObject!.Id);
        exportedEmail.UseCustomCopy.ShouldBeTrue();
        exportedEmail.HeadingExpression.ShouldBe("Welcome aboard!");
        exportedEmail.CtaLabelExpression.ShouldBe("Shop Now");
        exportedEmail.IncludeOrderSummary.ShouldBeFalse();

        var exportedDoc = exported.DocumentTemplates.Single(d => d.Alias == "synced-invoice");
        exportedDoc.PdfSettings.ShouldNotBeNull();
        exportedDoc.PdfSettings!.PaperSize.ShouldBe(PdfPageSize.Letter);
        exportedDoc.PdfSettings.BankDetails.ShouldBe("IBAN: GB00TEST1234");
        exportedDoc.PdfSettings.ShowTaxColumn.ShouldBeTrue();

        // Delete both and re-import via ConfigSync -> restores all Phase 6 fields
        (await emailConfigService.DeleteAsync(emailCreated.ResultObject!.Id)).ShouldBeTrue();
        (await docTemplateService.DeleteAsync(docCreated.ResultObject!.Id)).Success.ShouldBeTrue();

        var importReport = await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = exported,
            DryRun = false,
            IncludeStoreSettings = false,
            IncludeTaxGroups = false,
            IncludeMarkets = false,
            IncludeCustomOrderStatuses = false,
            IncludeReturnReasons = false,
            IncludeEmailTemplates = true,
            IncludeDocumentTemplates = true
        });
        importReport.Success.ShouldBeTrue();

        var restoredEmail = await emailConfigService.GetByIdAsync(emailCreated.ResultObject!.Id);
        restoredEmail.ShouldNotBeNull();
        restoredEmail!.UseCustomCopy.ShouldBeTrue();
        restoredEmail.HeadingExpression.ShouldBe("Welcome aboard!");
        restoredEmail.BodyContent.ShouldBe("<p>Glad you joined.</p>");
        restoredEmail.CtaLabelExpression.ShouldBe("Shop Now");
        restoredEmail.CtaUrlExpression.ShouldBe("https://shop.example.com");
        restoredEmail.FooterCopyExpression.ShouldBe("Team Merchello");
        restoredEmail.IncludeOrderSummary.ShouldBeFalse();

        var restoredDoc = await docTemplateService.GetByAliasAsync("synced-invoice");
        restoredDoc.ShouldNotBeNull();
        restoredDoc!.PdfSettings.ShouldNotBeNull();
        restoredDoc.PdfSettings!.PaperSize.ShouldBe(PdfPageSize.Letter);
        restoredDoc.PdfSettings.BankDetails.ShouldBe("IBAN: GB00TEST1234");
        restoredDoc.PdfSettings.ShowTaxColumn.ShouldBeTrue();
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyNullPdfSettingsAndCustomCopyColumns_RenderWithoutErrors()
    {
        // Simulates rows created before Phase 6 migration (all new columns default/null)
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();
        var emailConfigService = _fixture.GetService<IEmailConfigurationService>();
        var emailService = _fixture.GetService<IEmailService>();

        var legacyEmail = await emailConfigService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Legacy Order Created Email",
            Topic = Constants.EmailTopics.OrderCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Order {{order.invoiceNumber}}"
            // UseCustomCopy defaults to false, Heading/Body/CTA/Footer are null
        });
        legacyEmail.Success.ShouldBeTrue();
        legacyEmail.ResultObject!.UseCustomCopy.ShouldBeFalse();
        legacyEmail.ResultObject.IncludeOrderSummary.ShouldBeTrue();
        legacyEmail.ResultObject.HeadingExpression.ShouldBeNull();
        legacyEmail.ResultObject.BodyContent.ShouldBeNull();

        // Previewing a legacy config with UseCustomCopy = false uses Razor template renderer cleanly
        var emailPreview = await emailService.PreviewAsync(legacyEmail.ResultObject.Id);
        emailPreview.Success.ShouldBeTrue();
        emailPreview.Body.ShouldNotBeNullOrWhiteSpace();

        // Built-in document template with no store override row (PdfSettings == null, TemplateContent == null)
        var legacyInvoiceTemplate = await templateService.GetByAliasAsync("invoice-pdf");
        legacyInvoiceTemplate.ShouldNotBeNull();
        legacyInvoiceTemplate!.PdfSettings.ShouldBeNull();
        legacyInvoiceTemplate.TemplateContent.ShouldBeNull();

        var samplePreview = await renderer.RenderSamplePreviewAsync(legacyInvoiceTemplate);
        samplePreview.ShouldNotBeNull();
        samplePreview!.ContentType.ShouldBe("application/pdf");
        samplePreview.Content.Length.ShouldBeGreaterThan(500);
        Encoding.ASCII.GetString(samplePreview.Content, 0, 5).ShouldBe("%PDF-");
    }
}
