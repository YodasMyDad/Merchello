using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

/// <summary>
/// Checkout sells a physical product only from a warehouse that has a stock record for the variant. The shop and the
/// product feeds must say the same.
/// </summary>
[Collection("Integration Tests")]
public class AvailabilityWithoutStockRecordTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AvailabilityWithoutStockRecordTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 5, true)]
    public async Task PhysicalVariant_IsInStock_OnlyWhenCheckoutCanSellIt(bool hasWarehouse, int? stock, bool isSellable)
    {
        var variant = await CreateVariantAsync(hasWarehouse, stock);

        var checkout = await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(new SelectWarehouseForProductParameters
        {
            Product = variant,
            ShippingAddress = new Address { CountryCode = "US" },
            Quantity = 1
        });
        var availability = await GetAvailabilityAsync(variant);

        checkout.Success.ShouldBe(isSellable);
        availability.HasStock.ShouldBe(isSellable);
        availability.AvailableStock.ShouldBe(stock ?? 0);
        availability.MaxOrderableQuantity.ShouldBe(stock ?? 0);
        (await CreateStorefront().GetProductsAvailabilityAsync([variant]))[variant.Id].HasStock.ShouldBe(isSellable);
        ProductFeedValueHelpers.ResolveAvailability(variant, variant.ProductRoot, "US", scopeToTargetCountry: true)
            .ShouldBe(isSellable ? "in_stock" : "out_of_stock");
        ProductFeedValueHelpers.ResolveSellableStock(variant, variant.ProductRoot, "US", scopeToTargetCountry: false).ShouldBe(stock ?? 0);
    }

    [Fact]
    public async Task LowStockThreshold_IsTheOneOfTheStoreSettings()
    {
        var variant = await CreateVariantAsync(hasWarehouse: true, stock: 8);
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var before = settings.LowStockThreshold;
        settings.LowStockThreshold = 10;
        try
        {
            (await GetAvailabilityAsync(variant)).LowStockThreshold.ShouldBe(10);
            (await CreateStorefront().GetProductsAvailabilityAsync([variant]))[variant.Id].LowStockThreshold.ShouldBe(10);
            (await CreateStorefront().GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters { Product = variant, CountryCode = "FR", Quantity = 1 }))
                .LowStockThreshold.ShouldBe(10);
        }
        finally
        {
            settings.LowStockThreshold = before;
        }
    }

    /// <summary>
    /// A shopper asks for 9 of a product that has 8. A store that hides its stock levels does not say how many there are.
    /// </summary>
    [Theory]
    [InlineData(true, "Only 8 available", "Insufficient stock (9 required, 8 available) for shipping to US", "Insufficient stock. Available: 8, Requested: 9")]
    [InlineData(false, "Not enough in stock", "Not enough in stock (9 required) for shipping to US", "There is not enough left in stock.")]
    public async Task TooMany_TheMessageHasTheStockCount_OnlyWithStockLevels(bool showStockLevels, string page, string checkout, string order)
    {
        var variant = await CreateVariantAsync(hasWarehouse: true, stock: 8);
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var before = settings.ShowStockLevels;
        settings.ShowStockLevels = showStockLevels;
        try
        {
            var question = new ProductAvailabilityParameters { Product = variant, CountryCode = "US", Quantity = 9 };
            (await CreateStorefront().GetProductAvailabilityForLocationAsync(question)).StatusMessage.ShouldBe(page);
            var line = new LineItem { Id = Guid.NewGuid(), ProductId = variant.Id, Quantity = 9, LineItemType = LineItemType.Product, Name = "Kettle" };
            (await CreateStorefront().GetBasketAvailabilityAsync([line], "US")).Items.Single().StatusMessage.ShouldBe(page);

            var basket = new Basket { LineItems = [line], ShippingAddress = new Address { CountryCode = "US" }, BillingAddress = new Address { CountryCode = "US" } };
            var groups = await _fixture.GetService<ICheckoutService>().GetOrderGroupsAsync(new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = new CheckoutSession { ShippingAddress = basket.ShippingAddress, BillingAddress = basket.BillingAddress }
            });
            groups.StockErrors.Single().ShouldEndWith(": " + checkout);

            var reservation = await _fixture.GetService<IInventoryService>().ReserveStockDetailedAsync(
                variant.Id, variant.ProductWarehouses.Single().WarehouseId, 9);
            reservation.ResultObject!.IsStockShort.ShouldBeTrue();
            InvoiceService.DescribeReservationFailure(reservation, showStockLevels).ShouldBe(order);
        }
        finally
        {
            settings.ShowStockLevels = before;
        }
    }

    [Fact]
    public async Task DigitalVariant_NeedsNoStockRecord()
    {
        var variant = await CreateVariantAsync(hasWarehouse: false, stock: null, isDigital: true);

        var availability = await GetAvailabilityAsync(variant);

        availability.HasStock.ShouldBeTrue();
        availability.MaxOrderableQuantity.ShouldBeNull();
        ProductFeedValueHelpers.ResolveAvailability(variant, variant.ProductRoot, "US", scopeToTargetCountry: true).ShouldBe("in_stock");
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(5, false, true)]
    [InlineData(null, true, true)]
    public async Task BundleComponent_IsInStock_OnlyWithAStockRecordOrWhenDigital(int? stock, bool isDigital, bool isInStock)
    {
        var component = await CreateVariantAsync(hasWarehouse: true, stock, isDigital);
        var bundle = await CreateVariantAsync(hasWarehouse: true, stock: null);
        var saved = await _fixture.GetService<IProductBundleService>().SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = component.Id, Quantity = 1 }]
        });

        saved.ResultObject!.Components.Single().ComponentInStock.ShouldBe(isInStock);
    }

    private async Task<Product> CreateVariantAsync(bool hasWarehouse, int? stock, bool isDigital = false)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Kettle", productType: builder.CreateProductType("Type", Guid.NewGuid().ToString("N")));
        root.IsDigitalProduct = isDigital;
        var warehouse = builder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US" }]);
        if (hasWarehouse)
        {
            builder.AddWarehouseToProductRoot(root, warehouse);
        }

        var variant = builder.CreateProduct("Kettle", root, 20m);
        if (stock.HasValue)
        {
            builder.CreateProductWarehouse(variant, warehouse, stock.Value);
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (await _fixture.GetService<IProductService>().GetVariantsByIds([variant.Id])).Single();
    }

    private Task<Merchello.Core.Storefront.Models.ProductLocationAvailability> GetAvailabilityAsync(Product variant) =>
        CreateStorefront().GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters { Product = variant, CountryCode = "US", Quantity = 1 });

    private StorefrontContextService CreateStorefront() =>
        ActivatorUtilities.CreateInstance<StorefrontContextService>(_fixture.ServiceProvider, Mock.Of<ICountryCurrencyMappingService>());
}
