using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.BuiltIn;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

[Collection("Integration Tests")]
public class AuditBatchB09ShippingMetricsParityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB09ShippingMetricsParityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S08_05_GrossPricing_ShippingPriceTiers_BackOutVatAndHonorTaxExemptAcrossGroupingAndQuoting()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.HomeTaxCountryCode = "GB";
            runtime.Merchello.DefaultShippingCountry = "GB";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var checkoutService = _fixture.GetService<ICheckoutService>();
            var shippingService = _fixture.GetService<IShippingService>();
            var currencyService = _fixture.GetService<ICurrencyService>();
            var shippingCostResolver = _fixture.GetService<IShippingCostResolver>();
            var flatRateProvider = new FlatRateShippingProvider(
                Options.Create(runtime.Merchello),
                _fixture.GetService<IExchangeRateCache>(),
                currencyService,
                new PostcodeMatcher(),
                shippingCostResolver,
                storeSettings);
            var providerManagerMock = new Mock<IShippingProviderManager>();
            providerManagerMock
                .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RegisteredShippingProvider(
                        flatRateProvider,
                        new ShippingProviderConfiguration { ProviderKey = "flat-rate", IsEnabled = true })
                ]);
            var cacheServiceMock = new Mock<ICacheService>();
            cacheServiceMock
                .Setup(x => x.GetOrCreateAsync(
                    It.IsAny<string>(),
                    It.IsAny<Func<CancellationToken, Task<List<ShippingRateQuote>>>>(),
                    It.IsAny<TimeSpan?>(),
                    It.IsAny<IEnumerable<string>?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((string _, Func<CancellationToken, Task<List<ShippingRateQuote>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
            var shippingQuoteService = new ShippingQuoteService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                providerManagerMock.Object,
                shippingCostResolver,
                _fixture.GetService<IWarehouseProviderConfigService>(),
                cacheServiceMock.Object,
                Options.Create(runtime.Merchello),
                currencyService,
                NullLogger<ShippingQuoteService>.Instance,
                storeSettings,
                taxService: _fixture.GetService<ITaxService>());

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK VAT 20%", 20m);
            var warehouse = builder.CreateWarehouse("UK WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Gross Lamp", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product50 = builder.CreateProduct("Lamp 50", root, price: 50m);
            var product120 = builder.CreateProduct("Lamp 120", root, price: 120m);
            builder.CreateProductWarehouse(product50, warehouse, stock: 50);
            builder.CreateProductWarehouse(product120, warehouse, stock: 50);

            var exVatFreeOption = builder.CreateShippingOption("Free Over 50 Ex-VAT", warehouse, fixedCost: 9.99m);
            exVatFreeOption.SetPriceTiers([
                new ShippingPriceTier
                {
                    Id = Guid.NewGuid(),
                    ShippingOptionId = exVatFreeOption.Id,
                    CountryCode = "GB",
                    MinOrderTotal = 50m,
                    RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                    Rate = 0m,
                    IncludeTaxInThreshold = false
                }
            ]);

            var incVatFreeOption = builder.CreateShippingOption("Free Over 50 Inc-VAT", warehouse, fixedCost: 9.99m);
            incVatFreeOption.SetPriceTiers([
                new ShippingPriceTier
                {
                    Id = Guid.NewGuid(),
                    ShippingOptionId = incVatFreeOption.Id,
                    CountryCode = "GB",
                    MinOrderTotal = 50m,
                    RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                    Rate = 0m,
                    IncludeTaxInThreshold = true
                }
            ]);

            var percentOption = builder.CreateShippingOption("10% of Net Subtotal", warehouse, fixedCost: 9.99m);
            percentOption.SetPriceTiers([
                new ShippingPriceTier
                {
                    Id = Guid.NewGuid(),
                    ShippingOptionId = percentOption.Id,
                    CountryCode = "GB",
                    MinOrderTotal = 0m,
                    RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal,
                    Rate = 10m,
                    IncludeTaxInThreshold = false
                }
            ]);

            var exemptCustomer = builder.CreateCustomer("b2b-tiers@example.co.uk", "B2B", "Exempt");
            exemptCustomer.TaxExempt = true;
            exemptCustomer.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();

            var gbAddress = new Address { CountryCode = "GB", PostalCode = "SW1A 1AA" };

            // 1. £50 gross item (£41.67 net + £8.33 VAT): must NOT qualify for £50 ex-VAT tier, MUST qualify for £50 inc-VAT tier.
            var basket50 = checkoutService.CreateBasket("GBP", "£");
            basket50.PricesIncludeTax = true;
            basket50.ShippingAddress = gbAddress;
            await checkoutService.AddToBasketAsync(basket50, checkoutService.CreateLineItem(product50, 1), "GB");

            var options50 = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basket50,
                ShippingAddress = gbAddress
            });
            var group50 = options50.WarehouseGroups.ShouldHaveSingleItem();
            group50.AvailableShippingOptions.Single(o => o.ShippingOptionId == exVatFreeOption.Id).Cost.ShouldBe(9.99m);
            group50.AvailableShippingOptions.Single(o => o.ShippingOptionId == incVatFreeOption.Id).Cost.ShouldBe(0m);
            group50.AvailableShippingOptions.Single(o => o.ShippingOptionId == percentOption.Id).Cost.ShouldBe(4.17m);

            // 2. £120 gross item (£100 net + £20 VAT): 10% PercentageOfSubtotal MUST be £10.00 (not £12.00) in both grouping & quoting.
            var basket120 = checkoutService.CreateBasket("GBP", "£");
            basket120.PricesIncludeTax = true;
            basket120.ShippingAddress = gbAddress;
            await checkoutService.AddToBasketAsync(basket120, checkoutService.CreateLineItem(product120, 1), "GB");

            var options120 = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basket120,
                ShippingAddress = gbAddress
            });
            options120.WarehouseGroups.ShouldHaveSingleItem()
                .AvailableShippingOptions.Single(o => o.ShippingOptionId == percentOption.Id).Cost.ShouldBe(10.00m);

            var quotes120 = await shippingQuoteService.GetQuotesAsync(basket120, "GB");
            var flatQuote120 = quotes120.Single(q => q.ProviderKey == "flat-rate");
            flatQuote120.ServiceLevels.Single(s => s.ServiceCode == $"flat-{percentOption.Id}").TotalCost.ShouldBe(10.00m);

            // 3. B2B TaxExempt buyer with £50 gross item (£41.67 stripped net, £0 tax): does NOT qualify for £50 even with IncludeTaxInThreshold=true.
            var basketExempt = checkoutService.CreateBasket("GBP", "£");
            basketExempt.CustomerId = exemptCustomer.Id;
            basketExempt.PricesIncludeTax = true;
            basketExempt.ShippingAddress = gbAddress;
            await checkoutService.AddToBasketAsync(basketExempt, checkoutService.CreateLineItem(product50, 1), "GB");
            basketExempt.IsTaxExempt.ShouldBeTrue();

            var optionsExempt = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basketExempt,
                ShippingAddress = gbAddress
            });
            var groupExempt = optionsExempt.WarehouseGroups.ShouldHaveSingleItem();
            groupExempt.AvailableShippingOptions.Single(o => o.ShippingOptionId == exVatFreeOption.Id).Cost.ShouldBe(9.99m);
            groupExempt.AvailableShippingOptions.Single(o => o.ShippingOptionId == incVatFreeOption.Id).Cost.ShouldBe(9.99m);
            groupExempt.AvailableShippingOptions.Single(o => o.ShippingOptionId == percentOption.Id).Cost.ShouldBe(4.17m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
        }
    }

    [Fact]
    public async Task S08_06_LinkedAddonAndTaxExemptUpperBoundedPriceTier_SucceedAtInvoiceCreation()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = false;
            runtime.Merchello.StoreCurrencyCode = "USD";

            var checkoutService = _fixture.GetService<ICheckoutService>();
            var shippingService = _fixture.GetService<IShippingService>();
            var invoiceService = _fixture.GetService<IInvoiceService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("US Tax 20%", 20m);
            var warehouse = builder.CreateWarehouse("US WH", "US");
            builder.AddServiceRegion(warehouse, "US");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Custom Kit", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("Base Kit", root, price: 45m);
            builder.CreateProductWarehouse(product, warehouse, stock: 50);

            // Option A: ONLY available at $50+ (FixedCost = null, no ShippingCosts) — requires linked add-on to qualify!
            var addonQualifyingOption = builder.CreateShippingOption("Free Priority $50+", warehouse, fixedCost: 0m);
            addonQualifyingOption.FixedCost = null;
            addonQualifyingOption.SetPriceTiers([
                new ShippingPriceTier
                {
                    Id = Guid.NewGuid(),
                    ShippingOptionId = addonQualifyingOption.Id,
                    CountryCode = "US",
                    MinOrderTotal = 50m,
                    RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                    Rate = 0m,
                    IncludeTaxInThreshold = false
                }
            ]);

            // Option B: Upper-bounded [$0, $50) with IncludeTaxInThreshold = true (FixedCost = null) — requires TaxExempt to stay below $50!
            var upperBoundedOption = builder.CreateShippingOption("Small Order Under $50 Inc-Tax", warehouse, fixedCost: 0m);
            upperBoundedOption.FixedCost = null;
            upperBoundedOption.SetPriceTiers([
                new ShippingPriceTier
                {
                    Id = Guid.NewGuid(),
                    ShippingOptionId = upperBoundedOption.Id,
                    CountryCode = "US",
                    MinOrderTotal = 0m,
                    MaxOrderTotal = 50m,
                    RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                    Rate = 5m,
                    IncludeTaxInThreshold = true
                }
            ]);

            var exemptCustomer = builder.CreateCustomer("us-exempt-tier@example.com", "Exempt", "Buyer");
            exemptCustomer.TaxExempt = true;
            exemptCustomer.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();

            static Address CreateUsAddress(string email) => new()
            {
                Name = "Buyer",
                Email = email,
                AddressOne = "100 Main St",
                TownCity = "Austin",
                CountyState = new CountyState { RegionCode = "TX" },
                PostalCode = "78701",
                Country = "United States",
                CountryCode = "US"
            };

            // Scenario A: $45 product + $10 linked add-on ($55 >= $50) must succeed in InvoiceService.CreateOrderFromBasketAsync.
            var basketA = checkoutService.CreateBasket("USD", "$");
            var productLineA = checkoutService.CreateLineItem(product, 1);
            await checkoutService.AddToBasketAsync(basketA, productLineA, "US");
            var addonLineA = new LineItem
            {
                Id = Guid.NewGuid(),
                Name = "Gift Box Add-on",
                Sku = "ADDON-BOX",
                LineItemType = LineItemType.Addon,
                DependantLineItemSku = productLineA.Sku,
                Quantity = 2,
                Amount = 5m,
                IsTaxable = true,
                TaxRate = 20m,
                ExtendedData = new Dictionary<string, object>
                {
                    [Constants.ExtendedDataKeys.ParentLineItemId] = productLineA.Id.ToString(),
                    [Constants.ExtendedDataKeys.WeightKg] = 0.5m
                }
            };
            basketA.LineItems.Add(addonLineA);
            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basketA,
                CountryCode = "US"
            });

            var usAddressA = CreateUsAddress("addon-buyer@example.com");
            var optionsA = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basketA,
                ShippingAddress = usAddressA
            });
            var groupA = optionsA.WarehouseGroups.ShouldHaveSingleItem();
            var matchedA = groupA.AvailableShippingOptions.Single(o => o.ShippingOptionId == addonQualifyingOption.Id);
            matchedA.Cost.ShouldBe(0m);

            var sessionA = new CheckoutSession
            {
                BasketId = basketA.Id,
                BillingAddress = CreateUsAddress("addon-buyer@example.com"),
                ShippingAddress = CreateUsAddress("addon-buyer@example.com"),
                ShippingSameAsBilling = true,
                SelectedShippingOptions = new Dictionary<Guid, string>
                {
                    [groupA.GroupId] = SelectionKeyExtensions.ForShippingOption(addonQualifyingOption.Id)
                }
            };
            var invoiceResultA = await invoiceService.CreateOrderFromBasketAsync(basketA, sessionA);
            invoiceResultA.Success.ShouldBeTrue(string.Join("; ", invoiceResultA.Messages.Select(m => m.Message)));
            invoiceResultA.ResultObject!.Orders!.Sum(o => o.ShippingCost).ShouldBe(0m);

            // Scenario B: TaxExempt buyer with $45 product (20% tax rate -> $0 tax -> $45 < $50) must succeed on upper-bounded tier.
            var basketB = checkoutService.CreateBasket("USD", "$");
            basketB.CustomerId = exemptCustomer.Id;
            await checkoutService.AddToBasketAsync(basketB, checkoutService.CreateLineItem(product, 1), "US");

            var usAddressB = CreateUsAddress(exemptCustomer.Email);
            var optionsB = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basketB,
                ShippingAddress = usAddressB
            });
            var groupB = optionsB.WarehouseGroups.ShouldHaveSingleItem();
            var matchedB = groupB.AvailableShippingOptions.Single(o => o.ShippingOptionId == upperBoundedOption.Id);
            matchedB.Cost.ShouldBe(5m);

            var sessionB = new CheckoutSession
            {
                BasketId = basketB.Id,
                BillingAddress = CreateUsAddress(exemptCustomer.Email),
                ShippingAddress = CreateUsAddress(exemptCustomer.Email),
                ShippingSameAsBilling = true,
                SelectedShippingOptions = new Dictionary<Guid, string>
                {
                    [groupB.GroupId] = SelectionKeyExtensions.ForShippingOption(upperBoundedOption.Id)
                }
            };
            var invoiceResultB = await invoiceService.CreateOrderFromBasketAsync(basketB, sessionB);
            invoiceResultB.Success.ShouldBeTrue(string.Join("; ", invoiceResultB.Messages.Select(m => m.Message)));
            invoiceResultB.ResultObject!.Orders!.Sum(o => o.ShippingCost).ShouldBe(5m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
        }
    }
}
