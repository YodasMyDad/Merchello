using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

[Collection("Integration Tests")]
public class AuditBatchB15bMarketTaxAndUpsellTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB15bMarketTaxAndUpsellTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S03_04_PriceListPricesIncludeTaxFalse_OnGrossStoreWithoutMarket_AddsVatOnBasketAndInvoice()
    {
        _fixture.ResetDatabase();

        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var segmentService = _fixture.GetService<ICustomerSegmentService>();

        // Configure store as gross pricing (PricesIncludeTax = true), USD, no Market configured
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
        var originalCurrency = runtime.Merchello.StoreCurrencyCode;
        var originalPricesIncludeTax = runtime.Merchello.PricesIncludeTax;
        var originalShippingPricesIncludeTax = runtime.Merchello.ShippingPricesIncludeTax;
        var originalDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        try
        {
        runtime.Merchello.StoreCurrencyCode = "USD";
        runtime.Merchello.PricesIncludeTax = true;
        runtime.Merchello.ShippingPricesIncludeTax = false;
        runtime.Merchello.DefaultShippingCountry = "GB";

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Free Shipping", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("UK VAT", 20m);
        taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        var root = builder.CreateProductRoot("B2B Machine", taxGroup);
        var product = builder.CreateProduct("B2B Machine Std", root, 120m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        var customer = builder.CreateCustomer("b2b@example.com");
        await builder.SaveChangesAsync();

        var segment = (await segmentService.CreateAsync(new CreateSegmentParameters
        {
            Name = "B2B Trade",
            SegmentType = CustomerSegmentType.Manual
        })).ResultObject!;
        await segmentService.AddMembersAsync(new AddSegmentMembersParameters
        {
            SegmentId = segment.Id,
            CustomerIds = [customer.Id]
        });

        // B2B PriceList explicitly sets PricesIncludeTax = false (£100 net) with NO Market configured
        var priceList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "B2B Net PriceList",
            CurrencyCode = "USD",
            PricesIncludeTax = false,
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = segment.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(priceList.Id, [new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "USD", Price = 100m }]);

        var basket = checkoutService.CreateBasket("USD", "$");
        basket.CustomerId = customer.Id;
        basket.BillingAddress = new Address { Name = "B2B Buyer", Email = "b2b@example.com", AddressOne = "1 Trade St", TownCity = "London", PostalCode = "EC1A 1BB", CountryCode = "GB" };
        basket.ShippingAddress = new Address { Name = "B2B Buyer", Email = "b2b@example.com", AddressOne = "1 Trade St", TownCity = "London", PostalCode = "EC1A 1BB", CountryCode = "GB" };
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "GB");
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB", ShippingAmountOverride = 0m });

        // MarketId is null, yet PriceList.PricesIncludeTax == false MUST add 20% VAT ($100 + $20 = $120) instead of backing out VAT ($16.67, $100)!
        basket.MarketId.ShouldBeNull();
        basket.PricesIncludeTax.ShouldBeFalse();
        basket.Tax.ShouldBe(20m);
        basket.Total.ShouldBe(120m);

        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [warehouse.Id] = $"so:{shippingOption.Id}" }
        };
        var initResult = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = "b2b@example.com"
        });
        initResult.Success.ShouldBeTrue(string.Join("; ", initResult.Messages.Select(m => m.Message)));
        var initializedBasket = initResult.ResultObject!.Basket;
        var group = initResult.ResultObject!.GroupingResult.Groups.First();
        session.SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey };

        var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(initializedBasket, session);
        invoiceResult.Success.ShouldBeTrue();
        var invoice = invoiceResult.ResultObject!;
        invoice.PricesIncludeTax.ShouldBeFalse();
        invoice.Tax.ShouldBe(20m);
        invoice.Total.ShouldBe(120m);
        }
        finally
        {
            runtime.Merchello.StoreCurrencyCode = originalCurrency;
            runtime.Merchello.PricesIncludeTax = originalPricesIncludeTax;
            runtime.Merchello.ShippingPricesIncludeTax = originalShippingPricesIncludeTax;
            runtime.Merchello.DefaultShippingCountry = originalDefaultCountry;
        }
    }

    [Fact]
    public async Task S03_05_MarketShippingPricesIncludeTaxTrue_WhenStoreIsFalse_BacksOutShippingVat()
    {
        _fixture.ResetDatabase();

        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var marketService = _fixture.GetService<IMarketService>();

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
        var originalCurrency = runtime.Merchello.StoreCurrencyCode;
        var originalPricesIncludeTax = runtime.Merchello.PricesIncludeTax;
        var originalShippingPricesIncludeTax = runtime.Merchello.ShippingPricesIncludeTax;
        var originalDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        try
        {
        runtime.Merchello.StoreCurrencyCode = "USD";
        runtime.Merchello.PricesIncludeTax = false;
        runtime.Merchello.ShippingPricesIncludeTax = false;
        runtime.Merchello.DefaultShippingCountry = "GB";

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("UK VAT", 20m);
        taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        var root = builder.CreateProductRoot("Coat", taxGroup);
        var product = builder.CreateProduct("Coat M", root, 120m);
        await builder.SaveChangesAsync();

        var market = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "UK Gross Market",
            Alias = "uk-gross",
            CurrencyCode = "USD",
            CountryCodes = ["GB"],
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsActive = true
        })).ResultObject!;

        var basket = checkoutService.CreateBasket("USD", "$");
        basket.ShippingAddress = new Address { CountryCode = "GB" };
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        // Calculate with $12.00 gross shipping -> should back out $2.00 VAT (20% of $10 net) and NOT add $2.40 extra!
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 12m
        });

        basket.MarketId.ShouldBe(market.Id);
        basket.Shipping.ShouldBe(12m);
        // Product ($120 gross -> $100 net + $20 VAT) + Shipping ($12 gross -> $10 net + $2 VAT) = $132 total, $22 tax
        basket.Tax.ShouldBe(22m);
        basket.Total.ShouldBe(132m);
        }
        finally
        {
            runtime.Merchello.StoreCurrencyCode = originalCurrency;
            runtime.Merchello.PricesIncludeTax = originalPricesIncludeTax;
            runtime.Merchello.ShippingPricesIncludeTax = originalShippingPricesIncludeTax;
            runtime.Merchello.DefaultShippingCountry = originalDefaultCountry;
        }
    }

    [Fact]
    public async Task S04_01_PartialAddressCaptureBumpsDateUpdated_AndBasketMatchesInvoiceRejectsAddressAndDiscountDrift()
    {
        _fixture.ResetDatabase();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Widget", taxGroup);
        var product = builder.CreateProduct("Widget Std", root, 50m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        var customer = builder.CreateCustomer("old@example.com");
        await builder.SaveChangesAsync();

        var basket = checkoutService.CreateBasket("USD", "$");
        basket.BillingAddress = new Address { Name = "Alice", Email = "old@example.com", AddressOne = "1 Old Rd", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" };
        basket.ShippingAddress = new Address { Name = "Alice", Email = "old@example.com", AddressOne = "1 Old Rd", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" };
        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(product, 1), "GB");
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB", ShippingAmountOverride = 0m });
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(-5);
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var invoice = builder.CreateInvoice(customerEmail: "old@example.com", total: 50m, customer: customer);
        invoice.BasketId = basket.Id;
        invoice.SubTotal = 50m;
        invoice.Tax = 0m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.BillingAddress = new Address { Name = "Alice", Email = "old@example.com", AddressOne = "1 Old Rd", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" };
        invoice.ShippingAddress = new Address { Name = "Alice", Email = "old@example.com", AddressOne = "1 Old Rd", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" };
        invoice.DateCreated = DateTime.UtcNow.AddMinutes(-1);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        builder.CreateLineItem(order, product, quantity: 1, amount: 50m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Initially reusable
        (await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull();

        // Partial address capture editing email/street within same country MUST bump DateUpdated & invalidate reuse
        var saveResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "new@example.com",
            BillingAddress = new AddressDto { Name = "Alice", Email = "new@example.com", AddressOne = "99 New Rd", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB" },
            ShippingSameAsBilling = true,
            IsPartial = true
        });
        saveResult.Success.ShouldBeTrue();
        saveResult.ResultObject!.DateUpdated.ShouldBeGreaterThan(invoice.DateCreated);

        (await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldBeNull();

        // Even if DateUpdated were forced <= invoice.DateCreated, expanded BasketMatchesInvoice MUST still reject address drift!
        var trackedBasket = await _fixture.DbContext.Baskets.FindAsync(basket.Id);
        trackedBasket!.DateUpdated = invoice.DateCreated.AddSeconds(-10);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task S04_02_AutoAddUpsellHandler_ResolvesMarketFixedPriceListPricing()
    {
        _fixture.ResetDatabase();

        var upsellService = _fixture.GetService<IUpsellService>();
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("EU WH", "DE");
        builder.AddServiceRegion(warehouse, "DE");

        var triggerType = builder.CreateProductType("Electronics", "electronics");
        var triggerRoot = builder.CreateProductRoot("Laptop", productType: triggerType);
        var triggerProduct = builder.CreateProduct("Laptop Pro", triggerRoot, 999m);
        builder.AddWarehouseToProductRoot(triggerRoot, warehouse);
        builder.CreateProductWarehouse(triggerProduct, warehouse, stock: 50, trackStock: false);

        var recType = builder.CreateProductType("Protection", "protection");
        var recRoot = builder.CreateProductRoot("Package Protection", productType: recType);
        var recProduct = builder.CreateProduct("Standard Protection", recRoot, 12m);
        builder.AddWarehouseToProductRoot(recRoot, warehouse);
        builder.CreateProductWarehouse(recProduct, warehouse, stock: 50, trackStock: false);
        await builder.SaveChangesAsync();

        var marketDe = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Germany",
            Alias = "de",
            CurrencyCode = "EUR",
            CountryCodes = ["DE"],
            IsActive = true
        })).ResultObject!;

        var priceList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "DE Protection Prices",
            CurrencyCode = "EUR",
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = marketDe.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(priceList.Id, [new UpsertPriceListEntryDto
        {
            ProductId = recProduct.Id,
            CurrencyCode = "EUR",
            Price = 7.50m
        }]);

        var ruleResult = await upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = "Auto Protect",
            Heading = "Protection",
            AutoAddToBasket = true,
            SuppressIfInCart = true,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.ProductTypes,
                    TriggerIds = [triggerType.Id]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.ProductTypes,
                    RecommendationIds = [recType.Id]
                }
            ]
        });
        ruleResult.Success.ShouldBeTrue();
        await upsellService.ActivateAsync(ruleResult.ResultObject!.Id);

        var basket = checkoutService.CreateBasket("EUR", "€");
        basket.MarketId = marketDe.Id;
        basket.ShippingAddress = new Address { CountryCode = "DE" };
        basket.LineItems.Add(checkoutService.CreateLineItem(triggerProduct, 1));

        var handler = new AutoAddUpsellHandler(
            _fixture.GetService<IUpsellEngine>(),
            upsellService,
            _fixture.GetService<IUpsellContextBuilder>(),
            _fixture.GetService<ILineItemService>(),
            new LineItemFactory(_fixture.GetService<ICurrencyService>()),
            checkoutService,
            _fixture.GetService<ICheckoutSessionService>(),
            NullLogger<AutoAddUpsellHandler>.Instance,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICheckoutDiscountService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>());

        await handler.HandleAsync(new BasketItemAddedNotification(basket, basket.LineItems[0], triggerProduct, 1), CancellationToken.None);

        var autoAdded = basket.LineItems.SingleOrDefault(li => li.ProductId == recProduct.Id);
        autoAdded.ShouldNotBeNull();
        autoAdded.PresentmentUnitPriceOverride.ShouldBe(7.50m);
        autoAdded.PriceListId.ShouldBe(priceList.Id);
    }

    [Fact]
    public async Task S04_09_CloneRecoveredBasketForGuest_UsesDbStoreSettingsCurrencyFallback()
    {
        _fixture.ResetDatabase();

        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
        var originalCurrency = runtime.Merchello.StoreCurrencyCode;
        try
        {
            runtime.Merchello.StoreCurrencyCode = "EUR";

            var sourceBasket = new Basket
            {
                Id = Guid.NewGuid(),
                Currency = string.Empty,
                CurrencySymbol = string.Empty,
                LineItems = []
            };

            var cloned = await checkoutService.CloneRecoveredBasketForGuestAsync(sourceBasket);
            cloned.Currency.ShouldBe("EUR");
            cloned.CurrencySymbol.ShouldBe("€");
        }
        finally
        {
            runtime.Merchello.StoreCurrencyCode = originalCurrency;
        }
    }
}
