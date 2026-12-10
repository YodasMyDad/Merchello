using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Widgets.Models;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

public class StorefrontWidgetsViewComponentTests
{
    private static ViewComponentContext CreateContext(string? pathPrefix = null)
    {
        var httpContext = new DefaultHttpContext();
        if (!string.IsNullOrEmpty(pathPrefix))
        {
            httpContext.Items[Core.Constants.MultiStore.StorePathPrefixHttpContextItemKey] = pathPrefix;
        }

        return new ViewComponentContext
        {
            ViewContext = new ViewContext { HttpContext = httpContext }
        };
    }

    private static Mock<ICompositeViewEngine> CreateViewEngineMock(params string[] existingViewPaths)
    {
        var existing = new HashSet<string>(existingViewPaths, StringComparer.OrdinalIgnoreCase);
        var viewMock = new Mock<IView>();
        var engine = new Mock<ICompositeViewEngine>();
        engine
            .Setup(e => e.GetView(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string? _, string path, bool _) =>
                existing.Contains(path)
                    ? ViewEngineResult.Found(path, viewMock.Object)
                    : ViewEngineResult.NotFound(path, [path]));
        return engine;
    }

    private static Mock<ICurrencyService> CreateCurrencyServiceMock()
    {
        var mock = new Mock<ICurrencyService>();
        mock.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string _) => Math.Round(amount, 2, MidpointRounding.AwayFromZero));
        mock.Setup(c => c.FormatWithSymbol(It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns((decimal amount, string symbol, int decimals) => $"{symbol}{amount.ToString($"N{decimals}")}");
        return mock;
    }

    [Fact]
    public async Task StorefrontHead_ResolvesHostOverrideBeforePackageDefault_AndWiresMultiStoreUrls()
    {
        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext
            .Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("GBP", "£", 2, 0.8m, "USD"));

        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(s => s.CurrentStoreId).Returns(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        storeContext.SetupGet(s => s.CurrentStoreKey).Returns("uk");

        var engine = CreateViewEngineMock("/Views/Shared/Merchello/Widgets/StorefrontHead.cshtml");

        var vc = new MerchelloStorefrontHeadViewComponent(
            storefrontContext.Object,
            engine.Object,
            storeContext.Object)
        {
            ViewComponentContext = CreateContext("/uk")
        };

        var result = await vc.InvokeAsync(scripts: ["mini-cart", "product-search"]);

        var viewResult = result.ShouldBeOfType<ViewViewComponentResult>();
        viewResult.ViewName.ShouldBe("/Views/Shared/Merchello/Widgets/StorefrontHead.cshtml");
        var vm = viewResult.ViewData!.Model.ShouldBeOfType<MerchelloStorefrontHeadViewModel>();
        vm.StoreKey.ShouldBe("uk");
        vm.PathPrefix.ShouldBe("/uk");
        vm.HomeUrl.ShouldBe("/uk");
        vm.BasketUrl.ShouldBe("/uk/basket");
        vm.CheckoutUrl.ShouldBe("/uk/checkout");
        vm.ScriptUrls.ShouldBe([
            "/App_Plugins/Merchello/js/storefront/mini-cart.js",
            "/App_Plugins/Merchello/js/storefront/product-search.js"
        ]);
    }

    [Fact]
    public async Task PriceWidget_GrossCatalogPricing_DoesNotDoubleTax_AndFallsBackToPackageView()
    {
        var taxGroupId = Guid.NewGuid();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Price = 120m,
            PreviousPrice = 150m,
            OnSale = true,
            ProductRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Jacket", TaxGroupId = taxGroupId }
        };

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null)
        {
            CatalogPricesIncludeTax = true
        };

        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayContext);

        var taxService = new Mock<ITaxService>();
        taxService
            .Setup(t => t.GetApplicableRateAsync(taxGroupId, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var currencyService = CreateCurrencyServiceMock();
        var engine = CreateViewEngineMock(); // No host override

        var vc = new MerchelloPriceViewComponent(
            storefrontContext.Object,
            taxService.Object,
            currencyService.Object,
            engine.Object)
        {
            ViewComponentContext = CreateContext()
        };

        var result = await vc.InvokeAsync(product);

        var viewResult = result.ShouldBeOfType<ViewViewComponentResult>();
        viewResult.ViewName.ShouldBe("/App_Plugins/Merchello/Views/Widgets/Price.cshtml");
        var vm = viewResult.ViewData!.Model.ShouldBeOfType<MerchelloPriceViewModel>();
        vm.DisplayPrice.Amount.ShouldBe(120m);
        vm.DisplayPrice.CompareAtAmount.ShouldBe(150m);
        vm.DisplayPrice.IncludesTax.ShouldBeTrue();
        vm.FormattedPrice.ShouldBe("£120.00");
        vm.FormattedCompareAtPrice.ShouldBe("£150.00");
        vm.IsOnSale.ShouldBeTrue();
    }

    [Fact]
    public async Task ProductCard_ComputesDiscountPercentage_StorePrefixedUrl_AndFallbackImage()
    {
        var productId = Guid.NewGuid();
        var root = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Organic Hoodie",
            RootUrl = "organic-hoodie",
            IsDigitalProduct = false,
            Products = []
        };
        var product = new Product
        {
            Id = productId,
            ProductRootId = root.Id,
            ProductRoot = root,
            Name = "Organic Hoodie",
            Price = 75m,
            PreviousPrice = 100m,
            OnSale = true,
            AvailableForPurchase = true,
            CanPurchase = true
        };
        root.Products.Add(product);

        var displayContext = new StorefrontDisplayContext("EUR", "€", 2, 1m, "EUR", false, "DE", null);
        var productService = new Mock<IProductService>();
        var storefrontContext = new Mock<IStorefrontContextService>();
        var taxService = new Mock<ITaxService>();
        var currencyService = CreateCurrencyServiceMock();
        var engine = CreateViewEngineMock();

        var vc = new MerchelloProductCardViewComponent(
            productService.Object,
            storefrontContext.Object,
            taxService.Object,
            currencyService.Object,
            viewEngine: engine.Object)
        {
            ViewComponentContext = CreateContext("/eu")
        };

        var result = await vc.InvokeAsync(
            product,
            displayContext: displayContext,
            preloadedImageGuid: null,
            hasPreloadedImage: true,
            fallbackImageUrl: "/images/hoodie.png",
            showAddToCart: true);

        var viewResult = result.ShouldBeOfType<ViewViewComponentResult>();
        var vm = viewResult.ViewData!.Model.ShouldBeOfType<MerchelloProductCardViewModel>();
        vm.ProductUrl.ShouldBe("/eu/organic-hoodie");
        vm.ImageUrl.ShouldBe("/images/hoodie.png");
        vm.DiscountPercentage.ShouldBe(25);
        vm.ShowAddToCart.ShouldBeTrue();
        vm.HasMultipleVariants.ShouldBeFalse();
        productService.Verify(p => p.GetProductImagesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProductGrid_LoadsByCollectionSlug_AndBatchFetchesImagesOnce()
    {
        var collectionId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var root = new ProductRoot { Id = Guid.NewGuid(), RootName = "Canvas Tote", RootUrl = "canvas-tote", Products = [] };
        var product = new Product
        {
            Id = productId,
            ProductRootId = root.Id,
            ProductRoot = root,
            Price = 30m,
            AvailableForPurchase = true,
            CanPurchase = true
        };
        root.Products.Add(product);

        var catalogService = new Mock<IStorefrontCatalogService>();
        catalogService
            .Setup(c => c.GetCollectionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CatalogCollectionDto { Id = collectionId, Name = "Bags & Totes", Slug = "bags-totes" }]);

        var productService = new Mock<IProductService>();
        productService
            .Setup(p => p.QueryProducts(
                It.Is<ProductQueryParameters>(q => q.CollectionIds != null && q.CollectionIds.Contains(collectionId)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Product>([product], 1, 1, 16));
        productService
            .Setup(p => p.GetProductImagesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, string?> { [productId] = "/images/tote.jpg" });

        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));

        var vc = new MerchelloProductGridViewComponent(
            productService.Object,
            storefrontContext.Object,
            new Mock<ITaxService>().Object,
            CreateCurrencyServiceMock().Object,
            storefrontCatalogService: catalogService.Object,
            viewEngine: CreateViewEngineMock().Object)
        {
            ViewComponentContext = CreateContext()
        };

        var result = await vc.InvokeAsync(collectionSlug: "bags-totes", columns: 3);

        var viewResult = result.ShouldBeOfType<ViewViewComponentResult>();
        viewResult.ViewName.ShouldBe("/App_Plugins/Merchello/Views/Widgets/ProductGrid.cshtml");
        var vm = viewResult.ViewData!.Model.ShouldBeOfType<MerchelloProductGridViewModel>();
        vm.Columns.ShouldBe(3);
        vm.Products.Count.ShouldBe(1);
        vm.Products[0].ImageUrl.ShouldBe("/images/tote.jpg");
        productService.Verify(p => p.GetProductImagesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void WrapperWidgets_PropagateStoreContext_AndRespectCustomViewOverride()
    {
        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(s => s.CurrentStoreKey).Returns("uk");
        var engine = CreateViewEngineMock("/Views/Shared/Merchello/Widgets/CompactCart.cshtml");

        var miniCart = new MerchelloMiniCartViewComponent(engine.Object, storeContext.Object)
        {
            ViewComponentContext = CreateContext("/uk")
        };
        var miniCartResult = miniCart.Invoke(viewName: "CompactCart").ShouldBeOfType<ViewViewComponentResult>();
        miniCartResult.ViewName.ShouldBe("/Views/Shared/Merchello/Widgets/CompactCart.cshtml");
        var miniCartVm = miniCartResult.ViewData!.Model.ShouldBeOfType<MerchelloMiniCartViewModel>();
        miniCartVm.StoreKey.ShouldBe("uk");
        miniCartVm.CheckoutUrl.ShouldBe("/uk/checkout");

        var addToCart = new MerchelloAddToCartViewComponent(engine.Object, storeContext.Object)
        {
            ViewComponentContext = CreateContext("/uk")
        };
        var soldOutProduct = new Product { Id = Guid.NewGuid(), AvailableForPurchase = true, CanPurchase = false };
        var addResult = addToCart.Invoke(product: soldOutProduct).ShouldBeOfType<ViewViewComponentResult>();
        var addVm = addResult.ViewData!.Model.ShouldBeOfType<MerchelloAddToCartViewModel>();
        addVm.ProductId.ShouldBe(soldOutProduct.Id);
        addVm.Disabled.ShouldBeTrue();
        addVm.StoreKey.ShouldBe("uk");
    }

    [Fact]
    public void StorefrontMediaUrlResolver_AcceptsSafeUrls_AndRejectsUnsafeSchemesOrUnresolvableGuids()
    {
        StorefrontMediaUrlResolver.Resolve("/media/1001/hat.jpg").ShouldBe("/media/1001/hat.jpg");
        StorefrontMediaUrlResolver.Resolve("https://cdn.example.com/hat.jpg").ShouldBe("https://cdn.example.com/hat.jpg");
        StorefrontMediaUrlResolver.Resolve("//evil.example/hat.jpg").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve("javascript:alert(1)").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve(Guid.NewGuid().ToString()).ShouldBeNull();
    }
}
