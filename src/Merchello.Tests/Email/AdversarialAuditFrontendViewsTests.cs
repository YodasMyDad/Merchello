using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Email;

[Collection("Integration Tests")]
public class AdversarialAuditFrontendViewsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AdversarialAuditFrontendViewsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void MjmlHelper_EmailStartAndButton_EmitLangDirAndContrastingTextColor()
    {
        var lightThemeHelper = CreateMjmlHelper(primaryColor: "#facc15", websiteUrl: "https://shop.example.com");

        var rtlStart = RenderHtml(lightThemeHelper.EmailStart("Welcome", "Preview", culture: "ar-SA"));
        rtlStart.ShouldContain("<mjml lang=\"ar-SA\" dir=\"rtl\">");
        rtlStart.ShouldContain("background-color=\"#facc15\" color=\"#111827\"");

        var lightButton = RenderHtml(lightThemeHelper.Button("Shop Now", "/shop"));
        lightButton.ShouldContain("background-color=\"#facc15\" color=\"#111827\"");

        var darkOverrideButton = RenderHtml(lightThemeHelper.Button("Dark CTA", "/shop", backgroundColor: "#111827"));
        darkOverrideButton.ShouldContain("background-color=\"#111827\" color=\"#ffffff\"");
    }

    [Fact]
    public void MjmlHelper_Footer_UsesDefaultPromptOrCustomUnsubscribePrompt()
    {
        var helper = CreateMjmlHelper(primaryColor: "#111827", websiteUrl: "https://shop.example.com");
        var store = new EmailStoreContext
        {
            Name = "Atelier Shop",
            WebsiteUrl = "https://shop.example.com"
        };

        var defaultFooter = RenderHtml(helper.Footer(store, "https://shop.example.com/unsubscribe?token=abc"));
        defaultFooter.ShouldContain("Don&#x27;t want cart reminder emails?");
        defaultFooter.ShouldContain("https://shop.example.com/unsubscribe?token=abc");

        var waitlistFooter = RenderHtml(helper.Footer(
            store,
            "https://shop.example.com/waitlist/unsubscribe?token=xyz",
            "Don't want back-in-stock waitlist alerts?"));
        waitlistFooter.ShouldContain("Don&#x27;t want back-in-stock waitlist alerts?");
        waitlistFooter.ShouldNotContain("cart reminder");
    }

    [Fact]
    public void MjmlHelper_LineItemsTable_RendersCustomPropertiesCultureDatesAndHidesPricesWhenRequested()
    {
        var helper = CreateMjmlHelper(primaryColor: "#111827", websiteUrl: "https://shop.example.com");
        var parent = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "MUG-01",
            Name = "Custom Mug",
            Quantity = 2,
            Amount = 25m,
            LineItemType = LineItemType.Product,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.ProductRootName] = "Artisan Mug",
                [Constants.ExtendedDataKeys.SelectedOptions] = JsonSerializer.Serialize(new List<SelectedOption>
                {
                    new() { OptionName = "Finish", ValueName = "Matte Black" }
                }),
                [Constants.ExtendedDataKeys.IsBackorder] = true,
                [Constants.ExtendedDataKeys.ExpectedReleaseDateUtc] = "2026-08-15T00:00:00Z"
            }
        };
        parent.SetCustomProperties(new Dictionary<string, string>
        {
            ["engraving_text"] = "Happy Birthday",
            ["artworkFile"] = "merchello-upload:8f2e9c1b:company-crest.png"
        });

        var addon = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "GIFT-WRAP",
            Name = "Gift Wrap",
            Quantity = 1,
            Amount = 5m,
            LineItemType = LineItemType.Addon,
            DependantLineItemSku = parent.Sku,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.ParentLineItemId] = parent.Id.ToString()
            }
        };

        var giftHtml = RenderHtml(helper.LineItemsTable([parent, addon], "GBP", "£", hidePrices: true, culture: "en-GB"));
        giftHtml.ShouldContain("Artisan Mug");
        giftHtml.ShouldContain("Finish: Matte Black");
        giftHtml.ShouldContain("Engraving Text: Happy Birthday");
        giftHtml.ShouldContain("Artwork File: company-crest.png");
        giftHtml.ShouldNotContain("merchello-upload:");
        giftHtml.ShouldContain("Backorder");
        giftHtml.ShouldContain("Gift Wrap");
        giftHtml.ShouldNotContain("£55.00");
        giftHtml.ShouldNotContain("£5.00");
        giftHtml.ShouldNotContain(">Price<");
    }

    [Fact]
    public void MjmlHelper_OrderSummary_IncludesPaymentFeeTaxIncludedCueAndGiftCardCredits()
    {
        var helper = CreateMjmlHelper(primaryColor: "#111827", websiteUrl: "https://shop.example.com");
        var line = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "COAT-01",
            Name = "Wool Coat",
            Quantity = 1,
            Amount = 100m,
            LineItemType = LineItemType.Product
        };
        line.SetCustomProperties(new Dictionary<string, string>
        {
            ["monogram_initials"] = "L.M."
        });

        var invoice = new Invoice
        {
            InvoiceNumber = "INV-5001",
            CurrencyCode = "GBP",
            CurrencySymbol = "£",
            SubTotal = 100m,
            Tax = 20m,
            PricesIncludeTax = true,
            PaymentFee = 2.50m,
            Total = 102.50m,
            Orders =
            [
                new Order
                {
                    ShippingCost = 0m,
                    LineItems = [line]
                }
            ],
            Payments =
            [
                new Payment
                {
                    PaymentType = PaymentType.Payment,
                    PaymentSuccess = true,
                    CaptureStatus = PaymentCaptureStatus.Captured,
                    PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
                    PaymentMethod = "Store Credit (****-1234)",
                    Amount = 40m
                }
            ]
        };

        var summaryHtml = WebUtility.HtmlDecode(RenderHtml(helper.OrderSummary(invoice)));
        summaryHtml.ShouldContain("Monogram Initials: L.M.");
        summaryHtml.ShouldContain("Tax (included)");
        summaryHtml.ShouldContain("Payment Fee");
        summaryHtml.ShouldContain("£2.50");
        summaryHtml.ShouldContain("Store Credit (****-1234)");
        summaryHtml.ShouldContain("-£40.00");
        summaryHtml.ShouldContain("Remaining due");
        summaryHtml.ShouldContain("£62.50 GBP");
    }

    [Fact]
    public async Task PdfOrderDocumentRenderer_GiftPickupPackingSlip_UsesPickupHeadingRedactsPriceTokensAndShowsLineMetadata()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Flagship Boutique", "GB");
        var shippingOption = builder.CreateShippingOption("Click & Collect", warehouse, fixedCost: 0m);
        var customer = builder.CreateCustomer("pickup-gift@example.com", "Jordan", "Miles");
        var invoice = builder.CreateInvoice("pickup-gift@example.com", total: 85m, customer: customer);
        invoice.CurrencyCode = "GBP";
        invoice.CurrencySymbol = "£";
        invoice.SubTotal = 85m;
        invoice.Tax = 14.17m;
        invoice.IsGift = true;
        invoice.GiftMessage = "Enjoy your birthday gift!";
        invoice.Culture = "en-GB";

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        order.FulfillmentType = ShipmentType.LocalPickup;

        var item = builder.CreateLineItem(order, name: "Engraved Tumbler", quantity: 1, amount: 85m);
        item.Sku = "TUMB-01";
        item.ExtendedData[Constants.ExtendedDataKeys.ProductRootName] = "Engraved Tumbler";
        item.ExtendedData[Constants.ExtendedDataKeys.SelectedOptions] = JsonSerializer.Serialize(new List<SelectedOption>
        {
            new() { OptionName = "Colour", ValueName = "Forest Green" }
        });
        item.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
        item.ExtendedData[Constants.ExtendedDataKeys.ExpectedReleaseDateUtc] = "2026-09-20T00:00:00Z";
        item.SetCustomProperties(new Dictionary<string, string>
        {
            ["engraving_text"] = "Happy Birthday",
            ["logoFile"] = "merchello-upload:abc12345:crest.png"
        });
        await builder.SaveChangesAsync();

        var createdTemplate = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "gift-pickup-slip-html",
            Name = "Gift Pickup Slip (HTML)",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Order,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = """
                <h1>Packing Slip {{invoice.invoiceNumber}}</h1>
                <p>TotalToken:[{{invoice.total}}] SubTotalToken:[{{invoice.subTotal}}]</p>
                {{block:addresses}}
                {{block:lineItems}}
                {{block:totals}}
                """
        });
        createdTemplate.Success.ShouldBeTrue();

        var renderedHtml = await renderer.RenderPackingSlipPdfAsync(
            order.Id,
            hidePrices: false, // invoice.IsGift must still enforce price hiding + token redaction
            templateAlias: "gift-pickup-slip-html");

        renderedHtml.ShouldNotBeNull();
        renderedHtml!.ContentType.ShouldContain("text/html");
        var html = Encoding.UTF8.GetString(renderedHtml.Content);

        html.ShouldContain("Pickup Location");
        html.ShouldNotContain("Ship To");
        html.ShouldContain("TotalToken:[]");
        html.ShouldContain("SubTotalToken:[]");
        html.ShouldNotContain("£85.00");
        html.ShouldContain("Colour: Forest Green");
        html.ShouldContain("Engraving Text: Happy Birthday");
        html.ShouldContain("Logo File: crest.png");
        html.ShouldNotContain("merchello-upload:");
        html.ShouldContain("Backorder");

        // Built-in Packing Slip PDF should also render cleanly without error
        var renderedPdf = await renderer.RenderPackingSlipPdfAsync(order.Id, hidePrices: true);
        renderedPdf.ShouldNotBeNull();
        renderedPdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(renderedPdf.Content, 0, 5).ShouldBe("%PDF-");
    }

    [Fact]
    public async Task PdfOrderDocumentRenderer_GrossInvoiceWithStoreCredit_ShowsTaxIncludedCueAndAppliedCredit()
    {
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var renderer = _fixture.GetService<IOrderDocumentRenderer>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("London WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var customer = builder.CreateCustomer("gross-credit@example.com", "Sam", "Taylor");
        var invoice = builder.CreateInvoice("gross-credit@example.com", total: 125m, customer: customer);
        invoice.CurrencyCode = "GBP";
        invoice.CurrencySymbol = "£";
        invoice.SubTotal = 120m;
        invoice.Tax = 20m;
        invoice.PricesIncludeTax = true;

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var item = builder.CreateLineItem(order, name: "Merino Sweater", quantity: 1, amount: 120m);
        item.Sku = "SWTR-01";

        var creditPayment = builder.CreatePayment(
            invoice,
            amount: 50m,
            currencyCode: "GBP",
            paymentMethod: "Store Credit (****-4321)");
        creditPayment.PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard;
        creditPayment.PaymentSuccess = true;
        creditPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        await builder.SaveChangesAsync();

        var htmlTemplate = await templateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "gross-credit-invoice-html",
            Name = "Gross Credit Invoice (HTML)",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "{{block:addresses}}{{block:lineItems}}{{block:totals}}"
        });
        htmlTemplate.Success.ShouldBeTrue();

        var htmlResult = await renderer.RenderInvoicePdfAsync(invoice.Id, templateAlias: "gross-credit-invoice-html");
        htmlResult.ShouldNotBeNull();
        var html = WebUtility.HtmlDecode(Encoding.UTF8.GetString(htmlResult!.Content));

        html.ShouldContain("Tax (included)");
        html.ShouldContain("Store Credit (****-4321)");
        html.ShouldContain("-£50.00");
        html.ShouldContain("Remaining due");
        html.ShouldContain("£75.00 GBP");

        // Built-in PDF invoice should also render cleanly
        var pdfResult = await renderer.RenderInvoicePdfAsync(invoice.Id);
        pdfResult.ShouldNotBeNull();
        pdfResult!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(pdfResult.Content, 0, 5).ShouldBe("%PDF-");
    }

    [Fact]
    public async Task MerchelloProductCardViewComponent_HasRequiredOptions_DetectsRequiredAddonsAndCustomInputs()
    {
        var simpleRoot = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Plain Tee",
            ProductOptions =
            [
                new ProductOption { Name = "Size", IsVariant = true, IsRequired = true, InputType = OptionInputType.Select },
                new ProductOption { Name = "Gift Box", IsVariant = false, IsRequired = false, InputType = OptionInputType.Select }
            ]
        };
        var simpleProduct = new Product { Id = Guid.NewGuid(), ProductRootId = simpleRoot.Id, ProductRoot = simpleRoot };
        MerchelloProductCardViewComponent.HasRequiredOptions(simpleProduct).ShouldBeFalse();

        var requiredAddonRoot = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Bundle Chair",
            ProductOptions =
            [
                new ProductOption { Name = "Assembly Plan", IsVariant = false, IsRequired = true, InputType = OptionInputType.Select }
            ]
        };
        var requiredAddonProduct = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = requiredAddonRoot.Id,
            ProductRoot = requiredAddonRoot,
            Price = 150m,
            AvailableForPurchase = true,
            CanPurchase = true
        };
        requiredAddonRoot.Products = [requiredAddonProduct];
        MerchelloProductCardViewComponent.HasRequiredOptions(requiredAddonProduct).ShouldBeTrue();

        var customTextRoot = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Monogrammed Wallet",
            ProductOptions =
            [
                new ProductOption { Name = "Monogram", IsVariant = false, IsRequired = false, InputType = OptionInputType.Text }
            ]
        };
        var customTextProduct = new Product { Id = Guid.NewGuid(), ProductRootId = customTextRoot.Id, ProductRoot = customTextRoot };
        MerchelloProductCardViewComponent.HasRequiredOptions(customTextProduct).ShouldBeTrue();

        // InvokeAsync populates ViewData["HasRequiredOptions"] = true
        var productService = new Mock<IProductService>();
        var currencyService = new Mock<ICurrencyService>();
        currencyService.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string _) => Math.Round(amount, 2, MidpointRounding.AwayFromZero));
        currencyService.Setup(c => c.FormatWithSymbol(It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns((decimal amount, string sym, int dec) => $"{sym}{amount.ToString($"N{dec}")}");

        var vc = new MerchelloProductCardViewComponent(
            productService.Object,
            new Mock<IStorefrontContextService>().Object,
            new Mock<ITaxService>().Object,
            currencyService.Object)
        {
            ViewComponentContext = new ViewComponentContext
            {
                ViewContext = new ViewContext { HttpContext = new DefaultHttpContext() }
            }
        };

        var result = await vc.InvokeAsync(
            requiredAddonProduct,
            displayContext: new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", false, "GB", null),
            hasPreloadedImage: true,
            showAddToCart: true);

        var viewResult = result.ShouldBeOfType<ViewViewComponentResult>();
        viewResult.ViewData!["HasRequiredOptions"].ShouldBe(true);
    }

    [Fact]
    public async Task BackInStockUnsubscribeController_RendersHostOverridableView_AndPreservesOneClickPost()
    {
        var backInStockMock = new Mock<IBackInStockService>();
        backInStockMock
            .Setup(s => s.ValidateUnsubscribeTokenAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackInStockSubscriptionDto
            {
                Id = Guid.NewGuid(),
                ProductName = "Merino Hoodie",
                VariantName = "Large",
                Email = "shopper@example.com",
                Status = BackInStockSubscriptionStatus.Active
            });
        backInStockMock
            .Setup(s => s.UnsubscribeByTokenAsync("valid-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool>
            {
                ResultObject = true,
                Messages = [new ResultMessage { Message = "You have been unsubscribed.", ResultMessageType = ResultMessageType.Success }]
            });

        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 20));

        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { Store = new StoreSettings { Name = "Alpine Goods" } }
            });

        var controller = new BackInStockUnsubscribeController(
            backInStockMock.Object,
            rateLimiterMock.Object,
            settingsMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // 1. GET with valid token returns ViewResult for Waitlist/Unsubscribe
        var getResult = await controller.Index("valid-token", CancellationToken.None);
        var getView = getResult.ShouldBeOfType<ViewResult>();
        getView.ViewName.ShouldBe(BackInStockUnsubscribeController.ViewName);
        var getVm = getView.Model.ShouldBeOfType<BackInStockUnsubscribeController.WaitlistUnsubscribeViewModel>();
        getVm.IsProcessed.ShouldBeFalse();
        getVm.Token.ShouldBe("valid-token");
        getVm.StoreName.ShouldBe("Alpine Goods");
        getVm.ItemLabel.ShouldBe("Merino Hoodie (Large)");
        getVm.HeadingKey.ShouldBe("waitlist.unsubscribeHeading");
        controller.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        controller.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");

        // 2. GET with missing token returns ViewResult with invalidLinkHeading
        var missingResult = await controller.Index(null, CancellationToken.None);
        var missingView = missingResult.ShouldBeOfType<ViewResult>();
        missingView.ViewName.ShouldBe(BackInStockUnsubscribeController.ViewName);
        var missingVm = missingView.Model.ShouldBeOfType<BackInStockUnsubscribeController.WaitlistUnsubscribeViewModel>();
        missingVm.IsProcessed.ShouldBeTrue();
        missingVm.HeadingKey.ShouldBe("waitlist.invalidLinkHeading");

        // 3. Browser POST form submit returns ViewResult with IsSuccess = true
        var formHttp = new DefaultHttpContext();
        formHttp.Request.ContentType = "application/x-www-form-urlencoded";
        formHttp.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["token"] = "valid-token"
        });
        controller.ControllerContext = new ControllerContext { HttpContext = formHttp };
        var confirmResult = await controller.Confirm(null, "valid-token", CancellationToken.None);
        var confirmView = confirmResult.ShouldBeOfType<ViewResult>();
        confirmView.ViewName.ShouldBe(BackInStockUnsubscribeController.ViewName);
        var confirmVm = confirmView.Model.ShouldBeOfType<BackInStockUnsubscribeController.WaitlistUnsubscribeViewModel>();
        confirmVm.IsProcessed.ShouldBeTrue();
        confirmVm.IsSuccess.ShouldBeTrue();
        confirmVm.HeadingKey.ShouldBe("waitlist.unsubscribedHeading");

        // 4. RFC 8058 One-Click POST returns OkObjectResult JSON
        var oneClickHttp = new DefaultHttpContext();
        oneClickHttp.Request.ContentType = "application/x-www-form-urlencoded";
        oneClickHttp.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["List-Unsubscribe"] = "One-Click"
        });
        controller.ControllerContext = new ControllerContext { HttpContext = oneClickHttp };
        var oneClickResult = await controller.Confirm("valid-token", null, CancellationToken.None);
        oneClickResult.ShouldBeOfType<OkObjectResult>();
    }

    private MjmlHelper CreateMjmlHelper(string primaryColor, string websiteUrl)
    {
        var services = new ServiceCollection()
            .AddSingleton(_fixture.GetService<IPaymentService>())
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "GBP",
                Store = new StoreSettings { WebsiteUrl = websiteUrl }
            }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings
            {
                Theme = new EmailThemeSettings
                {
                    PrimaryColor = primaryColor
                }
            }))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var htmlHelperMock = new Mock<IHtmlHelper>();
        htmlHelperMock.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = httpContext });
        return new MjmlHelper(htmlHelperMock.Object);
    }

    private static string RenderHtml(IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, HtmlEncoder.Default);
        return writer.ToString();
    }
}
