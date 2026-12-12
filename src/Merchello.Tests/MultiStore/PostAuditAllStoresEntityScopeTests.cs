using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Post-audit regressions: per-entity backoffice operations executed in "All Stores" mode must resolve
/// settings, URLs, templates and branding from the ENTITY's store, never from the anchor (default) store.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditAllStoresEntityScopeTests
{
    private const string DefaultWebsiteUrl = "https://shop.example.com";
    private const string UkWebsiteUrl = "https://shop.example.com/uk";

    private readonly ServiceTestFixture _fixture;

    public PostAuditAllStoresEntityScopeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
    }

    // =========================================================================
    // MS-1: AbandonedCheckoutService resend / existing link / regenerate link
    // =========================================================================

    [Fact]
    public async Task MS1_GenerateRecoveryLink_InAllStoresScope_UsesCheckoutStoreUrlAndExpiry()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        var abandoned = await SeedAbandonedCheckoutAsync(setup.UkStore.Id);

        string recoveryLink;
        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            recoveryLink = await setup.Service.GenerateRecoveryLinkAsync(abandoned.Id, forceRegenerate: true);

            // The caller's All Stores scope must be restored once the service returns
            setup.StoreContext.IsAllStoresScope.ShouldBeTrue();
            setup.StoreContext.CurrentStoreId.ShouldBe(setup.DefaultStore.Id);
        }

        recoveryLink.ShouldStartWith($"{UkWebsiteUrl}/checkout/recover/");

        await using var db = _fixture.CreateDbContext();
        var saved = await db.AbandonedCheckouts.AsNoTracking().SingleAsync(ac => ac.Id == abandoned.Id);
        saved.RecoveryTokenExpiresUtc.ShouldNotBeNull();
        // UK store expires recovery tokens after 7 days (default store: 30 days)
        saved.RecoveryTokenExpiresUtc!.Value.ShouldBeLessThan(DateTime.UtcNow.AddDays(8));
        saved.RecoveryTokenExpiresUtc.Value.ShouldBeGreaterThan(DateTime.UtcNow.AddDays(6));
    }

    [Fact]
    public async Task MS1_GetExistingRecoveryLink_InAllStoresScope_UsesCheckoutStoreUrl()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        var abandoned = await SeedAbandonedCheckoutAsync(
            setup.UkStore.Id,
            recoveryToken: "existing-uk-token",
            recoveryTokenExpiresUtc: DateTime.UtcNow.AddDays(3));

        string? existingLink;
        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            existingLink = await setup.Service.GetExistingRecoveryLinkAsync(abandoned.Id);
        }

        existingLink.ShouldBe($"{UkWebsiteUrl}/checkout/recover/existing-uk-token");
    }

    [Fact]
    public async Task MS1_ResendRecoveryEmail_InAllStoresScope_BuildsLinksOnCheckoutStore()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        var abandoned = await SeedAbandonedCheckoutAsync(setup.UkStore.Id, currencyCode: null, currencySymbol: null);
        await SeedEmailConfigurationAsync(setup.UkStore.Id, Constants.EmailTopics.CheckoutAbandonedFirst);

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            var resend = await setup.Service.ResendRecoveryEmailAsync(abandoned.Id);

            resend.Success.ShouldBeTrue();
            resend.ResultObject!.RecoveryEmailsSent.ShouldBe(1);
        }

        var captured = setup.CapturedFirst.ShouldHaveSingleItem();
        captured.Notification.RecoveryLink.ShouldNotBeNull();
        captured.Notification.RecoveryLink!.ShouldStartWith($"{UkWebsiteUrl}/checkout/recover/");
        captured.Notification.UnsubscribeLink.ShouldNotBeNull();
        captured.Notification.UnsubscribeLink!.ShouldStartWith($"{UkWebsiteUrl}/checkout/recovery/unsubscribe?token=");
        // Checkout without a stored presentment currency falls back to ITS store currency (GBP), not the default store's (USD)
        captured.Notification.FormattedTotal.ShouldBe(_fixture.GetService<ICurrencyService>().FormatAmount(50m, "GBP"));
        // Email handlers run inside the checkout's store scope (same as the per-store background job)
        captured.StoreId.ShouldBe(setup.UkStore.Id);
        captured.IsAllStoresScope.ShouldBeFalse();
    }

    [Fact]
    public async Task MS1_ResendRecoveryEmail_InAllStoresScope_UsesCheckoutStoreEmailLimit()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        // UK store allows a single recovery email (default store: 3) and one has already been sent
        var abandoned = await SeedAbandonedCheckoutAsync(setup.UkStore.Id, recoveryEmailsSent: 1);
        await SeedEmailConfigurationAsync(setup.UkStore.Id, Constants.EmailTopics.CheckoutAbandonedReminder);

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            var resend = await setup.Service.ResendRecoveryEmailAsync(abandoned.Id);

            resend.Success.ShouldBeFalse();
            resend.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("Maximum recovery emails (1)"));
        }

        setup.Publisher.Verify(
            p => p.PublishAsync(It.IsAny<CheckoutAbandonedReminderNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MS1_ResendRecoveryEmail_InAllStoresScope_DoesNotMatchAnotherStoresEmailConfiguration()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        var abandoned = await SeedAbandonedCheckoutAsync(setup.UkStore.Id);
        // Only the DEFAULT store has an enabled configuration for the topic; the checkout's (UK) store has none
        await SeedEmailConfigurationAsync(setup.DefaultStore.Id, Constants.EmailTopics.CheckoutAbandonedFirst);

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            var resend = await setup.Service.ResendRecoveryEmailAsync(abandoned.Id);

            resend.Success.ShouldBeFalse();
            resend.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("No enabled email configuration found"));
        }

        setup.CapturedFirst.ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        (await db.AbandonedCheckouts.AsNoTracking().SingleAsync(ac => ac.Id == abandoned.Id)).RecoveryEmailsSent.ShouldBe(0);
    }

    [Fact]
    public async Task MS1_RestrictedAllStoresCaller_CannotReachCheckoutOfInaccessibleStore()
    {
        var setup = await CreateAbandonedCheckoutSetupAsync();
        var abandoned = await SeedAbandonedCheckoutAsync(
            setup.UkStore.Id,
            recoveryToken: "restricted-uk-token",
            recoveryTokenExpiresUtc: DateTime.UtcNow.AddDays(3));
        await SeedEmailConfigurationAsync(setup.UkStore.Id, Constants.EmailTopics.CheckoutAbandonedFirst);

        var euStore = (await _fixture.GetService<IMerchelloMultiStoreService>().CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "eu-postaudit",
            DisplayName = "EU Store PostAudit"
        })).ResultObject!;

        // Restricted "All Stores" view (as the middleware sets it up): default + EU stores only, UK excluded
        setup.StoreContext.SetStore(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true, isAllStoresScope: true);
        setup.StoreContext.SetAllowedStores([setup.DefaultStore.Id, euStore.Id], includesDefaultStore: true);
        try
        {
            var ex = await Should.ThrowAsync<InvalidOperationException>(
                () => setup.Service.GenerateRecoveryLinkAsync(abandoned.Id, forceRegenerate: true));
            ex.Message.ShouldContain("not found");

            (await setup.Service.GetExistingRecoveryLinkAsync(abandoned.Id)).ShouldBeNull();

            var resend = await setup.Service.ResendRecoveryEmailAsync(abandoned.Id);
            resend.Success.ShouldBeFalse();
            resend.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("not found"));
        }
        finally
        {
            setup.StoreContext.SetStore(Guid.Empty, Constants.MultiStore.DefaultStoreKey, isDefaultStore: true, isMultiStoreActive: false, isAllStoresScope: false);
            setup.StoreContext.SetAllowedStores(null);
        }

        setup.CapturedFirst.ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        var untouched = await db.AbandonedCheckouts.AsNoTracking().SingleAsync(ac => ac.Id == abandoned.Id);
        untouched.RecoveryToken.ShouldBe("restricted-uk-token");
        untouched.RecoveryEmailsSent.ShouldBe(0);
    }

    // =========================================================================
    // MS-2: order documents / quote PDF resolve template + branding from the document's own store
    // =========================================================================

    [Fact]
    public async Task MS2_InvoicePdf_InAllStoresScope_UsesInvoiceStoreBranding()
    {
        var setup = await CreateDocumentSetupAsync();
        var ukInvoice = await SeedInvoiceAsync(setup.UkStore.Id);

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            var rendered = await setup.Renderer.RenderInvoicePdfAsync(ukInvoice.Id);

            rendered.ShouldNotBeNull();
            rendered!.ContentType.ShouldBe("application/pdf");
            rendered.Content.Length.ShouldBeGreaterThan(0);
            setup.StoreContext.IsAllStoresScope.ShouldBeTrue();
        }

        var header = setup.Pdf.Headers.ShouldHaveSingleItem();
        header.CompanyName.ShouldBe(UkStoreName);
        header.CompanyAddress.ShouldBe(UkStoreAddress);
    }

    [Fact]
    public async Task MS2_PackingSlipPdf_InAllStoresScope_UsesOrderStoreBranding()
    {
        var setup = await CreateDocumentSetupAsync();
        var ukInvoice = await SeedInvoiceAsync(setup.UkStore.Id);
        var ukOrderId = ukInvoice.Orders!.Single().Id;

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            (await setup.Renderer.RenderPackingSlipPdfAsync(ukOrderId)).ShouldNotBeNull();
        }

        var header = setup.Pdf.Headers.ShouldHaveSingleItem();
        header.Title.ShouldBe("PACKING SLIP");
        header.CompanyName.ShouldBe(UkStoreName);
        header.CompanyAddress.ShouldBe(UkStoreAddress);
    }

    [Fact]
    public async Task MS2_SameAliasRazorTemplates_InAllStoresScope_RenderWithInvoiceStoreTemplate()
    {
        var setup = await CreateDocumentSetupAsync();
        await SeedRazorInvoiceTemplateAsync(setup, setup.DefaultStore, DefaultInvoiceViewPath);
        await SeedRazorInvoiceTemplateAsync(setup, setup.UkStore, UkInvoiceViewPath);
        var ukInvoice = await SeedInvoiceAsync(setup.UkStore.Id);
        var defaultInvoice = await SeedInvoiceAsync(setup.DefaultStore.Id);

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            var ukRendered = await setup.Renderer.RenderInvoicePdfAsync(ukInvoice.Id);
            ukRendered!.ContentType.ShouldBe("text/html; charset=utf-8");

            var defaultRendered = await setup.Renderer.RenderInvoicePdfAsync(defaultInvoice.Id);
            defaultRendered!.ContentType.ShouldBe("text/html; charset=utf-8");
        }

        setup.RazorRenders.Count.ShouldBe(2);

        setup.RazorRenders[0].ViewPath.ShouldBe(UkInvoiceViewPath);
        setup.RazorRenders[0].Model.ShouldBeOfType<Invoice>().Id.ShouldBe(ukInvoice.Id);
        // Custom views can read store settings while rendering, so they render inside the invoice's store scope
        setup.RazorRenders[0].StoreId.ShouldBe(setup.UkStore.Id);
        setup.RazorRenders[0].IsAllStoresScope.ShouldBeFalse();

        setup.RazorRenders[1].ViewPath.ShouldBe(DefaultInvoiceViewPath);
        setup.RazorRenders[1].Model.ShouldBeOfType<Invoice>().Id.ShouldBe(defaultInvoice.Id);
        setup.RazorRenders[1].StoreId.ShouldBe(setup.DefaultStore.Id);
    }

    [Fact]
    public async Task MS2_BatchPrint_MixedStores_BrandsEachDocumentWithItsOwnStore()
    {
        var setup = await CreateDocumentSetupAsync();
        var ukInvoice = await SeedInvoiceAsync(setup.UkStore.Id);
        var defaultInvoice = await SeedInvoiceAsync(setup.DefaultStore.Id);
        var legacyInvoice = await SeedInvoiceAsync(storeId: null); // legacy rows without a StoreId belong to the default store
        List<Guid> invoiceIds = [ukInvoice.Id, defaultInvoice.Id, legacyInvoice.Id];

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            (await setup.Renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = invoiceIds,
                TemplateAlias = DocumentTemplateService.InvoicePdfAlias
            })).ShouldNotBeNull();

            setup.Pdf.Headers.Select(h => (h.Title, h.CompanyName, h.CompanyAddress)).ShouldBe(
            [
                ("INVOICE", UkStoreName, UkStoreAddress),
                ("INVOICE", DefaultStoreName, DefaultStoreAddress),
                ("INVOICE", DefaultStoreName, DefaultStoreAddress)
            ]);

            setup.Pdf.Headers.Clear();
            (await setup.Renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = invoiceIds,
                TemplateAlias = DocumentTemplateService.PackingSlipPdfAlias
            })).ShouldNotBeNull();

            setup.Pdf.Headers.Select(h => (h.Title, h.CompanyName, h.CompanyAddress)).ShouldBe(
            [
                ("PACKING SLIP", UkStoreName, UkStoreAddress),
                ("PACKING SLIP", DefaultStoreName, DefaultStoreAddress),
                ("PACKING SLIP", DefaultStoreName, DefaultStoreAddress)
            ]);
        }
    }

    [Fact]
    public async Task MS2_BatchPrint_MixedStores_RazorTemplates_RenderEachStoreWithItsOwnTemplate()
    {
        var setup = await CreateDocumentSetupAsync();
        await SeedRazorInvoiceTemplateAsync(setup, setup.DefaultStore, DefaultInvoiceViewPath);
        await SeedRazorInvoiceTemplateAsync(setup, setup.UkStore, UkInvoiceViewPath);
        var ukInvoice1 = await SeedInvoiceAsync(setup.UkStore.Id);
        var defaultInvoice = await SeedInvoiceAsync(setup.DefaultStore.Id);
        var ukInvoice2 = await SeedInvoiceAsync(setup.UkStore.Id);

        RenderedDocumentResult? rendered;
        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            rendered = await setup.Renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = [ukInvoice1.Id, defaultInvoice.Id, ukInvoice2.Id],
                TemplateAlias = DocumentTemplateService.InvoicePdfAlias
            });
        }

        rendered.ShouldNotBeNull();
        rendered!.ContentType.ShouldBe("text/html; charset=utf-8");

        setup.RazorRenders.Count.ShouldBe(2);
        setup.RazorRenders[0].ViewPath.ShouldBe(UkInvoiceViewPath);
        setup.RazorRenders[0].StoreId.ShouldBe(setup.UkStore.Id);
        setup.RazorRenders[0].Model.ShouldBeOfType<List<Invoice>>().Select(i => i.Id).ShouldBe([ukInvoice1.Id, ukInvoice2.Id]);
        setup.RazorRenders[1].ViewPath.ShouldBe(DefaultInvoiceViewPath);
        setup.RazorRenders[1].StoreId.ShouldBe(setup.DefaultStore.Id);
        setup.RazorRenders[1].Model.ShouldBeOfType<List<Invoice>>().Select(i => i.Id).ShouldBe([defaultInvoice.Id]);

        var html = System.Text.Encoding.UTF8.GetString(rendered.Content);
        html.ShouldContain($"<article>{UkInvoiceViewPath}</article>");
        html.ShouldContain($"<article>{DefaultInvoiceViewPath}</article>");
    }

    [Fact]
    public async Task MS2_SingleStoreScope_BehaviourIsUnchanged()
    {
        var setup = await CreateDocumentSetupAsync();
        await SeedRazorInvoiceTemplateAsync(setup, setup.UkStore, UkInvoiceViewPath);
        var ukInvoice1 = await SeedInvoiceAsync(setup.UkStore.Id);
        var ukInvoice2 = await SeedInvoiceAsync(setup.UkStore.Id);

        using (setup.StoreContext.BeginScope(setup.UkStore.Id, setup.UkStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // Razor override: ONE render for the whole batch, with the invoices in requested order
            var html = await setup.Renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = [ukInvoice2.Id, ukInvoice1.Id],
                TemplateAlias = DocumentTemplateService.InvoicePdfAlias
            });
            System.Text.Encoding.UTF8.GetString(html!.Content).ShouldBe($"<article>{UkInvoiceViewPath}</article>");
            var batchRender = setup.RazorRenders.ShouldHaveSingleItem();
            batchRender.ViewPath.ShouldBe(UkInvoiceViewPath);
            batchRender.Model.ShouldBeOfType<List<Invoice>>().Select(i => i.Id).ShouldBe([ukInvoice2.Id, ukInvoice1.Id]);

            // Built-in PDF: every page carries the current store's branding
            (await setup.Renderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
            {
                InvoiceIds = [ukInvoice1.Id, ukInvoice2.Id],
                TemplateAlias = DocumentTemplateService.PackingSlipPdfAlias
            })).ShouldNotBeNull();
            setup.Pdf.Headers.Select(h => (h.CompanyName, h.CompanyAddress)).ShouldBe(
            [
                (UkStoreName, UkStoreAddress),
                (UkStoreName, UkStoreAddress)
            ]);

            setup.StoreContext.CurrentStoreId.ShouldBe(setup.UkStore.Id);
        }
    }

    [Fact]
    public async Task MS2_QuotePdf_InAllStoresScope_UsesDraftStoreBranding()
    {
        var setup = await CreateDocumentSetupAsync();
        var draftService = ActivatorUtilities.CreateInstance<DraftOrderService>(
            _fixture.GetService<IServiceProvider>(),
            setup.StoreSettingsService,
            setup.Pdf);

        DraftOrder draft;
        using (setup.StoreContext.BeginScope(setup.UkStore.Id, setup.UkStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var created = await draftService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerEmail = "quote-buyer@uk.example.com",
                CurrencyCode = "GBP",
                LineItems =
                [
                    new CreateDraftOrderLineItemDto { Name = "Custom Widget", Sku = "UK-QUOTE-1", Quantity = 1, UnitPrice = 25m }
                ]
            });
            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
            draft = created.ResultObject!;
            draft.StoreId.ShouldBe(setup.UkStore.Id);
        }

        using (setup.StoreContext.BeginScope(setup.DefaultStore.Id, setup.DefaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        using (setup.StoreContext.BeginAllStoresScope())
        {
            (await draftService.RenderQuotePdfAsync(draft.Id)).ShouldNotBeNull();
        }

        var header = setup.Pdf.Headers.ShouldHaveSingleItem();
        header.CompanyName.ShouldBe(UkStoreName);
        header.CompanyAddress.ShouldBe(UkStoreAddress);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private const string DefaultStoreName = "Default Store Ltd";
    private const string DefaultStoreAddress = "1 Default Road, Boston";
    private const string UkStoreName = "UK Store Ltd";
    private const string UkStoreAddress = "2 UK Street, London";
    private const string DefaultInvoiceViewPath = "~/Views/Merchello/Print/DefaultInvoice.cshtml";
    private const string UkInvoiceViewPath = "~/Views/Merchello/Print/UkInvoice.cshtml";

    private sealed record RazorRender(string ViewPath, object Model, Guid StoreId, bool IsAllStoresScope);

    private sealed record DocumentSetup(
        PdfOrderDocumentRenderer Renderer,
        IStoreContext StoreContext,
        IMerchelloStoreSettingsService StoreSettingsService,
        MerchelloStore DefaultStore,
        MerchelloStore UkStore,
        RecordingPdfService Pdf,
        List<RazorRender> RazorRenders);

    private async Task<DocumentSetup> CreateDocumentSetupAsync()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukStore = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-postaudit",
            DisplayName = "UK Store PostAudit",
            StoreCurrencyCode = "GBP"
        })).ResultObject!;
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        defaultStore.Id.ShouldNotBe(ukStore.Id);

        var storeSettingsService = CreatePerStoreSettingsService(
            storeContext,
            new Dictionary<string, MerchelloStoreRuntimeSettings>(StringComparer.OrdinalIgnoreCase)
            {
                [defaultStore.StoreKey] = new()
                {
                    Merchello = new MerchelloSettings
                    {
                        StoreCurrencyCode = "USD",
                        Store = new StoreSettings { Name = DefaultStoreName, Address = DefaultStoreAddress, WebsiteUrl = DefaultWebsiteUrl }
                    }
                },
                [ukStore.StoreKey] = new()
                {
                    Merchello = new MerchelloSettings
                    {
                        StoreCurrencyCode = "GBP",
                        Store = new StoreSettings { Name = UkStoreName, Address = UkStoreAddress, WebsiteUrl = UkWebsiteUrl }
                    }
                }
            });

        List<RazorRender> razorRenders = [];
        var razorRenderer = new Mock<IDocumentRazorViewRenderer>();
        razorRenderer
            .Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<string, object, CancellationToken>((viewPath, model, _) =>
                razorRenders.Add(new RazorRender(viewPath, model, storeContext.CurrentStoreId, storeContext.IsAllStoresScope)))
            .ReturnsAsync((string viewPath, object _, CancellationToken _) => $"<article>{viewPath}</article>");

        var pdf = new RecordingPdfService(_fixture.GetService<IPdfService>());
        var renderer = new PdfOrderDocumentRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pdf,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IDocumentTemplateService>(),
            Options.Create(new MerchelloSettings()),
            storeSettingsService: storeSettingsService,
            razorViewRenderer: razorRenderer.Object,
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        return new DocumentSetup(renderer, storeContext, storeSettingsService, defaultStore, ukStore, pdf, razorRenders);
    }

    private async Task<Invoice> SeedInvoiceAsync(Guid? storeId)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 120m);
        invoice.StoreId = storeId;
        var order = builder.CreateOrder(invoice);
        order.StoreId = storeId;
        builder.CreateLineItem(order, name: "Widget", quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();
        return invoice;
    }

    private async Task SeedRazorInvoiceTemplateAsync(DocumentSetup setup, MerchelloStore store, string viewPath)
    {
        using var storeScope = setup.StoreContext.BeginScope(store.Id, store.StoreKey, isDefaultStore: store.IsDefault, isMultiStoreActive: true);
        var created = await _fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = DocumentTemplateService.InvoicePdfAlias,
            Name = $"{store.DisplayName} invoice",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            ViewPath = viewPath
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
    }

    /// <summary>
    /// Records the branding passed to <see cref="IPdfService.DrawHeader"/> while delegating to the real PDF service.
    /// </summary>
    private sealed class RecordingPdfService(IPdfService inner) : IPdfService
    {
        public List<(string Title, string CompanyName, string? CompanyAddress)> Headers { get; } = [];

        public PdfFonts Fonts => inner.Fonts;

        public PdfMargins Margins => inner.Margins;

        public PdfDocument CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4) =>
            inner.CreateDocument(title, pageSize);

        public (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document) => inner.AddPage(document);

        public double DrawHeader(XGraphics graphics, PdfPage page, string title, string companyName, string? companyAddress = null)
        {
            Headers.Add((title, companyName, companyAddress));
            return inner.DrawHeader(graphics, page, title, companyName, companyAddress);
        }

        public void DrawFooter(XGraphics graphics, PdfPage page, int pageNumber, int totalPages, DateTime generatedDate) =>
            inner.DrawFooter(graphics, page, pageNumber, totalPages, generatedDate);

        public double DrawTable(
            XGraphics graphics,
            double startY,
            IReadOnlyList<PdfTableColumn> columns,
            IReadOnlyList<string[]> rows,
            double leftMargin = 40) =>
            inner.DrawTable(graphics, startY, columns, rows, leftMargin);

        public void DrawText(XGraphics graphics, string text, double x, double y, XFont? font = null, XBrush? brush = null) =>
            inner.DrawText(graphics, text, x, y, font, brush);

        public void DrawLine(XGraphics graphics, double y, double leftMargin, double rightMargin, PdfPage page, double thickness = 0.5) =>
            inner.DrawLine(graphics, y, leftMargin, rightMargin, page, thickness);

        public byte[] SaveToBytes(PdfDocument document) => inner.SaveToBytes(document);
    }

    private sealed record CapturedRecoveryNotification(
        CheckoutAbandonedFirstNotification Notification,
        Guid StoreId,
        bool IsAllStoresScope);

    private sealed record AbandonedCheckoutSetup(
        AbandonedCheckoutService Service,
        IStoreContext StoreContext,
        MerchelloStore DefaultStore,
        MerchelloStore UkStore,
        Mock<IMerchelloNotificationPublisher> Publisher,
        List<CapturedRecoveryNotification> CapturedFirst);

    private async Task<AbandonedCheckoutSetup> CreateAbandonedCheckoutSetupAsync()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukStore = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-postaudit",
            DisplayName = "UK Store PostAudit",
            StoreCurrencyCode = "GBP"
        })).ResultObject!;
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        defaultStore.Id.ShouldNotBe(ukStore.Id);

        var runtimeByStoreKey = new Dictionary<string, MerchelloStoreRuntimeSettings>(StringComparer.OrdinalIgnoreCase)
        {
            [defaultStore.StoreKey] = new()
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "USD",
                    Store = new StoreSettings { Name = "Default Store Ltd", WebsiteUrl = DefaultWebsiteUrl }
                },
                AbandonedCheckout = new AbandonedCheckoutSettings { RecoveryExpiryDays = 30, MaxRecoveryEmails = 3 }
            },
            [ukStore.StoreKey] = new()
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    Store = new StoreSettings { Name = "UK Store Ltd", WebsiteUrl = UkWebsiteUrl }
                },
                AbandonedCheckout = new AbandonedCheckoutSettings { RecoveryExpiryDays = 7, MaxRecoveryEmails = 1 }
            }
        };

        List<CapturedRecoveryNotification> capturedFirst = [];
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedFirstNotification, CancellationToken>((n, _) =>
                capturedFirst.Add(new CapturedRecoveryNotification(n, storeContext.CurrentStoreId, storeContext.IsAllStoresScope)))
            .Returns(Task.CompletedTask);

        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisher.Object,
            Options.Create(new AbandonedCheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance,
            storeSettingsService: CreatePerStoreSettingsService(storeContext, runtimeByStoreKey),
            currencyService: _fixture.GetService<ICurrencyService>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        return new AbandonedCheckoutSetup(service, storeContext, defaultStore, ukStore, publisher, capturedFirst);
    }

    /// <summary>
    /// Mirrors <c>MerchelloStoreSettingsService.GetRuntimeSettingsAsync</c>, which resolves settings
    /// for the store that is CURRENT when it is called.
    /// </summary>
    private static IMerchelloStoreSettingsService CreatePerStoreSettingsService(
        IStoreContext storeContext,
        Dictionary<string, MerchelloStoreRuntimeSettings> runtimeByStoreKey)
    {
        var mock = new Mock<IMerchelloStoreSettingsService>();
        mock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => runtimeByStoreKey[storeContext.CurrentStoreKey]);
        return mock.Object;
    }

    private async Task<AbandonedCheckout> SeedAbandonedCheckoutAsync(
        Guid storeId,
        int recoveryEmailsSent = 0,
        string? recoveryToken = null,
        DateTime? recoveryTokenExpiresUtc = null,
        string? currencyCode = "GBP",
        string? currencySymbol = "£")
    {
        var basket = new Basket { Id = Guid.NewGuid(), StoreId = storeId, Currency = "GBP", CurrencySymbol = "£" };
        _fixture.DbContext.Baskets.Add(basket);
        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            StoreId = storeId,
            BasketId = basket.Id,
            Email = "uk-buyer@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddHours(-3),
            LastActivityUtc = DateTime.UtcNow.AddHours(-2),
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 50m,
            CurrencyCode = currencyCode,
            CurrencySymbol = currencySymbol,
            RecoveryEmailsSent = recoveryEmailsSent,
            LastRecoveryEmailSentUtc = recoveryEmailsSent > 0 ? DateTime.UtcNow.AddHours(-1) : null,
            RecoveryToken = recoveryToken,
            RecoveryTokenExpiresUtc = recoveryTokenExpiresUtc
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();
        return abandoned;
    }

    private async Task SeedEmailConfigurationAsync(Guid storeId, string topic)
    {
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = storeId,
            Name = $"Recovery {topic} {storeId:N}",
            Topic = topic,
            TemplatePath = "AbandonedCartFirst.cshtml",
            ToExpression = "{{notification.customerEmail}}",
            SubjectExpression = "Come back",
            Enabled = true
        });
        await _fixture.DbContext.SaveChangesAsync();
    }
}
