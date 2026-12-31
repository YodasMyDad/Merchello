using System.Collections.Concurrent;
using Merchello.Controllers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

[Collection("Integration Tests")]
public class AuditBatchB14bWarehouseAndShippingIsolationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB14bWarehouseAndShippingIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S02_07_WarehouseServiceAndController_EnforceRestrictWarehousesToAssignedOnByIdEndpoints()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var builder = _fixture.CreateDataBuilder();
        var warehouseA = builder.CreateWarehouse("Warehouse A", "GB");
        builder.AddServiceRegion(warehouseA, "GB");
        var warehouseB = builder.CreateWarehouse("Warehouse B", "US");
        builder.AddServiceRegion(warehouseB, "US");
        var product = builder.CreateProduct("Widget");
        builder.AddWarehouseToProductRoot(product.ProductRoot, warehouseA);
        builder.AddWarehouseToProductRoot(product.ProductRoot, warehouseB);
        builder.CreateProductWarehouse(product, warehouseA, stock: 2, trackStock: true, reorderPoint: 5);
        builder.CreateProductWarehouse(product, warehouseB, stock: 20, trackStock: true, reorderPoint: 5);
        await builder.SaveChangesAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;
        await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [warehouseB.Id]);

        var locationsMock = new Mock<ILocationsService>();
        locationsMock
            .Setup(l => l.GetAvailableCountriesForWarehouseAsync(It.IsAny<GetAvailableCountriesForWarehouseParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("GB", "United Kingdom")]);

        var controller = new WarehousesApiController(
            warehouseService,
            new Mock<ISupplierService>().Object,
            locationsMock.Object,
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IProductService>(),
            new Mock<IFtpClientFactory>().Object,
            new AddressFactory());

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            // List & low-stock MUST exclude Warehouse A
            var list = await warehouseService.GetWarehouseListAsync();
            list.Select(w => w.Id).ShouldBe([warehouseB.Id]);
            var lowStock = await warehouseService.GetLowStockProducts();
            lowStock.ShouldBeEmpty();

            // By-ID reads & mutations MUST reject Warehouse A
            (await warehouseService.GetWarehouseDetailAsync(warehouseA.Id)).ShouldBeNull();
            (await warehouseService.GetWarehouseByIdAsync(warehouseA.Id)).ShouldBeNull();
            (await warehouseService.UpdateWarehouse(new UpdateWarehouseParameters { WarehouseId = warehouseA.Id, Name = "Hijacked" })).Success.ShouldBeFalse();
            (await warehouseService.DeleteWarehouse(warehouseA.Id, force: true)).Success.ShouldBeFalse();
            (await warehouseService.SetProductStock(new SetProductStockParameters { ProductId = product.Id, WarehouseId = warehouseA.Id, Stock = 999 })).Success.ShouldBeFalse();
            (await warehouseService.AdjustStock(new StockAdjustmentParameters { ProductId = product.Id, WarehouseId = warehouseA.Id, Adjustment = 5 })).Success.ShouldBeFalse();
            (await warehouseService.TransferStock(new TransferStockParameters { ProductId = product.Id, FromWarehouseId = warehouseA.Id, ToWarehouseId = warehouseB.Id, Quantity = 1 })).Success.ShouldBeFalse();
            (await warehouseService.AddServiceRegionAsync(warehouseA.Id, new CreateServiceRegionDto { CountryCode = "FR" })).Success.ShouldBeFalse();

            // Controller returns 404 / empty for Warehouse A
            (await controller.GetWarehouse(warehouseA.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            (await controller.GetAvailableDestinations(warehouseA.Id, CancellationToken.None)).ShouldBeEmpty();

            // Store B's assigned warehouse succeeds
            (await warehouseService.GetWarehouseDetailAsync(warehouseB.Id)).ShouldNotBeNull();

            // Creating a new warehouse under restricted Store B auto-assigns it so follow-up GetWarehouseDetailAsync succeeds
            var created = await warehouseService.CreateWarehouse(new CreateWarehouseParameters
            {
                Name = "Store B New WH",
                Code = "STB-WH2"
            });
            created.Success.ShouldBeTrue();
            (await warehouseService.GetWarehouseDetailAsync(created.ResultObject!.Id)).ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task S08_02_ShippingOptionServiceAndShippingService_EnforceRestrictWarehousesToAssigned()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var shippingOptionService = _fixture.GetService<IShippingOptionService>();
        var shippingService = _fixture.GetService<IShippingService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var builder = _fixture.CreateDataBuilder();
        var warehouseA = builder.CreateWarehouse("Warehouse A", "GB");
        builder.AddServiceRegion(warehouseA, "GB");
        var warehouseB = builder.CreateWarehouse("Warehouse B", "GB");
        builder.AddServiceRegion(warehouseB, "GB");

        var optionA = builder.CreateShippingOption("WH-A Standard", warehouseA, fixedCost: 5m);
        var costA = new ShippingCost { ShippingOptionId = optionA.Id, CountryCode = "GB", Cost = 5m };
        optionA.SetShippingCosts([costA]);

        var optionB = builder.CreateShippingOption("WH-B Standard", warehouseB, fixedCost: 8m);
        optionB.SetShippingCosts([new ShippingCost { ShippingOptionId = optionB.Id, CountryCode = "GB", Cost = 8m }]);

        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productRoot = builder.CreateProductRoot("Shared Product", taxGroup);
        var product = builder.CreateProduct("Shared Variant", productRoot, 50m);
        // Give Warehouse A HIGHER priority (0) and plenty of stock, Warehouse B lower priority (1) with 4 stock
        builder.AddWarehouseToProductRoot(productRoot, warehouseA, priorityOrder: 0);
        builder.AddWarehouseToProductRoot(productRoot, warehouseB, priorityOrder: 1);
        builder.CreateProductWarehouse(product, warehouseA, stock: 50, trackStock: true);
        builder.CreateProductWarehouse(product, warehouseB, stock: 4, trackStock: true);
        await builder.SaveChangesAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;
        await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [warehouseB.Id]);

        var optionsController = new ShippingOptionsApiController(shippingOptionService);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            // 1. ShippingOptionService & ShippingOptionsApiController MUST isolate Warehouse A options & child costs
            var allOptions = await optionsController.GetAll(CancellationToken.None);
            allOptions.Select(o => o.Id).ShouldBe([optionB.Id]);

            (await optionsController.GetById(optionA.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            (await optionsController.Delete(optionA.Id, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
            (await optionsController.DeleteCost(costA.Id, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
            (await optionsController.AddCost(optionA.Id, new CreateShippingCostDto { CountryCode = "US", Cost = 10m }, CancellationToken.None))
                .ShouldBeOfType<NotFoundObjectResult>();
            (await shippingOptionService.CreateAsync(new CreateShippingOptionDto
            {
                Name = "Cross-Store Option",
                WarehouseId = warehouseA.Id,
                ProviderKey = "flat-rate",
                FixedCost = 9m,
                IsEnabled = true
            })).Success.ShouldBeFalse();

            // 2. ShippingService MUST pick Warehouse B (and count only Warehouse B's 4 units, never Warehouse A's 50!)
            var fulfillment = await shippingService.GetFulfillmentOptionsForProductAsync(product.Id, "GB");
            fulfillment.CanAddToOrder.ShouldBeTrue();
            fulfillment.FulfillingWarehouse.ShouldNotBeNull();
            fulfillment.FulfillingWarehouse.Id.ShouldBe(warehouseB.Id);
            fulfillment.AvailableStock.ShouldBe(4);

            var defaultFulfillment = await shippingService.GetDefaultFulfillingWarehouseAsync(product.Id);
            defaultFulfillment.FulfillingWarehouse!.Id.ShouldBe(warehouseB.Id);
            defaultFulfillment.AvailableStock.ShouldBe(4);

            var productOptions = await shippingService.GetShippingOptionsForProductAsync(product.Id, "GB");
            productOptions.AvailableMethods.Select(m => m.Name).ShouldBe(["WH-B Standard"]);

            var warehouseAOptions = await shippingService.GetShippingOptionsForWarehouseAsync(warehouseA.Id, "GB");
            warehouseAOptions.CanShipToDestination.ShouldBeFalse();
            warehouseAOptions.Message.ShouldBe("Warehouse not found");

            (await shippingService.GetShippingOptionByIdAsync(optionA.Id)).ShouldBeNull();
            (await shippingService.GetShippingOptionByIdAsync(optionB.Id)).ShouldNotBeNull();
        }
    }

    [Fact]
    public void S08_04_ComputeDeliveryDateBoundsUtc_ShiftsMaxDeliveryDaysAlongsideMinAfterCutoff()
    {
        var option = new ShippingOptionInfo
        {
            Name = "Guaranteed Next Day",
            IsNextDay = true,
            AllowsDeliveryDateSelection = true,
            MinDeliveryDays = 1,
            MaxDeliveryDays = 1,
            NextDayCutOffTime = new TimeSpan(15, 0, 0)
        };

        var beforeCutoff = new DateTime(2026, 12, 9, 14, 0, 0, DateTimeKind.Utc);
        var (minBefore, maxBefore) = ShippingOptionInfo.ComputeDeliveryDateBoundsUtc(option, beforeCutoff);
        minBefore.ShouldBe(new DateTime(2026, 12, 10));
        maxBefore.ShouldBe(new DateTime(2026, 12, 10));

        // After 15:00 cutoff: both MinDeliveryDays and MaxDeliveryDays MUST shift +1 to 2026-12-11 (not null!)
        var afterCutoff = new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc);
        var (minAfter, maxAfter) = ShippingOptionInfo.ComputeDeliveryDateBoundsUtc(option, afterCutoff);
        minAfter.ShouldBe(new DateTime(2026, 12, 11));
        maxAfter.ShouldBe(new DateTime(2026, 12, 11));

        // Arbitrary future date MUST be rejected by ValidateDeliveryDate
        ShippingOptionInfo.ValidateDeliveryDate(option, new DateTime(2026, 12, 11), afterCutoff).ShouldBeNull();
        var error = ShippingOptionInfo.ValidateDeliveryDate(option, new DateTime(2026, 12, 18), afterCutoff);
        error.ShouldNotBeNull();
        error.ShouldContain("2026-12-11");
    }

    [Fact]
    public async Task S08_05_WarehouseQuoteCacheKeyIncludesItemsSubtotal_PreventingRateCollision()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var providerCalls = 0;
        var providerMock = new Mock<IShippingProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = "mock-carrier",
            DisplayName = "Mock Carrier",
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = true }
        });
        providerMock
            .Setup(p => p.IsAvailableFor(It.IsAny<ShippingQuoteRequest>()))
            .Returns(true);
        providerMock
            .Setup(p => p.GetRatesForAllServicesAsync(
                It.IsAny<ShippingQuoteRequest>(),
                It.IsAny<WarehouseProviderConfig>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ShippingQuoteRequest req, WarehouseProviderConfig _, CancellationToken _) =>
            {
                Interlocked.Increment(ref providerCalls);
                var insuredFee = req.ItemsSubtotal >= 1000m ? 45m : 10m;
                return new ShippingRateQuote
                {
                    ProviderKey = "mock-carrier",
                    ProviderName = "Mock Carrier",
                    ServiceLevels =
                    [
                        new ShippingServiceLevel
                        {
                            ServiceCode = "EXPRESS",
                            ServiceName = "Express",
                            TotalCost = insuredFee,
                            CurrencyCode = req.CurrencyCode ?? "USD"
                        }
                    ]
                };
            });

        var config = new ShippingProviderConfiguration { ProviderKey = "mock-carrier", IsEnabled = true };
        var registered = new RegisteredShippingProvider(providerMock.Object, config);

        var managerMock = new Mock<IShippingProviderManager>();
        managerMock
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registered]);

        var warehouseConfigMock = new Mock<IWarehouseProviderConfigService>();
        warehouseConfigMock
            .Setup(w => w.GetByWarehouseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var cache = new InMemoryQuoteCacheService();
        var quoteService = new ShippingQuoteService(
            scopeProvider,
            managerMock.Object,
            new ShippingCostResolver(),
            warehouseConfigMock.Object,
            cache,
            Options.Create(new MerchelloSettings()),
            currencyService,
            NullLogger<ShippingQuoteService>.Instance);

        var warehouseId = Guid.NewGuid();
        var origin = new Address { CountryCode = "US", PostalCode = "10001" };
        var packages = new List<ShipmentPackage> { new(2.0m, 20m, 20m, 10m) };

        var lowValueQuotes = await quoteService.GetQuotesForWarehouseAsync(new GetWarehouseQuotesParameters
        {
            WarehouseId = warehouseId,
            WarehouseAddress = origin,
            Packages = packages,
            DestinationCountry = "GB",
            DestinationPostal = "SW1A 1AA",
            Currency = "USD",
            ItemsSubtotal = 10m
        });

        var highValueQuotes = await quoteService.GetQuotesForWarehouseAsync(new GetWarehouseQuotesParameters
        {
            WarehouseId = warehouseId,
            WarehouseAddress = origin,
            Packages = packages,
            DestinationCountry = "GB",
            DestinationPostal = "SW1A 1AA",
            Currency = "USD",
            ItemsSubtotal = 5000m
        });

        providerCalls.ShouldBe(2);
        lowValueQuotes.Single().ServiceLevels.Single().TotalCost.ShouldBe(10m);
        highValueQuotes.Single().ServiceLevels.Single().TotalCost.ShouldBe(45m);
    }

    private sealed class InMemoryQuoteCacheService : ICacheService
    {
        private readonly ConcurrentDictionary<string, object?> _store = new(StringComparer.Ordinal);

        public async Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? ttl = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing) && existing is T typed)
            {
                return typed;
            }

            var created = await factory(cancellationToken);
            _store[key] = created;
            return created;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
