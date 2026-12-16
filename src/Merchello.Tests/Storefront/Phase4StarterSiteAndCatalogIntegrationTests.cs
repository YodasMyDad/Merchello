using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Merchello.Widgets.Models;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class Phase4StarterSiteAndCatalogIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase4StarterSiteAndCatalogIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task VolumePriceTiers_AreResolvedOnPriceResolutionServiceCatalogDetailAndWidgetHelper()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        data.AddServiceRegion(warehouse, "GB");
        var taxGroup = data.CreateTaxGroup("UK VAT", 20m);
        var productType = data.CreateProductType("Apparel", "apparel");

        var root = data.CreateProductRoot("Bulk Hoodie", taxGroup: taxGroup, productType: productType);
        root.RootUrl = "bulk-hoodie";
        var variant = data.CreateProduct("Bulk Hoodie - M", root, price: 50m);
        data.CreateProductWarehouse(variant, warehouse, stock: 100, trackStock: true);

        var flatRoot = data.CreateProductRoot("Flat Cap", taxGroup: taxGroup, productType: productType);
        flatRoot.RootUrl = "flat-cap";
        var flatVariant = data.CreateProduct("Flat Cap - OS", flatRoot, price: 25m);
        data.CreateProductWarehouse(flatVariant, warehouse, stock: 50, trackStock: true);

        await data.SaveChangesAsync();

        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var priceResolutionService = _fixture.GetService<IPriceResolutionService>();

        var ukMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "United Kingdom",
            Alias = "uk",
            CurrencyCode = "GBP",
            CountryCodes = ["GB"],
            IsActive = true
        })).ResultObject!;

        var tieredList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "UK Volume Pricing",
            Alias = "uk-volume",
            CurrencyCode = "GBP",
            Priority = 100,
            Assignments =
            [
                new PriceListAssignmentInputDto
                {
                    AssignmentType = PriceListAssignmentType.Market,
                    MarketId = ukMarket.Id
                }
            ]
        })).ResultObject!;

        // Bulk Hoodie has 3 tiers (1+, 5+, 10+); Flat Cap has only MinQuantity=1 (no volume table)
        await priceListService.UpsertEntriesAsync(tieredList.Id,
        [
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "GBP", Price = 50m, MinQuantity = 1 },
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "GBP", Price = 45m, MinQuantity = 5 },
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "GBP", Price = 40m, MinQuantity = 10 },
            new UpsertPriceListEntryDto { ProductId = flatVariant.Id, CurrencyCode = "GBP", Price = 22m, MinQuantity = 1 }
        ]);

        // 1. Core IPriceResolutionService.ResolvePriceTiersAsync
        var rawTiers = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = variant.Id,
            BasePriceInStoreCurrency = 50m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "GBP",
            CountryCode = "GB"
        });

        rawTiers.Count.ShouldBe(3);
        rawTiers[0].MinQuantity.ShouldBe(1);
        rawTiers[0].MaxQuantity.ShouldBe(4);
        rawTiers[0].UnitPrice.ShouldBe(50m);
        rawTiers[1].MinQuantity.ShouldBe(5);
        rawTiers[1].MaxQuantity.ShouldBe(9);
        rawTiers[1].UnitPrice.ShouldBe(45m);
        rawTiers[2].MinQuantity.ShouldBe(10);
        rawTiers[2].MaxQuantity.ShouldBeNull();
        rawTiers[2].UnitPrice.ShouldBe(40m);

        var singleTierList = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = flatVariant.Id,
            BasePriceInStoreCurrency = 25m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "GBP",
            CountryCode = "GB"
        });
        singleTierList.ShouldBeEmpty();

        // 2. StorefrontCatalogService.GetProductAsync exposes tax-inclusive formatted PriceTiers on detail & variant
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        var displayCtx = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null);
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayCtx);

        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(taxGroup.Id, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var catalogService = new StorefrontCatalogService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IProductSearchService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<SlugHelper>(),
            storefrontContextService: storefrontContextMock.Object,
            priceResolutionService: priceResolutionService,
            productBundleService: _fixture.GetService<IProductBundleService>(),
            taxService: taxServiceMock.Object);

        var detail = await catalogService.GetProductAsync("bulk-hoodie", currencyCode: "GBP", countryCode: "GB");
        detail.ShouldNotBeNull();
        detail.PriceTiers.Count.ShouldBe(3);
        detail.Variants.Single().PriceTiers.Count.ShouldBe(3);

        // 20% VAT applied to net GBP prices: 50 -> 60, 45 -> 54, 40 -> 48
        detail.PriceTiers[0].MinQuantity.ShouldBe(1);
        detail.PriceTiers[0].MaxQuantity.ShouldBe(4);
        detail.PriceTiers[0].UnitPrice.ShouldBe(60m);
        detail.PriceTiers[0].FormattedUnitPrice.ShouldBe("£60.00");
        detail.PriceTiers[0].SavingsPercentage.ShouldBeNull();

        detail.PriceTiers[1].MinQuantity.ShouldBe(5);
        detail.PriceTiers[1].MaxQuantity.ShouldBe(9);
        detail.PriceTiers[1].UnitPrice.ShouldBe(54m);
        detail.PriceTiers[1].FormattedUnitPrice.ShouldBe("£54.00");
        detail.PriceTiers[1].SavingsPercentage.ShouldBe(10);

        detail.PriceTiers[2].MinQuantity.ShouldBe(10);
        detail.PriceTiers[2].MaxQuantity.ShouldBeNull();
        detail.PriceTiers[2].UnitPrice.ShouldBe(48m);
        detail.PriceTiers[2].FormattedUnitPrice.ShouldBe("£48.00");
        detail.PriceTiers[2].SavingsPercentage.ShouldBe(20);

        // Flat Cap without quantity breaks exposes empty PriceTiers (upgrade-safe default)
        var flatDetail = await catalogService.GetProductAsync("flat-cap", currencyCode: "GBP", countryCode: "GB");
        flatDetail.ShouldNotBeNull();
        flatDetail.PriceTiers.ShouldBeEmpty();
        flatDetail.Variants.Single().PriceTiers.ShouldBeEmpty();

        // 3. StorefrontWidgetPriceResolver.ResolveDisplayPriceTiersAsync matches catalog detail 100%
        variant.ProductRoot = root;
        var widgetTiers = await StorefrontWidgetPriceResolver.ResolveDisplayPriceTiersAsync(
            variant,
            displayCtx,
            taxServiceMock.Object,
            _fixture.GetService<ICurrencyService>(),
            priceResolutionService,
            baseDisplayUnitPrice: 60m);

        widgetTiers.Count.ShouldBe(3);
        widgetTiers[0].FormattedUnitPrice.ShouldBe("£60.00");
        widgetTiers[1].FormattedUnitPrice.ShouldBe("£54.00");
        widgetTiers[1].SavingsPercentage.ShouldBe(10);
        widgetTiers[2].FormattedUnitPrice.ShouldBe("£48.00");
        widgetTiers[2].SavingsPercentage.ShouldBe(20);
    }

    [Fact]
    public async Task VolumePriceTiers_HigherPriorityMemberListShadowsLowerMarketTierAndImplicitQty1UsesBasePrice()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Wholesale Mug");
        var variant = data.CreateProduct("Wholesale Mug - White", root, price: 20m);
        await data.SaveChangesAsync();

        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var priceResolutionService = _fixture.GetService<IPriceResolutionService>();

        var usMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "US",
            Alias = "us",
            CurrencyCode = "USD",
            CountryCodes = ["US"],
            IsActive = true
        })).ResultObject!;

        // Market list defines ONLY MinQuantity=5 ($18) and MinQuantity=12 ($15) — no MinQuantity=1 row
        var marketList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "US Bulk",
            Alias = "us-bulk",
            CurrencyCode = "USD",
            Priority = 100,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = usMarket.Id }]
        })).ResultObject!;

        await priceListService.UpsertEntriesAsync(marketList.Id,
        [
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "USD", Price = 18m, MinQuantity = 5 },
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "USD", Price = 15m, MinQuantity = 12 }
        ]);

        // Guest sees implicit qty 1-4 ($20 base), 5-11 ($18), 12+ ($15)
        var guestTiers = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = variant.Id,
            BasePriceInStoreCurrency = 20m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "USD",
            CountryCode = "US"
        });
        guestTiers.Count.ShouldBe(3);
        guestTiers[0].MinQuantity.ShouldBe(1);
        guestTiers[0].MaxQuantity.ShouldBe(4);
        guestTiers[0].UnitPrice.ShouldBe(20m);
        guestTiers[1].MinQuantity.ShouldBe(5);
        guestTiers[1].MaxQuantity.ShouldBe(11);
        guestTiers[1].UnitPrice.ShouldBe(18m);
        guestTiers[2].MinQuantity.ShouldBe(12);
        guestTiers[2].MaxQuantity.ShouldBeNull();
        guestTiers[2].UnitPrice.ShouldBe(15m);

        // VIP Member segment has flat MinQuantity=1 ($14) which shadows Market's 5+ and 12+ tiers
        var vipSegmentId = Guid.NewGuid();
        var vipList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "VIP Flat",
            Alias = "vip-flat",
            CurrencyCode = "USD",
            Priority = 10,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = vipSegmentId }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(vipList.Id,
        [
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "USD", Price = 14m, MinQuantity = 1 }
        ]);

        var vipTiers = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = variant.Id,
            BasePriceInStoreCurrency = 20m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "USD",
            CountryCode = "US",
            CustomerSegmentIds = [vipSegmentId]
        });
        // Every quantity resolves to $14 for VIP, so shadowed Market tiers collapse to empty
        vipTiers.ShouldBeEmpty();
    }

    [Fact]
    public async Task CatalogDetail_PopulatesBundleComponentsWithPublishedUrlsOnly()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        var apparel = data.CreateProductType("Apparel", "apparel");

        var teeRoot = data.CreateProductRoot("Classic Tee", productType: apparel);
        teeRoot.RootUrl = "classic-tee";
        var tee = data.CreateProduct("Classic Tee - Black", teeRoot, price: 25m);
        tee.Sku = "TEE-BLK";
        data.CreateProductWarehouse(tee, warehouse, stock: 20, trackStock: true);

        var draftCapRoot = data.CreateProductRoot("Draft Cap", productType: apparel);
        draftCapRoot.RootUrl = "draft-cap";
        draftCapRoot.Status = ProductStatus.Draft;
        var draftCap = data.CreateProduct("Draft Cap - Navy", draftCapRoot, price: 18m);
        draftCap.Sku = "CAP-NVY";
        data.CreateProductWarehouse(draftCap, warehouse, stock: 20, trackStock: true);

        var kitRoot = data.CreateProductRoot("Starter Kit Bundle", productType: apparel);
        kitRoot.RootUrl = "starter-kit-bundle";
        var kit = data.CreateProduct("Starter Kit Bundle", kitRoot, price: 39m);
        kit.Sku = "KIT-001";
        data.CreateProductWarehouse(kit, warehouse, stock: 10, trackStock: true);

        await data.SaveChangesAsync();

        var bundleService = _fixture.GetService<IProductBundleService>();
        var saveResult = await bundleService.SaveBundleConfigAsync(kit.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components =
            [
                new ProductBundleComponentInputDto { ComponentProductId = tee.Id, Quantity = 2, SortOrder = 1 },
                new ProductBundleComponentInputDto { ComponentProductId = draftCap.Id, Quantity = 1, SortOrder = 2 }
            ]
        });
        saveResult.Success.ShouldBeTrue();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();
        var detail = await catalogService.GetProductAsync("starter-kit-bundle");
        detail.ShouldNotBeNull();
        var kitVariant = detail.Variants.Single();
        kitVariant.IsBundle.ShouldBeTrue();
        kitVariant.BundleComponents.Count.ShouldBe(2);

        kitVariant.BundleComponents[0].Name.ShouldBe("Classic Tee - Black");
        kitVariant.BundleComponents[0].Quantity.ShouldBe(2);
        kitVariant.BundleComponents[0].Sku.ShouldBe("TEE-BLK");
        kitVariant.BundleComponents[0].ProductUrl.ShouldBe("/classic-tee");

        kitVariant.BundleComponents[1].Name.ShouldBe("Draft Cap - Navy");
        kitVariant.BundleComponents[1].Quantity.ShouldBe(1);
        // Draft component must not emit a broken storefront URL
        kitVariant.BundleComponents[1].ProductUrl.ShouldBeNull();
    }

    [Fact]
    public async Task CatalogSummaryAndSearch_PopulateSaleBadgeCompareAtPriceAndIgnoreStaleNonSalePreviousPrice()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        var apparel = data.CreateProductType("Apparel", "apparel");

        var saleRoot = data.CreateProductRoot("Sale Jacket", productType: apparel);
        saleRoot.RootUrl = "sale-jacket";
        var saleVariant = data.CreateProduct("Sale Jacket - M", saleRoot, price: 75m);
        saleVariant.OnSale = true;
        saleVariant.PreviousPrice = 100m;
        data.CreateProductWarehouse(saleVariant, warehouse, stock: 10, trackStock: true);

        var regularRoot = data.CreateProductRoot("Regular Jacket", productType: apparel);
        regularRoot.RootUrl = "regular-jacket";
        var regularVariant = data.CreateProduct("Regular Jacket - M", regularRoot, price: 80m);
        regularVariant.OnSale = false;
        regularVariant.PreviousPrice = 120m; // Stale previous price when not on sale
        data.CreateProductWarehouse(regularVariant, warehouse, stock: 10, trackStock: true);

        await data.SaveChangesAsync();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();
        var page = await catalogService.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 10 });

        var saleSummary = page.Items.Single(i => i.Id == saleRoot.Id);
        saleSummary.OnSale.ShouldBeTrue();
        saleSummary.CompareAtPrice.ShouldBe(100m);
        saleSummary.FormattedCompareAtPrice.ShouldBe("$100.00");
        saleSummary.DiscountPercentage.ShouldBe(25);

        var regularSummary = page.Items.Single(i => i.Id == regularRoot.Id);
        regularSummary.OnSale.ShouldBeFalse();
        regularSummary.CompareAtPrice.ShouldBeNull();
        regularSummary.FormattedCompareAtPrice.ShouldBeNull();
        regularSummary.DiscountPercentage.ShouldBeNull();

        // SearchAsync must return identical sale metadata
        var search = await catalogService.SearchAsync(new CatalogQueryParameters { Query = "Jacket", Page = 1, PageSize = 10 });
        var searchSale = search.Items.Single(i => i.Id == saleRoot.Id);
        searchSale.OnSale.ShouldBeTrue();
        searchSale.CompareAtPrice.ShouldBe(100m);
        searchSale.DiscountPercentage.ShouldBe(25);

        var searchRegular = search.Items.Single(i => i.Id == regularRoot.Id);
        searchRegular.OnSale.ShouldBeFalse();
        searchRegular.CompareAtPrice.ShouldBeNull();
    }

    [Fact]
    public void StorefrontDtoMapper_MapsAppliedDiscountsGroupedByDiscountIdWithManualAndAutomaticFlags()
    {
        var mapper = new StorefrontDtoMapper(
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ICurrencyConversionService>());
        var promoId = Guid.NewGuid();
        var autoId = Guid.NewGuid();

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            SubTotal = 100m,
            Discount = 15m,
            Total = 85m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Sku = "TEE-01",
                    Name = "Tee",
                    Quantity = 2,
                    Amount = 50m,
                    LineItemType = LineItemType.Product
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Summer Promo",
                    Quantity = 1,
                    Amount = -5m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = promoId.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = "SUMMER10"
                    }
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Summer Promo",
                    Quantity = 1,
                    Amount = -5m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = promoId.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = "SUMMER10"
                    }
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "VIP Auto 5%",
                    Quantity = 1,
                    Amount = -5m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = autoId.ToString()
                    }
                }
            ]
        };

        var displayCtx = new StorefrontDisplayContext(
            CurrencyCode: "USD",
            CurrencySymbol: "$",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: false,
            TaxCountryCode: "US",
            TaxRegionCode: null);

        var dto = mapper.MapBasket(basket, displayCtx, "$");
        dto.AppliedDiscounts.Count.ShouldBe(2);

        var promo = dto.AppliedDiscounts.Single(d => d.Id == promoId);
        promo.Code.ShouldBe("SUMMER10");
        promo.Amount.ShouldBe(10m);
        promo.FormattedAmount.ShouldBe("$10.00");
        promo.IsAutomatic.ShouldBeFalse();

        var auto = dto.AppliedDiscounts.Single(d => d.Id == autoId);
        auto.Name.ShouldBe("VIP Auto 5%");
        auto.Code.ShouldBeNull();
        auto.Amount.ShouldBe(5m);
        auto.FormattedAmount.ShouldBe("$5.00");
        auto.IsAutomatic.ShouldBeTrue();
    }

    [Fact]
    public async Task MerchelloReviewSchemaViewComponent_EmitsLinkedProductNodeIdMatchingPdpSchema()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Merino Scarf");
        await data.SaveChangesAsync();

        var reviewService = _fixture.GetService<IReviewService>();
        var submitted = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = root.Id,
            AuthorName = "Alex",
            AuthorEmail = "alex@example.com",
            Rating = 5,
            Body = "Warm and soft."
        });
        submitted.Success.ShouldBeTrue();
        await reviewService.ModerateReviewAsync(new ModerateReviewParameters
        {
            ReviewId = submitted.ResultObject!.Id,
            Status = ReviewStatus.Approved
        });

        var component = new MerchelloReviewSchemaViewComponent(reviewService)
        {
            ViewComponentContext = new ViewComponentContext
            {
                ViewContext = new ViewContext { HttpContext = new DefaultHttpContext() }
            }
        };

        var result = await component.InvokeAsync(root.Id, "Merino Scarf", "https://shop.example/merino-scarf", "SCARF-01");
        var model = result.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model.ShouldBeOfType<MerchelloReviewSchemaViewModel>();
        model.JsonLd.ShouldNotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(model.JsonLd!);
        doc.RootElement.GetProperty("@id").GetString().ShouldBe("https://shop.example/merino-scarf#product");
    }
}
