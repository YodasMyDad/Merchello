using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Services;

/// <summary>
/// Deep integration tests covering multi-warehouse stock splitting, destination &amp; postcode-aware
/// warehouse selection, multi-line stock consumption, order creation fail-closed guards,
/// split-order discount remainder reconciliation, shipment cancellation/deletion stock restoration,
/// partially-shipped cancellation reservation math, and storefront/product availability parity.
/// </summary>
[Collection("Integration Tests")]
public class MultiWarehouseStockAndShippingAuditTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly IShippingService _shippingService;
    private readonly ICheckoutService _checkoutService;
    private readonly IInvoiceService _invoiceService;
    private readonly IShipmentService _shipmentService;
    private readonly IInventoryService _inventoryService;
    private readonly IWarehouseService _warehouseService;
    private readonly IProductService _productService;
    private readonly IStorefrontContextService _storefrontContextService;
    private readonly AddressFactory _addressFactory = new();
    private readonly MerchelloSettings _settings;
    private readonly bool _showedStockLevels;

    public MultiWarehouseStockAndShippingAuditTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _shippingService = fixture.GetService<IShippingService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _shipmentService = fixture.GetService<IShipmentService>();
        _inventoryService = fixture.GetService<IInventoryService>();
        _warehouseService = fixture.GetService<IWarehouseService>();
        _productService = fixture.GetService<IProductService>();
        // Construct real StorefrontContextService (ServiceTestFixture registers a mock for IStorefrontContextService)
        _storefrontContextService = new StorefrontContextService(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            fixture.GetService<IOptions<MerchelloSettings>>(),
            fixture.GetService<ILocationsService>(),
            fixture.GetService<ILocalityCatalog>(),
            fixture.GetService<ICurrencyService>(),
            Mock.Of<ICountryCurrencyMappingService>(),
            fixture.GetService<IExchangeRateCache>(),
            _checkoutService,
            _productService,
            fixture.GetService<ITaxProviderManager>(),
            fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManager: fixture.GetService<IShippingProviderManager>());

        // So that the messages say how many there are
        _settings = fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync().GetAwaiter().GetResult().Merchello;
        _showedStockLevels = _settings.ShowStockLevels;
        _settings.ShowStockLevels = true;
    }

    public void Dispose() => _settings.ShowStockLevels = _showedStockLevels;

    [Fact]
    public async Task MultiWarehouseSplit_WithDestinationRestrictions_SplitsOnlyEligibleWarehousesAndExcludesNonServingStock()
    {
        // Arrange: 4 total stock across 3 warehouses:
        //   WH-UK (priority 1, GB only): 1 in stock
        //   WH-US-East (priority 2, US + GB): 1 in stock
        //   WH-US-West (priority 3, US only): 2 in stock
        // Customer in US can ONLY receive up to 3 units (WH-US-East 1 + WH-US-West 2), never WH-UK!
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var whUk = builder.CreateWarehouse("UK Warehouse", "GB");
        builder.AddServiceRegion(whUk, "GB");
        builder.CreateShippingOption("UK Std", whUk, fixedCost: 5m);

        var whUsEast = builder.CreateWarehouse("US East Warehouse", "US");
        builder.AddServiceRegion(whUsEast, "US");
        builder.AddServiceRegion(whUsEast, "GB");
        builder.CreateShippingOption("US East Std", whUsEast, fixedCost: 7m);

        var whUsWest = builder.CreateWarehouse("US West Warehouse", "US");
        builder.AddServiceRegion(whUsWest, "US");
        builder.CreateShippingOption("US West Std", whUsWest, fixedCost: 9m);

        var root = builder.CreateProductRoot("Global Widget", taxGroup);
        var product = builder.CreateProduct("Global Widget - Default", root, price: 25m);
        builder.AddWarehouseToProductRoot(root, whUk, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, whUsEast, priorityOrder: 2);
        builder.AddWarehouseToProductRoot(root, whUsWest, priorityOrder: 3);
        builder.CreateProductWarehouse(product, whUk, stock: 1);
        builder.CreateProductWarehouse(product, whUsEast, stock: 1);
        builder.CreateProductWarehouse(product, whUsWest, stock: 2);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Fulfillment options for US must report 3 available (NOT 4!)
        var usFulfillment = await _shippingService.GetFulfillmentOptionsForProductAsync(product.Id, "US");
        usFulfillment.CanAddToOrder.ShouldBeTrue();
        usFulfillment.AvailableStock.ShouldBe(3);
        usFulfillment.FulfillingWarehouse!.Id.ShouldBe(whUsEast.Id);

        // 2. Storefront availability for US must also report 3 available
        var loadedProduct = await _productService.GetProduct(new Merchello.Core.Products.Services.Parameters.GetProductParameters
        {
            ProductId = product.Id,
            IncludeProductRoot = true,
            IncludeProductWarehouses = true,
            IncludeProductRootWarehouses = true,
            IncludeShippingRestrictions = true,
            NoTracking = true
        });
        var storefrontAvailability = await _storefrontContextService.GetProductAvailabilityForLocationAsync(
            new ProductAvailabilityParameters
            {
                Product = loadedProduct!,
                CountryCode = "US",
                Quantity = 3
            });
        storefrontAvailability.CanShipToLocation.ShouldBeTrue();
        storefrontAvailability.HasStock.ShouldBeTrue();
        storefrontAvailability.AvailableStock.ShouldBe(3);

        // 3. Basket for US with qty 3 splits cleanly across WH-US-East (1) and WH-US-West (2)
        var basket3 = _checkoutService.CreateBasket("USD");
        basket3.LineItems.Add(_checkoutService.CreateLineItem(product, 3));
        var usAddress = CreateAddress("US", "10001");
        var splitResult = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket3,
            ShippingAddress = usAddress
        });

        splitResult.Success.ShouldBeTrue();
        splitResult.WarehouseGroups.Count.ShouldBe(2);
        splitResult.WarehouseGroups.ShouldNotContain(g => g.WarehouseId == whUk.Id);
        splitResult.WarehouseGroups.Single(g => g.WarehouseId == whUsEast.Id).LineItems.Single().Quantity.ShouldBe(1);
        splitResult.WarehouseGroups.Single(g => g.WarehouseId == whUsWest.Id).LineItems.Single().Quantity.ShouldBe(2);

        // 4. Basket for US with qty 4 fails with stock error (only 3 US-eligible units)
        var basket4 = _checkoutService.CreateBasket("USD");
        basket4.LineItems.Add(_checkoutService.CreateLineItem(product, 4));
        var overResult = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket4,
            ShippingAddress = usAddress
        });

        overResult.Success.ShouldBeFalse();
        overResult.StockErrors.ShouldNotBeEmpty();
        overResult.StockErrors[0].ShouldContain("3 available");
    }

    [Fact]
    public async Task Priority1WarehousePostcodeBlocked_FallsBackToPriority2WarehouseWithSurcharge()
    {
        // Arrange:
        //   WH-1 (priority 1, GB): Standard £5, blocks IV21-IV28 (Scottish Highlands)
        //   WH-2 (priority 2, GB): Highlands Courier £8 + £15 surcharge on IV21-IV28
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("Mainland Hub", "GB");
        builder.AddServiceRegion(wh1, "GB");
        var wh1Option = builder.CreateShippingOption("Mainland Standard", wh1, fixedCost: 5m);
        wh1Option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                ShippingOptionId = wh1Option.Id,
                CountryCode = "GB",
                Pattern = "IV21-IV28",
                MatchType = PostcodeMatchType.OutcodeRange,
                Action = PostcodeRuleAction.Block
            }
        ]);

        var wh2 = builder.CreateWarehouse("Highlands Specialist Hub", "GB");
        builder.AddServiceRegion(wh2, "GB");
        var wh2Option = builder.CreateShippingOption("Highlands Courier", wh2, fixedCost: 8m);
        wh2Option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                ShippingOptionId = wh2Option.Id,
                CountryCode = "GB",
                Pattern = "IV21-IV28",
                MatchType = PostcodeMatchType.OutcodeRange,
                Action = PostcodeRuleAction.Surcharge,
                Surcharge = 15m
            }
        ]);

        var root = builder.CreateProductRoot("Outdoor Tent", taxGroup);
        var product = builder.CreateProduct("Outdoor Tent - Default", root, price: 120m);
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, wh2, priorityOrder: 2);
        builder.CreateProductWarehouse(product, wh1, stock: 10);
        builder.CreateProductWarehouse(product, wh2, stock: 10);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));

        // Act 1: Remote Highlands postcode IV25 2CD -> must skip blocked WH-1 and route to WH-2 (£8 + £15 = £23)
        var highlandsResult = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = CreateAddress("GB", "IV25 2CD")
        });

        highlandsResult.Success.ShouldBeTrue();
        highlandsResult.WarehouseGroups.Count.ShouldBe(1);
        highlandsResult.WarehouseGroups[0].WarehouseId.ShouldBe(wh2.Id);
        highlandsResult.WarehouseGroups[0].AvailableShippingOptions.Single().Cost.ShouldBe(23m);

        // Act 2: London postcode SW1A 1AA -> uses priority-1 WH-1 at £5
        var londonResult = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = CreateAddress("GB", "SW1A 1AA")
        });

        londonResult.Success.ShouldBeTrue();
        londonResult.WarehouseGroups.Count.ShouldBe(1);
        londonResult.WarehouseGroups[0].WarehouseId.ShouldBe(wh1.Id);
        londonResult.WarehouseGroups[0].AvailableShippingOptions.Single().Cost.ShouldBe(5m);
    }

    [Fact]
    public async Task MultiWarehouseSplit_SkipsPostcodeBlockedPriority1Warehouse_AndDoesNotCountBlockedStock()
    {
        // Arrange: WH-1 (2 stock, blocks IV21-IV28), WH-2 (2 stock, ships), WH-3 (2 stock, ships)
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("Blocked Hub", "GB");
        builder.AddServiceRegion(wh1, "GB");
        var wh1Option = builder.CreateShippingOption("WH1 Std", wh1, fixedCost: 5m);
        wh1Option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                ShippingOptionId = wh1Option.Id,
                CountryCode = "GB",
                Pattern = "IV21-IV28",
                MatchType = PostcodeMatchType.OutcodeRange,
                Action = PostcodeRuleAction.Block
            }
        ]);

        var wh2 = builder.CreateWarehouse("Shippable Hub A", "GB");
        builder.AddServiceRegion(wh2, "GB");
        builder.CreateShippingOption("WH2 Std", wh2, fixedCost: 6m);

        var wh3 = builder.CreateWarehouse("Shippable Hub B", "GB");
        builder.AddServiceRegion(wh3, "GB");
        builder.CreateShippingOption("WH3 Std", wh3, fixedCost: 7m);

        var root = builder.CreateProductRoot("Hiking Boots", taxGroup);
        var product = builder.CreateProduct("Hiking Boots - Size 10", root, price: 80m);
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, wh2, priorityOrder: 2);
        builder.AddWarehouseToProductRoot(root, wh3, priorityOrder: 3);
        builder.CreateProductWarehouse(product, wh1, stock: 2);
        builder.CreateProductWarehouse(product, wh2, stock: 2);
        builder.CreateProductWarehouse(product, wh3, stock: 2);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Qty 3 to IV25 2CD -> splits WH-2 (2) + WH-3 (1), completely skips WH-1
        var basket3 = _checkoutService.CreateBasket("GBP");
        basket3.LineItems.Add(_checkoutService.CreateLineItem(product, 3));
        var result3 = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket3,
            ShippingAddress = CreateAddress("GB", "IV25 2CD")
        });

        result3.Success.ShouldBeTrue();
        result3.WarehouseGroups.Count.ShouldBe(2);
        result3.WarehouseGroups.ShouldNotContain(g => g.WarehouseId == wh1.Id);
        result3.WarehouseGroups.Single(g => g.WarehouseId == wh2.Id).LineItems.Single().Quantity.ShouldBe(2);
        result3.WarehouseGroups.Single(g => g.WarehouseId == wh3.Id).LineItems.Single().Quantity.ShouldBe(1);

        // Qty 5 to IV25 2CD -> fails with 4 available (does NOT pull blocked WH-1's 2 units)
        var basket5 = _checkoutService.CreateBasket("GBP");
        basket5.LineItems.Add(_checkoutService.CreateLineItem(product, 5));
        var result5 = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket5,
            ShippingAddress = CreateAddress("GB", "IV25 2CD")
        });

        result5.Success.ShouldBeFalse();
        result5.StockErrors.ShouldNotBeEmpty();
        result5.StockErrors[0].ShouldContain("4 available");
    }

    [Fact]
    public async Task MultiLineSameProductBasket_TracksCumulativeStockAcrossLinesInGroupingAndStorefront()
    {
        // Arrange: Product P has WH-1 stock 3, WH-2 stock 2 (total 5)
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("WH1", "GB");
        builder.AddServiceRegion(wh1, "GB");
        builder.CreateShippingOption("WH1 Std", wh1, fixedCost: 5m);

        var wh2 = builder.CreateWarehouse("WH2", "GB");
        builder.AddServiceRegion(wh2, "GB");
        builder.CreateShippingOption("WH2 Std", wh2, fixedCost: 6m);

        var root = builder.CreateProductRoot("Custom Mug", taxGroup);
        var product = builder.CreateProduct("Custom Mug - White", root, price: 15m);
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, wh2, priorityOrder: 2);
        builder.CreateProductWarehouse(product, wh1, stock: 3);
        builder.CreateProductWarehouse(product, wh2, stock: 2);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Scenario A: Two line items for same variant totaling 5 units (Line 1: 2, Line 2: 3)
        // Line 1 consumes 2 from WH-1 (leaving 1 at WH-1).
        // Line 2 MUST split: 1 from WH-1 + 2 from WH-2 (total WH-1 = 3, WH-2 = 2).
        var basket5 = _checkoutService.CreateBasket("GBP");
        var line1 = _checkoutService.CreateLineItem(product, 2);
        var line2 = _checkoutService.CreateLineItem(product, 3);
        basket5.LineItems.Add(line1);
        basket5.LineItems.Add(line2);

        var result5 = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket5,
            ShippingAddress = CreateAddress("GB", "SW1A 1AA")
        });

        result5.Success.ShouldBeTrue();
        var wh1Qty = result5.WarehouseGroups.Single(g => g.WarehouseId == wh1.Id).LineItems.Sum(li => li.Quantity);
        var wh2Qty = result5.WarehouseGroups.Single(g => g.WarehouseId == wh2.Id).LineItems.Sum(li => li.Quantity);
        wh1Qty.ShouldBe(3);
        wh2Qty.ShouldBe(2);

        // Scenario B: Two line items totaling 6 units (> 5 total stock)
        var basket6 = _checkoutService.CreateBasket("GBP");
        var overLine1 = _checkoutService.CreateLineItem(product, 3);
        var overLine2 = _checkoutService.CreateLineItem(product, 3);
        basket6.LineItems.Add(overLine1);
        basket6.LineItems.Add(overLine2);

        var result6 = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket6,
            ShippingAddress = CreateAddress("GB", "SW1A 1AA")
        });
        result6.Success.ShouldBeFalse();
        result6.StockErrors.ShouldNotBeEmpty();

        // StorefrontContextService.GetBasketAvailabilityAsync must ALSO detect cumulative shortage
        var availability = await _storefrontContextService.GetBasketAvailabilityAsync(
            basket6.LineItems,
            countryCode: "GB");
        availability.AllItemsAvailable.ShouldBeFalse();
        availability.Items.Single(i => i.LineItemId == overLine1.Id).HasStock.ShouldBeTrue();
        var secondItemAvail = availability.Items.Single(i => i.LineItemId == overLine2.Id);
        secondItemAvail.HasStock.ShouldBeFalse();
        secondItemAvail.StatusMessage.ShouldBe("Only 2 available");
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_WhenOnePhysicalItemSucceedsAndSecondIsOutOfStock_FailsClosed()
    {
        // Arrange: Product A in stock for US, Product B has 0 stock for US
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var whUs = builder.CreateWarehouse("US Hub", "US");
        builder.AddServiceRegion(whUs, "US");
        var usStd = builder.CreateShippingOption("US Std", whUs, fixedCost: 5m);

        var rootA = builder.CreateProductRoot("In Stock Item", taxGroup);
        var prodA = builder.CreateProduct("In Stock Item - Default", rootA, price: 20m);
        builder.AddWarehouseToProductRoot(rootA, whUs, priorityOrder: 1);
        builder.CreateProductWarehouse(prodA, whUs, stock: 10);

        var rootB = builder.CreateProductRoot("Out Of Stock Item", taxGroup);
        var prodB = builder.CreateProduct("Out Of Stock Item - Default", rootB, price: 30m);
        builder.AddWarehouseToProductRoot(rootB, whUs, priorityOrder: 1);
        builder.CreateProductWarehouse(prodB, whUs, stock: 0);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD");
        basket.LineItems.Add(_checkoutService.CreateLineItem(prodA, 1));
        basket.LineItems.Add(_checkoutService.CreateLineItem(prodB, 1));
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US"
        });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress("US", "10001"),
            ShippingAddress = CreateAddress("US", "10001"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [whUs.Id] = SelectionKeyExtensions.ForShippingOption(usStd.Id)
            }
        };

        // Act
        var createResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);

        // Assert: MUST fail closed and create zero invoices (never dump ProdB into ProdA's order!)
        createResult.Success.ShouldBeFalse();
        createResult.ResultObject.ShouldBeNull();
        (await _fixture.DbContext.Invoices.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_RejectsDisabledOrWrongWarehouseShippingOption()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("WH1", "GB");
        builder.AddServiceRegion(wh1, "GB");
        var wh1Valid = builder.CreateShippingOption("WH1 Valid", wh1, fixedCost: 10m);
        var wh1Disabled = builder.CreateShippingOption("WH1 Disabled Cheap", wh1, fixedCost: 0m);
        wh1Disabled.IsEnabled = false;

        var wh2 = builder.CreateWarehouse("WH2", "GB");
        builder.AddServiceRegion(wh2, "GB");
        var wh2Option = builder.CreateShippingOption("WH2 Cheap", wh2, fixedCost: 1m);

        var root = builder.CreateProductRoot("Chair", taxGroup);
        var product = builder.CreateProduct("Chair - Oak", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.CreateProductWarehouse(product, wh1, stock: 10);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });

        // 1. Disabled shipping option on same warehouse -> rejected
        var disabledSession = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress("GB", "SW1A 1AA"),
            ShippingAddress = CreateAddress("GB", "SW1A 1AA"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [wh1.Id] = SelectionKeyExtensions.ForShippingOption(wh1Disabled.Id)
            }
        };
        var disabledResult = await _invoiceService.CreateOrderFromBasketAsync(basket, disabledSession);
        disabledResult.Success.ShouldBeFalse();

        // 2. Shipping option belonging to a different warehouse -> rejected
        var wrongWhSession = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress("GB", "SW1A 1AA"),
            ShippingAddress = CreateAddress("GB", "SW1A 1AA"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [wh1.Id] = SelectionKeyExtensions.ForShippingOption(wh2Option.Id)
            }
        };
        var wrongWhResult = await _invoiceService.CreateOrderFromBasketAsync(basket, wrongWhSession);
        wrongWhResult.Success.ShouldBeFalse();

        // 3. Valid enabled option on WH1 -> succeeds
        var validSession = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress("GB", "SW1A 1AA"),
            ShippingAddress = CreateAddress("GB", "SW1A 1AA"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [wh1.Id] = SelectionKeyExtensions.ForShippingOption(wh1Valid.Id)
            }
        };
        var validResult = await _invoiceService.CreateOrderFromBasketAsync(basket, validSession);
        validResult.Success.ShouldBeTrue();
        validResult.ResultObject!.Orders!.Single().ShippingCost.ShouldBe(10m);
    }

    [Fact]
    public async Task CreateOrderFromBasketAsync_SplitOrderFixedDiscount_ReconcilesRoundingRemainderWithZeroCentLoss()
    {
        // Arrange: Product split 1 + 1 + 1 across 3 warehouses, with -$10.00 fixed product discount
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("WH1", "GB");
        var wh2 = builder.CreateWarehouse("WH2", "GB");
        var wh3 = builder.CreateWarehouse("WH3", "GB");
        builder.AddServiceRegion(wh1, "GB");
        builder.AddServiceRegion(wh2, "GB");
        builder.AddServiceRegion(wh3, "GB");
        builder.CreateShippingOption("WH1 Std", wh1, fixedCost: 5m);
        builder.CreateShippingOption("WH2 Std", wh2, fixedCost: 5m);
        builder.CreateShippingOption("WH3 Std", wh3, fixedCost: 5m);

        var root = builder.CreateProductRoot("Split Discount Item", taxGroup);
        var product = builder.CreateProduct("Split Discount Item - Default", root, price: 20m);
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, wh2, priorityOrder: 2);
        builder.AddWarehouseToProductRoot(root, wh3, priorityOrder: 3);
        builder.CreateProductWarehouse(product, wh1, stock: 1);
        builder.CreateProductWarehouse(product, wh2, stock: 1);
        builder.CreateProductWarehouse(product, wh3, stock: 1);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        var productLine = _checkoutService.CreateLineItem(product, 3);
        basket.LineItems.Add(productLine);

        // Attach a -$10.00 fixed discount directly linked to productLine
        var discountLine = builder.CreateDiscountLineItem(
            name: "£10 Off",
            sku: "DISC-10-OFF",
            amount: -10.00m,
            dependantLineItemSku: productLine.Sku,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                [Constants.ExtendedDataKeys.DiscountValue] = "10.00",
                [Constants.ExtendedDataKeys.ParentLineItemId] = productLine.Id.ToString()
            });
        basket.LineItems.Add(discountLine);

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress("GB", "SW1A 1AA"),
            ShippingAddress = CreateAddress("GB", "SW1A 1AA")
        };

        // Act
        var createResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);

        // Assert: 3 orders created, sum of split discounts is EXACTLY -10.00 (not -9.99!)
        createResult.Success.ShouldBeTrue();
        var invoice = createResult.ResultObject!;
        invoice.Orders!.Count.ShouldBe(3);

        var discountLines = invoice.Orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();

        discountLines.Count.ShouldBe(3);
        discountLines.Sum(d => d.Amount).ShouldBe(-10.00m);
    }

    [Fact]
    public async Task ShipmentLifecycle_CancelAndDeleteRestoreStock_AndPartiallyShippedOrderCancelPreservesOtherReservations()
    {
        // Arrange: Product with Stock = 10 at WH-1 and WH-2 (WH-1 has product.ShippingOptions[0],
        // while Order 1 is explicitly assigned to WH-2 to also verify CreateShipmentsFromOrderAsync honors order.WarehouseId!)
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("WH1", "GB");
        var wh2 = builder.CreateWarehouse("WH2", "GB");
        builder.AddServiceRegion(wh1, "GB");
        builder.AddServiceRegion(wh2, "GB");
        var wh1Opt = builder.CreateShippingOption("WH1 Std", wh1, fixedCost: 5m);
        var wh2Opt = builder.CreateShippingOption("WH2 Std", wh2, fixedCost: 5m);

        var root = builder.CreateProductRoot("Inventory Widget", taxGroup);
        var product = builder.CreateProduct("Inventory Widget - Default", root, price: 20m);
        product.ShippingOptions.Add(wh1Opt); // Intentionally WH1 first on product.ShippingOptions!
        builder.AddWarehouseToProductRoot(root, wh1, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, wh2, priorityOrder: 2);
        builder.CreateProductWarehouse(product, wh1, stock: 10);
        builder.CreateProductWarehouse(product, wh2, stock: 10);

        var invoice1 = builder.CreateInvoice(total: 100m);
        var order1 = builder.CreateOrder(invoice1, wh2, wh2Opt, OrderStatus.ReadyToFulfill);
        var order1Line = builder.CreateLineItem(order1, product, quantity: 5, amount: 20m, taxRate: 0m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Reserve 5 units at WH-2 for Order 1 -> WH-2: Stock=10, Reserved=5
        (await _inventoryService.ReserveStockAsync(product.Id, wh2.Id, 5)).ResultObject.ShouldBeTrue();

        // Step 1: CreateShipmentsFromOrderAsync for partial qty 2 -> MUST use order1.WarehouseId (WH-2), NOT WH-1!
        var createdShipments = await _shipmentService.CreateShipmentsFromOrderAsync(new CreateShipmentsParameters
        {
            OrderId = order1.Id,
            ShippingAddress = CreateAddress("GB", "SW1A 1AA"),
            LineItemsToShip = new Dictionary<Guid, int> { [order1Line.Id] = 2 }
        });

        createdShipments.Count.ShouldBe(1);
        createdShipments[0].WarehouseId.ShouldBe(wh2.Id);
        createdShipments[0].LineItems.Single().Id.ShouldBe(order1Line.Id); // Preserved source LineItem.Id!

        using (var db1 = _fixture.CreateDbContext())
        {
            var pw1 = await db1.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == wh1.Id);
            var pw2 = await db1.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == wh2.Id);
            pw1.Stock.ShouldBe(10); // Untouched!
            pw2.Stock.ShouldBe(8);  // Allocated 2
            pw2.ReservedStock.ShouldBe(3); // 5 - 2 = 3 remaining reserved
        }

        // Step 2: Cancel Preparing shipment -> Order reverts to ReadyToFulfill AND WH-2 restores Stock=10, Reserved=5!
        var cancelShipmentResult = await _shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = createdShipments[0].Id,
            NewStatus = ShipmentStatus.Cancelled
        });
        cancelShipmentResult.Success.ShouldBeTrue();

        using (var db2 = _fixture.CreateDbContext())
        {
            var ord = await db2.Orders.FirstAsync(o => o.Id == order1.Id);
            ord.Status.ShouldBe(OrderStatus.ReadyToFulfill);

            var pw2 = await db2.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == wh2.Id);
            pw2.Stock.ShouldBe(10);
            pw2.ReservedStock.ShouldBe(5);
        }

        // Step 3: Create a Preparing shipment for qty 2 (Order -> Processing; WH-2: Stock=8, Reserved=3),
        // then delete it -> restores Stock=10, Reserved=5 and reverts Order to ReadyToFulfill
        var shipment2Result = await _shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order1.Id,
            LineItems = new Dictionary<Guid, int> { [order1Line.Id] = 2 }
        });
        shipment2Result.Success.ShouldBeTrue();

        var deleted = await _shipmentService.DeleteShipmentAsync(shipment2Result.ResultObject!.Id);
        deleted.ShouldBeTrue();

        using (var db2b = _fixture.CreateDbContext())
        {
            var ord = await db2b.Orders.FirstAsync(o => o.Id == order1.Id);
            ord.Status.ShouldBe(OrderStatus.ReadyToFulfill);

            var pw2 = await db2b.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == wh2.Id);
            pw2.Stock.ShouldBe(10);
            pw2.ReservedStock.ShouldBe(5);
        }

        // Step 4: Create a Preparing shipment for qty 2 (Order -> Processing; WH-2: Stock=8, Reserved=3).
        // Another customer reserves 3 units at WH-2 -> WH-2: Stock=8, Reserved=6.
        // Cancelling Order 1 MUST cancel the Preparing shipment (reversing its 2 allocated units: Stock=8 -> 10)
        // AND release ONLY the 3 unallocated reserved units (NOT all 5!), preserving Customer 2's 3-unit reservation!
        var shipment3Result = await _shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order1.Id,
            LineItems = new Dictionary<Guid, int> { [order1Line.Id] = 2 }
        });
        shipment3Result.Success.ShouldBeTrue();

        (await _inventoryService.ReserveStockAsync(product.Id, wh2.Id, 3)).ResultObject.ShouldBeTrue();

        var cancelOrderResult = await _invoiceService.CancelOrderAsync(order1.Id, "Customer cancelled remaining items");
        cancelOrderResult.Success.ShouldBeTrue();

        using (var db3 = _fixture.CreateDbContext())
        {
            var shipment3 = await db3.Shipments.FirstAsync(s => s.Id == shipment3Result.ResultObject!.Id);
            shipment3.Status.ShouldBe(ShipmentStatus.Cancelled);

            var pw2 = await db3.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == wh2.Id);
            pw2.Stock.ShouldBe(10); // Preparing shipment allocation reversed (S07-01)
            pw2.ReservedStock.ShouldBe(3); // Customer 2's 3-unit reservation is completely intact!
        }
    }

    [Fact]
    public void ShippingAutoSelector_UnknownTransitDaysZero_DoesNotBeatNextDay()
    {
        var unknownTransit = new ShippingOptionInfo
        {
            ShippingOptionId = Guid.NewGuid(),
            Name = "Carrier Rate (Unknown Transit)",
            Cost = 10m,
            DaysFrom = 0,
            DaysTo = 0,
            IsNextDay = false
        };
        var nextDay = new ShippingOptionInfo
        {
            ShippingOptionId = Guid.NewGuid(),
            Name = "Next Day Express",
            Cost = 10m,
            DaysFrom = 0,
            DaysTo = 0,
            IsNextDay = true
        };
        var standard = new ShippingOptionInfo
        {
            ShippingOptionId = Guid.NewGuid(),
            Name = "Standard 3-5 Days",
            Cost = 10m,
            DaysFrom = 3,
            DaysTo = 5,
            IsNextDay = false
        };

        var group = new OrderGroup
        {
            GroupId = Guid.NewGuid(),
            GroupName = "Group",
            AvailableShippingOptions = [unknownTransit, standard, nextDay]
        };

        ShippingAutoSelector.SelectOptions([group], ShippingAutoSelectStrategy.Cheapest)[group.GroupId]
            .ShouldBe(nextDay.SelectionKey);
        ShippingAutoSelector.SelectOptions([group], ShippingAutoSelectStrategy.Fastest)[group.GroupId]
            .ShouldBe(nextDay.SelectionKey);
        ShippingAutoSelector.SelectOptions([group], ShippingAutoSelectStrategy.CheapestThenFastest)[group.GroupId]
            .ShouldBe(nextDay.SelectionKey);
    }

    [Fact]
    public async Task WarehouseService_TransferStockCreatesRootAssociation_AndAddProductsComputesPerProductRootPriority()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh1 = builder.CreateWarehouse("WH1", "GB");
        var wh2 = builder.CreateWarehouse("WH2", "US");
        builder.AddServiceRegion(wh1, "GB");
        builder.AddServiceRegion(wh2, "US");

        var root1 = builder.CreateProductRoot("Product 1", taxGroup);
        var prod1 = builder.CreateProduct("Product 1 - Default", root1, price: 10m);
        builder.AddWarehouseToProductRoot(root1, wh1, priorityOrder: 1);
        builder.CreateProductWarehouse(prod1, wh1, stock: 10);

        var root2 = builder.CreateProductRoot("Product 2", taxGroup);
        var prod2 = builder.CreateProduct("Product 2 - Default", root2, price: 20m);
        builder.AddWarehouseToProductRoot(root2, wh1, priorityOrder: 1);
        builder.CreateProductWarehouse(prod2, wh1, stock: 10);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Transfer stock for prod1 from WH1 to WH2 (which has no ProductRootWarehouse yet)
        var transferResult = await _warehouseService.TransferStock(new TransferStockParameters
        {
            ProductId = prod1.Id,
            FromWarehouseId = wh1.Id,
            ToWarehouseId = wh2.Id,
            Quantity = 4
        });
        transferResult.Success.ShouldBeTrue();

        // Verify ProductRootWarehouse was created automatically for (root1, wh2) with priority 2
        using (var db = _fixture.CreateDbContext())
        {
            var assoc = await db.ProductRootWarehouses
                .FirstOrDefaultAsync(prw => prw.ProductRootId == root1.Id && prw.WarehouseId == wh2.Id);
            assoc.ShouldNotBeNull();
            assoc!.PriorityOrder.ShouldBe(2);
        }

        // 2. AddProductsToWarehouseAsync for root2 at WH2 should compute priority per ProductRootId (= 2),
        // NOT increment across products in WH2 (= 3)!
        var addResult = await _warehouseService.AddProductsToWarehouseAsync(wh2.Id, [root2.Id]);
        addResult.Success.ShouldBeTrue();

        using (var db = _fixture.CreateDbContext())
        {
            var assoc2 = await db.ProductRootWarehouses
                .FirstOrDefaultAsync(prw => prw.ProductRootId == root2.Id && prw.WarehouseId == wh2.Id);
            assoc2.ShouldNotBeNull();
            assoc2!.PriorityOrder.ShouldBe(2);
        }
    }

    [Fact]
    public async Task FulfillmentMixedTrackedAndUntracked_AndUnrestrictedCountryAvailability_AreConsistent()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var whTrackedZero = builder.CreateWarehouse("Tracked Empty WH", "GB");
        builder.AddServiceRegion(whTrackedZero, "GB");

        var whUntracked = builder.CreateWarehouse("Untracked Unrestricted WH", "GB");
        // Intentionally NO ServiceRegions -> unrestricted (serves everywhere)

        var root = builder.CreateProductRoot("Mixed Stock Item", taxGroup);
        var product = builder.CreateProduct("Mixed Stock Item - Default", root, price: 40m);
        builder.AddWarehouseToProductRoot(root, whTrackedZero, priorityOrder: 1);
        builder.AddWarehouseToProductRoot(root, whUntracked, priorityOrder: 2);
        builder.CreateProductWarehouse(product, whTrackedZero, stock: 0, trackStock: true);
        builder.CreateProductWarehouse(product, whUntracked, stock: 0, trackStock: false);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Fulfillment options should be InStock (not OutOfStock) and selectable via whUntracked
        var fulfillment = await _shippingService.GetFulfillmentOptionsForProductAsync(product.Id, "GB");
        fulfillment.CanAddToOrder.ShouldBeTrue();
        fulfillment.HasAvailableStock.ShouldBeTrue();
        fulfillment.FulfillingWarehouse!.Id.ShouldBe(whUntracked.Id);
        fulfillment.AggregateStockStatus.ShouldBe(StockStatus.InStock);

        // ProductService.GetProductIdsByCountryAvailabilityAsync must include unrestricted warehouse under "*"
        var countryMap = await _productService.GetProductIdsByCountryAvailabilityAsync();
        countryMap.ShouldContainKey("*");
        countryMap["*"].ShouldContain(product.Id);
    }

    [Fact]
    public async Task GetEstimatedShippingAsync_PreservesPostalCodeAndHandlesBlockedAndDigitalBaskets()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);

        var wh = builder.CreateWarehouse("UK WH", "GB");
        builder.AddServiceRegion(wh, "GB");
        var opt = builder.CreateShippingOption("Standard", wh, fixedCost: 5m);
        opt.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                ShippingOptionId = opt.Id,
                CountryCode = "GB",
                Pattern = "HS",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Surcharge,
                Surcharge = 10m
            },
            new ShippingPostcodeRule
            {
                ShippingOptionId = opt.Id,
                CountryCode = "GB",
                Pattern = "ZE",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Block
            }
        ]);

        var physRoot = builder.CreateProductRoot("Physical Book", taxGroup);
        var physProduct = builder.CreateProduct("Physical Book - Hardcover", physRoot, price: 20m);
        builder.AddWarehouseToProductRoot(physRoot, wh, priorityOrder: 1);
        builder.CreateProductWarehouse(physProduct, wh, stock: 10);

        var digiRoot = builder.CreateProductRoot("E-Book", taxGroup);
        digiRoot.IsDigitalProduct = true;
        var digiProduct = builder.CreateProduct("E-Book - PDF", digiRoot, price: 10m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Physical basket with surcharge postcode HS1 2AA -> £5 + £10 = £15
        var surchargeBasket = _checkoutService.CreateBasket("GBP");
        surchargeBasket.ShippingAddress = CreateAddress("GB", "HS1 2AA");
        surchargeBasket.LineItems.Add(_checkoutService.CreateLineItem(physProduct, 1));
        var surchargeEstimate = await _checkoutService.GetEstimatedShippingAsync(new GetEstimatedShippingParameters
        {
            Basket = surchargeBasket,
            CountryCode = "GB"
        });
        surchargeEstimate.Success.ShouldBeTrue();
        surchargeEstimate.EstimatedShipping.ShouldBe(15m);

        // 2. Physical basket with blocked postcode ZE1 0AA -> fails instead of returning £0 free shipping
        var blockedBasket = _checkoutService.CreateBasket("GBP");
        blockedBasket.ShippingAddress = CreateAddress("GB", "ZE1 0AA");
        blockedBasket.LineItems.Add(_checkoutService.CreateLineItem(physProduct, 1));
        var blockedEstimate = await _checkoutService.GetEstimatedShippingAsync(new GetEstimatedShippingParameters
        {
            Basket = blockedBasket,
            CountryCode = "GB"
        });
        blockedEstimate.Success.ShouldBeFalse();

        // 3. Digital-only basket -> returns Ok(0m, 0)
        var digitalBasket = _checkoutService.CreateBasket("GBP");
        var digitalLine = _checkoutService.CreateLineItem(digiProduct, 1);
        digitalLine.ExtendedData["IsDigital"] = true;
        digitalBasket.LineItems.Add(digitalLine);
        var digitalEstimate = await _checkoutService.GetEstimatedShippingAsync(new GetEstimatedShippingParameters
        {
            Basket = digitalBasket,
            CountryCode = "GB"
        });
        digitalEstimate.Success.ShouldBeTrue();
        digitalEstimate.EstimatedShipping.ShouldBe(0m);
        digitalEstimate.GroupCount.ShouldBe(0);
    }

    private Address CreateAddress(string countryCode, string postalCode, string? regionCode = null)
    {
        return _addressFactory.CreateFromFormData(
            firstName: "Audit",
            lastName: "Tester",
            address1: "10 Test Road",
            address2: null,
            city: "Test City",
            postalCode: postalCode,
            countryCode: countryCode,
            regionCode: regionCode,
            phone: null,
            email: "audit@example.com");
    }
}
