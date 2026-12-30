using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Widgets;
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
    [Theory]
    [InlineData(null, 0, 0)] // Stock is never called low
    [InlineData(null, 8, 8)]
    [InlineData(3, 8, 3)]
    [InlineData(0, 8, 8)]
    public async Task The_availability_widget_follows_the_threshold_of_the_store(int? onThePage, int ofTheStore, int expected)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings { Merchello = new MerchelloSettings { LowStockThreshold = ofTheStore } });
        var component = new MerchelloProductAvailabilityViewComponent(storeSettingsService: settings.Object)
        {
            ViewComponentContext = CreateContext()
        };

        var result = await component.InvokeAsync(productId: Guid.NewGuid(), lowStockThreshold: onThePage);

        result.ShouldBeOfType<ViewViewComponentResult>().ViewData.ShouldNotBeNull()["LowStockThreshold"].ShouldBe(expected);
    }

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
        vm.BasketUrl.ShouldBeNull();
        vm.CheckoutUrl.ShouldBe("/uk/checkout");
        vm.ScriptUrls.ShouldBe([
            $"/App_Plugins/Merchello/js/storefront/mini-cart.js?v={MerchelloAssets.Version}",
            $"/App_Plugins/Merchello/js/storefront/product-search.js?v={MerchelloAssets.Version}"
        ]);
        vm.StylesheetUrl.ShouldBe($"/App_Plugins/Merchello/css/widgets.css?v={MerchelloAssets.Version}");

        var explicitBasketResult = await vc.InvokeAsync(basketUrl: "/uk/basket");
        var explicitVm = explicitBasketResult.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloStorefrontHeadViewModel>();
        explicitVm.BasketUrl.ShouldBe("/uk/basket");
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
                It.Is<ProductQueryParameters>(q =>
                    q.CollectionIds != null &&
                    q.CollectionIds.Contains(collectionId) &&
                    q.PublishedOnly &&
                    q.IncludeSiblingVariants),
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
        StorefrontMediaUrlResolver.Resolve(@"/\evil.example/hat.jpg").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve(@"\evil.example/hat.jpg").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve(@"/media\bad.jpg").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve("javascript:alert(1)").ShouldBeNull();
        StorefrontMediaUrlResolver.Resolve(Guid.NewGuid().ToString()).ShouldBeNull();
    }

    [Fact]
    public async Task ProductGrid_BestSellers_FiltersUnpublishedAndOutOfStore_AndHydratesSiblingVariants()
    {
        var storeId = Guid.NewGuid();
        var activeRoot = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Published Jacket",
            RootUrl = "published-jacket",
            Status = ProductStatus.Active
        };
        var activeProduct = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = activeRoot.Id,
            ProductRoot = activeRoot,
            Price = 100m,
            AvailableForPurchase = true,
            CanPurchase = true
        };

        var draftRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Draft", Status = ProductStatus.Draft };
        var draftProduct = new Product { Id = Guid.NewGuid(), ProductRootId = draftRoot.Id, ProductRoot = draftRoot, Price = 50m, AvailableForPurchase = true, CanPurchase = true };

        var archivedRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Archived", Status = ProductStatus.Archived };
        var archivedProduct = new Product { Id = Guid.NewGuid(), ProductRootId = archivedRoot.Id, ProductRoot = archivedRoot, Price = 50m, AvailableForPurchase = true, CanPurchase = true };

        var futureRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Future", Status = ProductStatus.Active, PublishAtUtc = DateTime.UtcNow.AddHours(2) };
        var futureProduct = new Product { Id = Guid.NewGuid(), ProductRootId = futureRoot.Id, ProductRoot = futureRoot, Price = 50m, AvailableForPurchase = true, CanPurchase = true };

        var expiredRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Expired", Status = ProductStatus.Active, UnpublishAtUtc = DateTime.UtcNow.AddMinutes(-5) };
        var expiredProduct = new Product { Id = Guid.NewGuid(), ProductRootId = expiredRoot.Id, ProductRoot = expiredRoot, Price = 50m, AvailableForPurchase = true, CanPurchase = true };

        var otherStoreRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Other Store", Status = ProductStatus.Active };
        var otherStoreProduct = new Product { Id = Guid.NewGuid(), ProductRootId = otherStoreRoot.Id, ProductRoot = otherStoreRoot, Price = 50m, AvailableForPurchase = true, CanPurchase = true };

        // Hydrated version includes sibling variants and ProductType
        var hydratedRoot = new ProductRoot
        {
            Id = activeRoot.Id,
            RootName = activeRoot.RootName,
            RootUrl = activeRoot.RootUrl,
            Status = ProductStatus.Active,
            ProductType = new ProductType { Id = Guid.NewGuid(), Name = "Outerwear", Alias = "outerwear" }
        };
        var hydratedActive = new Product
        {
            Id = activeProduct.Id,
            ProductRootId = hydratedRoot.Id,
            ProductRoot = hydratedRoot,
            Price = 100m,
            AvailableForPurchase = true,
            CanPurchase = true
        };
        var siblingVariant = new Product { Id = Guid.NewGuid(), ProductRootId = hydratedRoot.Id, ProductRoot = hydratedRoot, Price = 105m };
        hydratedRoot.Products = [hydratedActive, siblingVariant];

        var backfillRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Backfill Cap", RootUrl = "backfill-cap", Status = ProductStatus.Active };
        var backfillProduct = new Product { Id = Guid.NewGuid(), ProductRootId = backfillRoot.Id, ProductRoot = backfillRoot, Price = 25m, AvailableForPurchase = true, CanPurchase = true };
        backfillRoot.Products = [backfillProduct];

        var reportingService = new Mock<IReportingService>();
        reportingService
            .Setup(r => r.GetBestSellersAsync(It.IsAny<int>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Product> { activeProduct, draftProduct, archivedProduct, futureProduct, expiredProduct, otherStoreProduct });

        var multiStoreService = new Mock<IMerchelloMultiStoreService>();
        multiStoreService
            .Setup(m => m.GetAllowedProductRootIdsAsync(storeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { activeRoot.Id, draftRoot.Id, archivedRoot.Id, futureRoot.Id, expiredRoot.Id, backfillRoot.Id });

        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(s => s.CurrentStoreId).Returns(storeId);
        storeContext.SetupGet(s => s.CurrentStoreKey).Returns("uk");

        var productService = new Mock<IProductService>();
        productService
            .Setup(p => p.QueryProducts(
                It.Is<ProductQueryParameters>(q => q.ProductIds != null && q.ProductIds.Contains(activeProduct.Id) && q.IncludeSiblingVariants && q.PublishedOnly),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Product>([hydratedActive], 1, 1, 1));
        productService
            .Setup(p => p.QueryProducts(
                It.Is<ProductQueryParameters>(q => q.ProductIds == null && q.PublishedOnly && q.IncludeSiblingVariants),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Product>([backfillProduct], 1, 1, 8));
        productService
            .Setup(p => p.GetProductImagesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, string?>());

        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", false, "GB", null));

        var vc = new MerchelloProductGridViewComponent(
            productService.Object,
            storefrontContext.Object,
            new Mock<ITaxService>().Object,
            CreateCurrencyServiceMock().Object,
            reportingService: reportingService.Object,
            viewEngine: CreateViewEngineMock().Object,
            storeContext: storeContext.Object,
            multiStoreService: multiStoreService.Object)
        {
            ViewComponentContext = CreateContext("/uk")
        };

        var result = await vc.InvokeAsync(bestSellers: true, take: 2, showAddToCart: true);
        var vm = result.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloProductGridViewModel>();

        vm.Products.Select(p => p.Name).ShouldBe(["Published Jacket", "Backfill Cap"]);
        vm.Products[0].HasMultipleVariants.ShouldBeTrue();
        vm.Products[0].ProductTypeName.ShouldBe("Outerwear");
        vm.Products[1].HasMultipleVariants.ShouldBeFalse();
    }

    [Fact]
    public async Task ProductCard_ShowAddToCart_HydratesMultiVariantCount_WhenNotEagerlyLoaded()
    {
        var rootId = Guid.NewGuid();
        var root = new ProductRoot { Id = rootId, RootName = "Polo Shirt", RootUrl = "polo-shirt", Products = [] };
        var variant1 = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = rootId,
            ProductRoot = root,
            Price = 40m,
            AvailableForPurchase = true,
            CanPurchase = true
        };
        var variant2 = new Product { Id = Guid.NewGuid(), ProductRootId = rootId, Price = 42m };

        var loadedRoot = new ProductRoot
        {
            Id = rootId,
            RootName = "Polo Shirt",
            RootUrl = "polo-shirt",
            Products = [variant1, variant2]
        };

        var productService = new Mock<IProductService>();
        productService
            .Setup(p => p.GetProductRoot(rootId, true, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(loadedRoot);

        var vc = new MerchelloProductCardViewComponent(
            productService.Object,
            new Mock<IStorefrontContextService>().Object,
            new Mock<ITaxService>().Object,
            CreateCurrencyServiceMock().Object,
            viewEngine: CreateViewEngineMock().Object)
        {
            ViewComponentContext = CreateContext()
        };

        var result = await vc.InvokeAsync(
            variant1,
            displayContext: new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null),
            hasPreloadedImage: true,
            showAddToCart: true);

        var vm = result.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloProductCardViewModel>();
        vm.HasMultipleVariants.ShouldBeTrue();
    }

    [Fact]
    public async Task PriceWidget_UsesPriceResolutionService_ForFixedMarketAndMemberPriceLists_AndTaxHandling()
    {
        var taxGroupId = Guid.NewGuid();
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();
        var memberGroupKey = Guid.NewGuid();

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Price = 100m,
            ProductRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "VIP Coat", TaxGroupId = taxGroupId }
        };

        var taxService = new Mock<ITaxService>();
        taxService
            .Setup(t => t.GetApplicableRateAsync(taxGroupId, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        IReadOnlyList<Guid> memberGroupKeys = [memberGroupKey];
        IReadOnlyList<string> memberGroupNames = ["VIP"];
        var memberService = new Mock<ICheckoutMemberService>();
        memberService
            .Setup(m => m.GetCurrentMemberGroupsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((memberGroupKeys, memberGroupNames));
        memberService
            .Setup(m => m.GetCurrentMemberKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(memberKey);

        var customerService = new Mock<ICustomerService>();
        customerService
            .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, MemberKey = memberKey, IsAnonymized = false });

        var segmentService = new Mock<ICustomerSegmentService>();
        segmentService
            .Setup(s => s.GetCustomerSegmentIdsAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Guid> { segmentId });

        PriceResolutionRequest? capturedRequest = null;
        var priceResolution = new Mock<IPriceResolutionService>();
        priceResolution
            .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PriceResolutionRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(new ResolvedProductPrice
            {
                UnitPrice = 80m,
                CompareAtPrice = 100m,
                CurrencyCode = "GBP",
                IsFixedPresentmentOverride = true,
                PriceListId = Guid.NewGuid(),
                PricesIncludeTax = false,
                Source = "MemberTierPriceList"
            });

        var displayContextIncTax = new StorefrontDisplayContext("GBP", "£", 2, 1m, "USD", true, "GB", null);

        var vc = new MerchelloPriceViewComponent(
            new Mock<IStorefrontContextService>().Object,
            taxService.Object,
            CreateCurrencyServiceMock().Object,
            viewEngine: CreateViewEngineMock().Object,
            priceResolutionService: priceResolution.Object,
            checkoutMemberService: memberService.Object,
            customerSegmentService: segmentService.Object,
            customerService: customerService.Object)
        {
            ViewComponentContext = CreateContext()
        };

        var result = await vc.InvokeAsync(product, displayContext: displayContextIncTax);
        var vm = result.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloPriceViewModel>();

        // 80 ex-tax + 20% VAT = 96.00 inc tax; compareAt 100 -> 120.00
        vm.DisplayPrice.Amount.ShouldBe(96m);
        vm.DisplayPrice.CompareAtAmount.ShouldBe(120m);
        vm.DisplayPrice.IncludesTax.ShouldBeTrue();
        vm.DisplayPrice.TaxAmount.ShouldBe(16m);
        vm.FormattedPrice.ShouldBe("£96.00");

        capturedRequest.ShouldNotBeNull();
        capturedRequest.CountryCode.ShouldBe("GB");
        capturedRequest.CustomerSegmentIds.ShouldNotBeNull();
        capturedRequest.CustomerSegmentIds.ShouldContain(segmentId);
        capturedRequest.MemberGroupKeys.ShouldNotBeNull();
        capturedRequest.MemberGroupKeys.ShouldContain(memberGroupKey);
        capturedRequest.MemberGroupNames.ShouldNotBeNull();
        capturedRequest.MemberGroupNames.ShouldContain("VIP");

        // Gross price list override when DisplayPricesIncTax = false should back out VAT (120 -> 100)
        priceResolution
            .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProductPrice
            {
                UnitPrice = 120m,
                CurrencyCode = "GBP",
                IsFixedPresentmentOverride = true,
                PriceListId = Guid.NewGuid(),
                PricesIncludeTax = true,
                Source = "MarketPriceList"
            });

        var displayContextExTax = new StorefrontDisplayContext("GBP", "£", 2, 1m, "USD", false, "GB", null);
        var exTaxResult = await vc.InvokeAsync(product, displayContext: displayContextExTax);
        var exTaxVm = exTaxResult.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloPriceViewModel>();
        exTaxVm.DisplayPrice.Amount.ShouldBe(100m);
        exTaxVm.DisplayPrice.IncludesTax.ShouldBeFalse();
    }

    [Fact]
    public void UpsellsWidget_PropagatesStorePrefixFromContextAndExplicitParameter()
    {
        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(s => s.CurrentStoreKey).Returns("uk");

        var vc = new MerchelloUpsellsViewComponent(CreateViewEngineMock().Object, storeContext.Object)
        {
            ViewComponentContext = CreateContext("/uk")
        };

        var fromContext = vc.Invoke().ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloUpsellsViewModel>();
        fromContext.StorePrefix.ShouldBe("/uk");
        fromContext.StoreKey.ShouldBe("uk");

        var explicitOverride = vc.Invoke(storePrefix: "de/").ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model
            .ShouldBeOfType<MerchelloUpsellsViewModel>();
        explicitOverride.StorePrefix.ShouldBe("/de");
    }
}
