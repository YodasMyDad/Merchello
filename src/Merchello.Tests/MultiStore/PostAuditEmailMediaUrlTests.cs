using System.Text.Encodings.Web;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Post-audit regression (MS-3): transactional emails for a path-prefix store (<c>https://shop.example.com/uk</c>)
/// must build Umbraco media URLs (<c>/media/...</c>) at the host origin root while storefront page links keep the prefix.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditEmailMediaUrlTests
{
    private const string PlainWebsiteUrl = "https://shop.example.com";
    private const string UkWebsiteUrl = "https://shop.example.com/uk";

    private readonly ServiceTestFixture _fixture;

    public PostAuditEmailMediaUrlTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
    }

    [Fact]
    public void MS3_MjmlHelper_PathPrefixStore_BuildsMediaAtOriginRoot_AndKeepsPrefixOnStorefrontLinks()
    {
        var helper = CreateMjmlHelper(UkWebsiteUrl);

        var header = Render(helper.Header(new EmailStoreContext
        {
            Name = "UK Shop",
            LogoUrl = "/media/x/logo.png",
            WebsiteUrl = UkWebsiteUrl
        }));
        header.ShouldContain("src=\"https://shop.example.com/media/x/logo.png\"");
        header.ShouldNotContain("/uk/media/");

        Render(helper.Button("View product", "/widget"))
            .ShouldContain("href=\"https://shop.example.com/uk/widget\"");

        var cartItems = Render(helper.AbandonedCartItems(
        [
            new AbandonedCheckoutLineItemSnapshot
            {
                Name = "Widget",
                Quantity = 1,
                FormattedLineTotal = "£10.00",
                ImageUrl = "/media/y/item.jpg"
            }
        ]));
        cartItems.ShouldContain("src=\"https://shop.example.com/media/y/item.jpg\"");
        cartItems.ShouldNotContain("/uk/media/");

        var upsells = Render(helper.UpsellSuggestions(CreateNotificationWithUpsell("/media/z/upsell.jpg", "/widget")));
        upsells.ShouldContain("src=\"https://shop.example.com/media/z/upsell.jpg\"");
        upsells.ShouldContain("href=\"https://shop.example.com/uk/widget\"");
        upsells.ShouldNotContain("/uk/media/");
    }

    [Fact]
    public void MS3_MjmlHelper_StoreWithoutPathPrefix_IsUnchanged()
    {
        var helper = CreateMjmlHelper(PlainWebsiteUrl);

        Render(helper.Header(new EmailStoreContext
        {
            Name = "Shop",
            LogoUrl = "/media/x/logo.png",
            WebsiteUrl = PlainWebsiteUrl
        })).ShouldContain("src=\"https://shop.example.com/media/x/logo.png\"");

        Render(helper.Button("View product", "/widget"))
            .ShouldContain("href=\"https://shop.example.com/widget\"");

        // Already-absolute URLs are left alone
        Render(helper.Button("View product", "https://cdn.example.net/uk/media/a.png"))
            .ShouldContain("href=\"https://cdn.example.net/uk/media/a.png\"");

        var upsells = Render(helper.UpsellSuggestions(CreateNotificationWithUpsell("/media/z/upsell.jpg", "/widget")));
        upsells.ShouldContain("src=\"https://shop.example.com/media/z/upsell.jpg\"");
        upsells.ShouldContain("href=\"https://shop.example.com/widget\"");
    }

    [Fact]
    public async Task MS3_UpsellEngine_EmailSuggestions_BuildMediaAtOriginRoot_AndKeepPrefixOnProductUrl()
    {
        var builder = _fixture.CreateDataBuilder();
        var supplier = builder.CreateSupplier("Acme");
        var warehouse = builder.CreateWarehouse("Acme Warehouse", supplier: supplier);
        var recommendationType = builder.CreateProductType("Accessories", "accessories");
        var recommendationRoot = builder.CreateProductRoot("Accessory Root", productType: recommendationType);
        recommendationRoot.RootUrl = "accessory-root";
        recommendationRoot.RootImages = ["https://cdn.example.net/absolute.jpg"];
        var recommendationProduct = builder.CreateProduct("Accessory", recommendationRoot, price: 20m);
        recommendationProduct.Images = ["/media/abc/shoe.jpg"];
        recommendationProduct.Url = "accessory-root";

        builder.AddWarehouseToProductRoot(recommendationRoot, warehouse);
        builder.CreateProductWarehouse(recommendationProduct, warehouse, stock: 10, trackStock: false);
        await builder.SaveChangesAsync();

        var upsellService = _fixture.GetService<IUpsellService>();
        var triggerTypeId = Guid.NewGuid();
        var ruleResult = await upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = "Email recommendations",
            Heading = "You may also like",
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.ProductTypes,
                    TriggerIds = [triggerTypeId]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.Suppliers,
                    RecommendationIds = [supplier.Id]
                }
            ]
        });
        await upsellService.ActivateAsync(ruleResult.ResultObject!.Id);

        var engine = _fixture.GetService<IUpsellEngine>();
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        var previousWebsiteUrl = runtime.Merchello.Store.WebsiteUrl;
        try
        {
            // Path-prefix store
            runtime.Merchello.Store.WebsiteUrl = UkWebsiteUrl;
            var ukProduct = await GetEmailUpsellProductAsync(engine, triggerTypeId, recommendationProduct.Id);
            ukProduct.Images.ShouldContain("https://shop.example.com/media/abc/shoe.jpg");
            ukProduct.Images.ShouldContain("https://cdn.example.net/absolute.jpg");
            ukProduct.Images.ShouldNotContain(i => i.Contains("/uk/media/"));
            ukProduct.Url.ShouldBe("https://shop.example.com/uk/accessory-root");

            // Store without a path prefix is unchanged
            runtime.Merchello.Store.WebsiteUrl = PlainWebsiteUrl;
            var plainProduct = await GetEmailUpsellProductAsync(engine, triggerTypeId, recommendationProduct.Id);
            plainProduct.Images.ShouldContain("https://shop.example.com/media/abc/shoe.jpg");
            plainProduct.Images.ShouldContain("https://cdn.example.net/absolute.jpg");
            plainProduct.Url.ShouldBe("https://shop.example.com/accessory-root");
        }
        finally
        {
            runtime.Merchello.Store.WebsiteUrl = previousWebsiteUrl;
        }
    }

    private static async Task<UpsellProduct> GetEmailUpsellProductAsync(IUpsellEngine engine, Guid triggerTypeId, Guid productId)
    {
        var suggestions = await engine.GetSuggestionsAsync(new UpsellContext
        {
            BasketId = Guid.NewGuid(),
            Location = UpsellDisplayLocation.Email,
            LineItems =
            [
                new UpsellContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    ProductTypeId = triggerTypeId,
                    Sku = "TEST-001",
                    Quantity = 1,
                    UnitPrice = 100m
                }
            ]
        });

        return suggestions.SelectMany(s => s.Products).First(p => p.ProductId == productId);
    }

    private static MjmlHelper CreateMjmlHelper(string websiteUrl)
    {
        var services = new ServiceCollection()
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = websiteUrl }
            }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings()))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var htmlHelperMock = new Mock<IHtmlHelper>();
        htmlHelperMock.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = httpContext });
        return new MjmlHelper(htmlHelperMock.Object);
    }

    private static CheckoutAbandonedFirstNotification CreateNotificationWithUpsell(string imagePath, string productUrl)
    {
        var notification = new CheckoutAbandonedFirstNotification();
        notification.State["UpsellSuggestions"] = new List<UpsellSuggestion>
        {
            new()
            {
                UpsellRuleId = Guid.NewGuid(),
                Heading = "You may also like",
                Products =
                [
                    new UpsellProduct
                    {
                        ProductId = Guid.NewGuid(),
                        Name = "Upsell Widget",
                        FormattedPrice = "£5.00",
                        Url = productUrl,
                        Images = [imagePath]
                    }
                ]
            }
        };
        return notification;
    }

    private static string Render(IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, HtmlEncoder.Default);
        return writer.ToString();
    }
}
