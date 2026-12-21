using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Merchello.Widgets.Models;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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

    [Fact]
    public async Task UploadCustomLineItemFile_EnforcesLifecycleMultiStoreNonVariantMagicBytesStreamingAndStructuredErrors()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "merchello-p4-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var data = _fixture.CreateDataBuilder();
            var productType = data.CreateProductType("Custom", "custom");

            // 1. Published product with valid non-variant FileUpload option
            var publishedRoot = data.CreateProductRoot("Custom Poster", productType: productType);
            var validUploadOption = new ProductOption
            {
                Id = Guid.NewGuid(),
                Name = "Artwork",
                Alias = "artwork",
                IsVariant = false,
                InputType = OptionInputType.FileUpload,
                AllowedFileExtensions = [".png", ".jpg"],
                MaxFileSizeBytes = 2048
            };
            publishedRoot.ProductOptions = [validUploadOption];
            var publishedVariant = data.CreateProduct("Custom Poster - A3", publishedRoot, price: 30m);

            // 2. Draft (unpublished) product with FileUpload option
            var draftRoot = data.CreateProductRoot("Draft Poster", productType: productType);
            draftRoot.Status = ProductStatus.Draft;
            draftRoot.ProductOptions =
            [
                new ProductOption
                {
                    Id = Guid.NewGuid(),
                    Name = "Artwork",
                    Alias = "artwork",
                    IsVariant = false,
                    InputType = OptionInputType.FileUpload
                }
            ];
            var draftVariant = data.CreateProduct("Draft Poster - A3", draftRoot, price: 30m);

            // 3. Published product whose only FileUpload option wrongly has IsVariant = true
            var variantUploadRoot = data.CreateProductRoot("Bad Option Product", productType: productType);
            variantUploadRoot.ProductOptions =
            [
                new ProductOption
                {
                    Id = Guid.NewGuid(),
                    Name = "Variant Upload",
                    Alias = "variant_upload",
                    IsVariant = true,
                    InputType = OptionInputType.FileUpload
                }
            ];
            var variantUploadProduct = data.CreateProduct("Bad Option Product - Default", variantUploadRoot, price: 15m);

            await data.SaveChangesAsync();

            var hostEnvMock = new Mock<IHostEnvironment>();
            hostEnvMock.SetupGet(h => h.ContentRootPath).Returns(tempRoot);
            var fileService = new CustomLineItemFileService(hostEnvMock.Object);

            var activeStoreId = Guid.NewGuid();
            var storeContextMock = new Mock<IStoreContext>();
            storeContextMock.SetupGet(s => s.CurrentStoreId).Returns(activeStoreId);

            // Allow only publishedRoot and variantUploadRoot in store A; block cross-store access dynamically
            HashSet<Guid> allowedRoots = [publishedRoot.Id, draftRoot.Id, variantUploadRoot.Id];
            var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
            multiStoreMock
                .Setup(m => m.GetAllowedProductRootIdsAsync(activeStoreId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => allowedRoots);

            var rateLimiterMock = new Mock<IRateLimiter>();
            var allowRateLimit = true;
            rateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Returns(() => allowRateLimit ? RateLimitResult.Allowed(1, 10) : RateLimitResult.RateLimited(11, 10, TimeSpan.FromSeconds(30)));

            var uploadHttpContext = new DefaultHttpContext();
            uploadHttpContext.Request.Headers["X-Requested-With"] = "fetch";
            var controller = new StorefrontApiController(
                _fixture.GetService<ICheckoutService>(),
                _fixture.GetService<ICheckoutDiscountService>(),
                _fixture.GetService<IStorefrontContextService>(),
                _fixture.GetService<IProductService>(),
                _fixture.GetService<ILocationsService>(),
                _fixture.GetService<ICurrencyService>(),
                new StorefrontDtoMapper(_fixture.GetService<ICurrencyService>(), _fixture.GetService<ICurrencyConversionService>()),
                Options.Create(new MerchelloSettings()),
                customLineItemFileService: fileService,
                rateLimiter: rateLimiterMock.Object,
                storeContext: storeContextMock.Object,
                multiStoreService: multiStoreMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = uploadHttpContext }
            };

            static IFormFile MakeFormFile(byte[] bytes, string fileName, string contentType = "image/png")
            {
                var ms = new MemoryStream(bytes);
                return new FormFile(ms, 0, bytes.Length, "file", fileName)
                {
                    Headers = new HeaderDictionary(),
                    ContentType = contentType
                };
            }

            var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };

            // A. Draft product rejected with structured CustomFileUploadResult
            var draftResult = await controller.UploadCustomLineItemFile(MakeFormFile(validPng, "art.png"), draftVariant.Id);
            var draftBad = draftResult.ShouldBeOfType<BadRequestObjectResult>();
            var draftPayload = draftBad.Value.ShouldBeOfType<CustomFileUploadResult>();
            draftPayload.Success.ShouldBeFalse();
            draftPayload.ErrorMessage.ShouldNotBeNullOrWhiteSpace();

            // B. Cross-store product rejected with identical uniform error message (no existence oracle)
            allowedRoots = [draftRoot.Id];
            var crossStoreResult = await controller.UploadCustomLineItemFile(MakeFormFile(validPng, "art.png"), publishedVariant.Id);
            var crossStoreBad = crossStoreResult.ShouldBeOfType<BadRequestObjectResult>();
            var crossStorePayload = crossStoreBad.Value.ShouldBeOfType<CustomFileUploadResult>();
            crossStorePayload.Success.ShouldBeFalse();
            crossStorePayload.ErrorMessage.ShouldBe(draftPayload.ErrorMessage);

            // Restore store scope
            allowedRoots = [publishedRoot.Id, draftRoot.Id, variantUploadRoot.Id];

            // C. Variant-flagged FileUpload option rejected with structured error
            var variantOptResult = await controller.UploadCustomLineItemFile(MakeFormFile(validPng, "art.png"), variantUploadProduct.Id);
            var variantOptPayload = variantOptResult.ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<CustomFileUploadResult>();
            variantOptPayload.Success.ShouldBeFalse();
            variantOptPayload.ErrorMessage.ShouldBe(draftPayload.ErrorMessage);

            // D. Spoofed PNG (SVG/HTML polyglot) rejected before leaving any file on disk
            var spoofBytes = Encoding.UTF8.GetBytes("<svg onload=alert(1)></svg>");
            var spoofResult = await controller.UploadCustomLineItemFile(MakeFormFile(spoofBytes, "xss.png"), publishedVariant.Id, validUploadOption.Id);
            var spoofPayload = spoofResult.ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<CustomFileUploadResult>();
            spoofPayload.Success.ShouldBeFalse();

            // E. Oversized streaming upload rejected & temp file cleaned up
            var oversizedPng = new byte[4096];
            Array.Copy(validPng, oversizedPng, validPng.Length);
            var bigResult = await controller.UploadCustomLineItemFile(MakeFormFile(oversizedPng, "huge.png"), publishedVariant.Id, validUploadOption.Id);
            var bigPayload = bigResult.ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<CustomFileUploadResult>();
            bigPayload.Success.ShouldBeFalse();
            bigPayload.ErrorMessage!.ShouldContain("KB");

            // F. Valid upload succeeds
            var okResult = await controller.UploadCustomLineItemFile(MakeFormFile(validPng, "logo.png"), publishedVariant.Id, validUploadOption.Id);
            var okPayload = okResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<CustomFileUploadResult>();
            okPayload.Success.ShouldBeTrue();
            okPayload.OpaqueToken.ShouldNotBeNullOrWhiteSpace();
            okPayload.VerifiedContentType.ShouldBe("image/png");

            // Verify zero leftover .tmp files exist in storage
            var storageDir = Path.Combine(tempRoot, "App_Data", "Merchello", "CustomUploads");
            Directory.GetFiles(storageDir, "*.tmp").ShouldBeEmpty();

            // G. Rate limit returns 429 with structured CustomFileUploadResult
            allowRateLimit = false;
            var limitedResult = await controller.UploadCustomLineItemFile(MakeFormFile(validPng, "logo.png"), publishedVariant.Id, validUploadOption.Id);
            var limitedObj = limitedResult.ShouldBeOfType<ObjectResult>();
            limitedObj.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
            limitedObj.Value.ShouldBeOfType<CustomFileUploadResult>().Success.ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VolumePriceTiers_WhenFxUnavailableAndNoQty1Row_NeverMixesCurrenciesOrFabricatesSavings()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Wholesale Bottle");
        root.RootUrl = "wholesale-bottle";
        var variant = data.CreateProduct("Wholesale Bottle - 1L", root, price: 100m);
        await data.SaveChangesAsync();

        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();

        var ukMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "United Kingdom",
            Alias = "uk-nofx",
            CurrencyCode = "GBP",
            CountryCodes = ["GB"],
            IsActive = true
        })).ResultObject!;

        var list = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "UK Partial Bulk",
            Alias = "uk-partial-bulk",
            CurrencyCode = "GBP",
            Priority = 100,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = ukMarket.Id }]
        })).ResultObject!;

        // Only MinQuantity=5 and MinQuantity=10 in GBP; NO MinQuantity=1 entry
        await priceListService.UpsertEntriesAsync(list.Id,
        [
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "GBP", Price = 70m, MinQuantity = 5 },
            new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "GBP", Price = 60m, MinQuantity = 10 }
        ]);

        // FX rate USD -> GBP is unavailable (returns null)
        var missingFxMock = new Mock<IExchangeRateCache>();
        missingFxMock
            .Setup(c => c.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var priceResolutionService = new PriceResolutionService(
            marketService,
            priceListService,
            missingFxMock.Object,
            _fixture.GetService<ICurrencyConversionService>(),
            _fixture.GetService<ICurrencyService>());

        var request = new PriceResolutionRequest
        {
            ProductId = variant.Id,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "GBP",
            CountryCode = "GB"
        };

        // Must return empty rather than mixing USD ($100) qty=1 with GBP (£70) qty=5+
        var tiers = await priceResolutionService.ResolvePriceTiersAsync(request);
        tiers.ShouldBeEmpty();

        var batch = await priceResolutionService.ResolveProductPricesWithTiersBatchAsync([request]);
        batch[variant.Id].PriceTiers.ShouldBeEmpty();
    }

    [Fact]
    public async Task GrossCatalogZeroTaxProduct_ReturnsPricesIncludeTaxFalseAcrossCatalogSummaryDetailAndWidgetResolver()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        data.AddServiceRegion(warehouse, "GB");
        var zeroTaxGroup = data.CreateTaxGroup("Zero-Rated Books", 0m);
        var productType = data.CreateProductType("Books", "books");

        var root = data.CreateProductRoot("Children's Storybook", taxGroup: zeroTaxGroup, productType: productType);
        root.RootUrl = "childrens-storybook";
        var variant = data.CreateProduct("Children's Storybook - Hardcover", root, price: 12m);
        data.CreateProductWarehouse(variant, warehouse, stock: 25, trackStock: true);
        await data.SaveChangesAsync();

        var displayCtx = new StorefrontDisplayContext(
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

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayCtx);

        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(zeroTaxGroup.Id, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var catalogService = new StorefrontCatalogService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IProductSearchService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<SlugHelper>(),
            storefrontContextService: storefrontContextMock.Object,
            priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
            taxService: taxServiceMock.Object);

        var page = await catalogService.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 10 });
        var summary = page.Items.Single(i => i.Id == root.Id);
        summary.PricesIncludeTax.ShouldBeFalse();
        summary.MinPrice.ShouldBe(12m);

        var detail = await catalogService.GetProductAsync("childrens-storybook", currencyCode: "GBP", countryCode: "GB");
        detail.ShouldNotBeNull();
        detail.PricesIncludeTax.ShouldBeFalse();

        variant.ProductRoot = root;
        var widgetPrice = await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
            variant,
            displayCtx,
            taxServiceMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IPriceResolutionService>());
        widgetPrice.IncludesTax.ShouldBeFalse();
    }

    [Fact]
    public void StorefrontDtoMapper_MatchesCheckoutDtoMapperForB2bTaxExemptBasketAndPaymentFeeDiscounts()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var currencyConversion = _fixture.GetService<ICurrencyConversionService>();
        var storefrontMapper = new StorefrontDtoMapper(currencyService, currencyConversion);
        var checkoutMapper = new CheckoutDtoMapper(
            new Mock<IStorefrontContextService>().Object,
            currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));

        var productLineId = Guid.NewGuid();
        var giftCardLineId = Guid.NewGuid();
        var promoDiscountId = Guid.NewGuid();
        var feeDiscountId = Guid.NewGuid();

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            CurrencySymbol = "£",
            SubTotal = 150m,
            AdjustedSubTotal = 140m,
            Discount = 12m,
            Tax = 0m,
            Shipping = 10m,
            PaymentFee = 5m,
            PaymentFeeTax = 0m,
            Total = 153m,
            IsTaxExempt = true,
            PricesIncludeTax = false,
            LineItems =
            [
                new LineItem
                {
                    Id = productLineId,
                    Sku = "B2B-ITEM",
                    Name = "Industrial Widget",
                    Quantity = 1,
                    Amount = 100m,
                    IsTaxable = true,
                    TaxRate = 20m,
                    LineItemType = LineItemType.Product
                },
                new LineItem
                {
                    Id = giftCardLineId,
                    Sku = "GC-50",
                    Name = "Gift Card",
                    Quantity = 1,
                    Amount = 50m,
                    IsTaxable = false,
                    TaxRate = 0m,
                    LineItemType = LineItemType.GiftCard
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "B2B 10% Off",
                    Quantity = 1,
                    Amount = -10m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = promoDiscountId.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = "B2B10",
                        [Constants.ExtendedDataKeys.ParentLineItemId] = productLineId.ToString()
                    }
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Payment Fee Waiver",
                    Quantity = 1,
                    Amount = -2m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = feeDiscountId.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = "NOFEE",
                        ["DiscountRewardType"] = "PaymentFee"
                    }
                }
            ]
        };
        basket.SetProtectedExtendedData(new Dictionary<string, string>
        {
            [Constants.ExtendedDataKeys.IsTaxExempt] = "true"
        });

        var displayCtx = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null)
        {
            CatalogPricesIncludeTax = false,
            IsShippingTaxable = true,
            ShippingTaxRate = 20m
        };

        var sfDto = storefrontMapper.MapBasket(basket, displayCtx, "£");
        var coDto = checkoutMapper.MapBasketToDto(basket, displayCtx);

        // Must NOT inflate product or discount chips by 20% VAT for tax-exempt B2B customer
        var sfProduct = sfDto.Items.Single(i => i.Id == productLineId);
        var coProduct = coDto.LineItems.Single(i => i.Id == productLineId);
        sfProduct.DisplayUnitPrice.ShouldBe(100m);
        sfProduct.DisplayUnitPrice.ShouldBe(coProduct.DisplayUnitPrice);
        sfProduct.DisplayLineTotal.ShouldBe(coProduct.DisplayLineTotal);

        sfDto.AppliedDiscounts.Count.ShouldBe(coDto.AppliedDiscounts.Count);
        foreach (var coDisc in coDto.AppliedDiscounts)
        {
            var sfDisc = sfDto.AppliedDiscounts.Single(d => d.Id == coDisc.Id);
            sfDisc.Amount.ShouldBe(coDisc.Amount);
            sfDisc.FormattedAmount.ShouldBe(coDisc.FormattedAmount);
        }

        sfDto.AppliedDiscounts.Single(d => d.Id == promoDiscountId).Amount.ShouldBe(10m);
        sfDto.AppliedDiscounts.Single(d => d.Id == feeDiscountId).Amount.ShouldBe(2m);
    }

    [Fact]
    public async Task CatalogSummaryAndSearch_PopulateHasRequiredOptionsAndBundleComponentMetadata()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        var productType = data.CreateProductType("Gifts", "gifts");

        var engravedRoot = data.CreateProductRoot("Engraved Mug", productType: productType);
        engravedRoot.RootUrl = "engraved-mug";
        engravedRoot.ProductOptions =
        [
            new ProductOption
            {
                Id = Guid.NewGuid(),
                Name = "Engraving Text",
                Alias = "engraving_text",
                IsVariant = false,
                IsRequired = true,
                InputType = OptionInputType.Text,
                MaxLength = 30
            }
        ];
        var engravedVariant = data.CreateProduct("Engraved Mug - Default", engravedRoot, price: 24m);
        data.CreateProductWarehouse(engravedVariant, warehouse, stock: 10, trackStock: true);

        var plainRoot = data.CreateProductRoot("Plain Mug", productType: productType);
        plainRoot.RootUrl = "plain-mug";
        var plainVariant = data.CreateProduct("Plain Mug - Default", plainRoot, price: 14m);
        plainVariant.Images = ["/media/plain-mug.jpg"];
        data.CreateProductWarehouse(plainVariant, warehouse, stock: 0, trackStock: true); // Out of stock

        var bundleRoot = data.CreateProductRoot("Mug Gift Set", productType: productType);
        bundleRoot.RootUrl = "mug-gift-set";
        var bundleVariant = data.CreateProduct("Mug Gift Set", bundleRoot, price: 32m);
        data.CreateProductWarehouse(bundleVariant, warehouse, stock: 5, trackStock: true);

        await data.SaveChangesAsync();

        var bundleService = _fixture.GetService<IProductBundleService>();
        (await bundleService.SaveBundleConfigAsync(bundleVariant.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.PrePacked,
            Components =
            [
                new ProductBundleComponentInputDto { ComponentProductId = engravedVariant.Id, Quantity = 1, IsOptional = false, SortOrder = 1 },
                new ProductBundleComponentInputDto { ComponentProductId = plainVariant.Id, Quantity = 1, IsOptional = true, SortOrder = 2 }
            ]
        })).Success.ShouldBeTrue();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();

        // 1. HasRequiredOptions on GetProductsAsync & SearchAsync
        var page = await catalogService.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 20 });
        page.Items.Single(i => i.Id == engravedRoot.Id).HasRequiredOptions.ShouldBeTrue();
        page.Items.Single(i => i.Id == plainRoot.Id).HasRequiredOptions.ShouldBeFalse();

        var search = await catalogService.SearchAsync(new CatalogQueryParameters { Query = "Mug", Page = 1, PageSize = 20 });
        search.Items.Single(i => i.Id == engravedRoot.Id).HasRequiredOptions.ShouldBeTrue();
        search.Items.Single(i => i.Id == plainRoot.Id).HasRequiredOptions.ShouldBeFalse();

        // 2. Bundle components carry ImageUrl, IsOptional, AvailableForPurchase, and InStock
        var bundleDetail = await catalogService.GetProductAsync("mug-gift-set");
        bundleDetail.ShouldNotBeNull();
        var components = bundleDetail.Variants.Single().BundleComponents;
        components.Count.ShouldBe(2);
        components[0].IsOptional.ShouldBeFalse();
        components[0].InStock.ShouldBeTrue();
        components[1].IsOptional.ShouldBeTrue();
        components[1].ImageUrl.ShouldBe("/media/plain-mug.jpg");
        components[1].InStock.ShouldBeFalse();
    }

    [Fact]
    public async Task PdpCombinedJsonLd_HasSingleAggregateRatingPerNodeId_AndAlternateUrlsEmitXDefaultOnlyWhenMultiLanguage()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Cashmere Throw");
        root.RootUrl = "cashmere-throw";
        await data.SaveChangesAsync();

        var reviewService = _fixture.GetService<IReviewService>();
        var submitted = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = root.Id,
            AuthorName = "Jordan",
            AuthorEmail = "jordan@example.com",
            Rating = 5,
            Body = "Superb quality."
        });
        submitted.Success.ShouldBeTrue();
        await reviewService.ModerateReviewAsync(new ModerateReviewParameters
        {
            ReviewId = submitted.ResultObject!.Id,
            Status = ReviewStatus.Approved
        });

        // 1. Combined PDP JSON-LD: Block 1 (base Product without aggregateRating or null/empty keys) + Block 2 (MerchelloReviewSchema linked via @id)
        const string productUrl = "https://shop.example/cashmere-throw";
        var baseProductSchema = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "Product",
            ["@id"] = $"{productUrl}#product",
            ["name"] = "Cashmere Throw",
            ["offers"] = new Dictionary<string, object>
            {
                ["@type"] = "Offer",
                ["url"] = productUrl,
                ["priceCurrency"] = "GBP",
                ["price"] = 120m
            }
        };
        var baseJson = JsonSerializer.Serialize(baseProductSchema);

        var reviewSchemaComponent = new MerchelloReviewSchemaViewComponent(reviewService)
        {
            ViewComponentContext = new ViewComponentContext
            {
                ViewContext = new ViewContext { HttpContext = new DefaultHttpContext() }
            }
        };
        var reviewResult = await reviewSchemaComponent.InvokeAsync(root.Id, productUrl: productUrl);
        var reviewModel = reviewResult.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model.ShouldBeOfType<MerchelloReviewSchemaViewModel>();
        reviewModel.JsonLd.ShouldNotBeNullOrWhiteSpace();

        using var doc1 = JsonDocument.Parse(baseJson);
        using var doc2 = JsonDocument.Parse(reviewModel.JsonLd!);

        doc1.RootElement.GetProperty("@id").GetString().ShouldBe($"{productUrl}#product");
        doc2.RootElement.GetProperty("@id").GetString().ShouldBe($"{productUrl}#product");

        // Exactly ONE aggregateRating across the combined blocks for this @id, and no empty/duplicate properties
        var aggregateRatingCount =
            (doc1.RootElement.TryGetProperty("aggregateRating", out _) ? 1 : 0) +
            (doc2.RootElement.TryGetProperty("aggregateRating", out _) ? 1 : 0);
        aggregateRatingCount.ShouldBe(1);
        doc1.RootElement.TryGetProperty("description", out _).ShouldBeFalse();
        doc1.RootElement.TryGetProperty("sku", out _).ShouldBeFalse();
        doc1.RootElement.TryGetProperty("image", out _).ShouldBeFalse();
        doc2.RootElement.TryGetProperty("name", out _).ShouldBeFalse();
        doc2.RootElement.TryGetProperty("sku", out _).ShouldBeFalse();
        doc2.RootElement.GetProperty("review").GetArrayLength().ShouldBe(1);

        // includeAggregateRating: false omits aggregateRating cleanly when invoked explicitly
        var reviewsOnlyResult = await reviewSchemaComponent.InvokeAsync(root.Id, productUrl: productUrl, includeAggregateRating: false);
        var reviewsOnlyModel = reviewsOnlyResult.ShouldBeOfType<ViewViewComponentResult>().ViewData!.Model.ShouldBeOfType<MerchelloReviewSchemaViewModel>();
        using var doc3 = JsonDocument.Parse(reviewsOnlyModel.JsonLd!);
        doc3.RootElement.TryGetProperty("aggregateRating", out _).ShouldBeFalse();
        doc3.RootElement.GetProperty("review").GetArrayLength().ShouldBe(1);

        // 2. AlternateUrls: single-language returns empty; multi-language emits default + translation + x-default
        var localizationService = _fixture.GetService<ICatalogLocalizationService>();
        var singleLangAlternates = await localizationService.GetAlternateUrlsForProductRootAsync(root.Id, root.RootUrl);
        singleLangAlternates.ShouldBeEmpty();

        await localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = root.Id,
            Culture = "fr-FR",
            RootName = "Plaid en Cachemire",
            RootUrl = "plaid-en-cachemire"
        });

        var multiLangAlternates = await localizationService.GetAlternateUrlsForProductRootAsync(root.Id, root.RootUrl);
        multiLangAlternates.ShouldContain(a => a.Culture == "fr-FR" && a.Url == "/fr/plaid-en-cachemire");
        multiLangAlternates.ShouldContain(a => a.Culture == "x-default" && a.Url == "/cashmere-throw");
    }
}
