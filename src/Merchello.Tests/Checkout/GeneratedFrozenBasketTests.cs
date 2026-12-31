using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Random shops and random shoppers who add products, change quantities and change country. As long as the shop changes no
/// price, a basket with frozen prices must stay equal to one without, and both cost what the product page says.
/// </summary>
[Collection("Integration Tests")]
public class GeneratedFrozenBasketTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int ShopsPerSeed = 6;
    private static readonly (string Country, string Currency, decimal Rate, decimal TaxRate)[] Places =
        [("GB", "GBP", 1m, 20m), ("DE", "EUR", 1.17m, 19m), ("FR", "EUR", 1.17m, 20m), ("JP", "JPY", 191.37m, 10m), ("US", "USD", 1.31m, 0m)];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task FrozenBasket_CostsTheSameAsAnUnfrozenOne(int seed)
    {
        var random = new Random(seed);
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.FreezeBasketPrices, settings.HomeTaxCountryCode, settings.DefaultShippingCountry);
        try
        {
            for (var i = 0; i < ShopsPerSeed; i++)
            {
                (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = ("GBP", random.Next(2) == 0, "GB", "GB");
                await RunShopAsync(random, settings, $"seed {seed} shop {i} gross={settings.PricesIncludeTax}");
            }
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.FreezeBasketPrices, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = previous!;
        }
    }

    private async Task RunShopAsync(Random random, MerchelloSettings settings, string name)
    {
        var shop = await CreateShopAsync(random);
        var isExempt = random.Next(4) == 0;
        name += $" exempt={isExempt}";
        var checkout = fixture.GetService<ICheckoutService>();
        var place = Places[random.Next(Places.Length)];
        var frozen = checkout.CreateBasket(place.Currency);
        var live = checkout.CreateBasket(place.Currency);

        async Task ForBothAsync(Func<Basket, Task> action)
        {
            settings.FreezeBasketPrices = true;
            await action(frozen);
            settings.FreezeBasketPrices = false;
            await action(live);
        }

        async Task ChangeCountryAsync()
        {
            await ForBothAsync(async basket =>
            {
                basket.CustomerId = isExempt ? shop.ExemptBuyer.Id : shop.Buyer.Id;
                await checkout.RefreshBasketMarketPricingAsync(basket, place.Country, place.Currency);
                basket.ShippingAddress = CreateAddress(place.Country);
                basket.BillingAddress = CreateAddress(place.Country);
            });
            name += $" | {place.Country}";
        }

        await ChangeCountryAsync();
        for (var step = 0; step < 6; step++)
        {
            if (step > 1 && random.Next(3) == 0)
            {
                place = Places[random.Next(Places.Length)];
                await ChangeCountryAsync();
            }

            var product = shop.Products[random.Next(shop.Products.Count)];
            var quantity = random.Next(1, 7);
            name += $" | {quantity} x {product.Name}";
            await ForBothAsync(basket => checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, quantity), place.Country));
            await ForBothAsync(basket => checkout.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket, CountryCode = place.Country, ShippingAmountOverride = 0m
            }));

            frozen.Errors.ShouldBeEmpty(name);
            Describe(frozen).ShouldBe(Describe(live), name);
            (frozen.SubTotal, frozen.Tax, frozen.Total).ShouldBe((live.SubTotal, live.Tax, live.Total), name);
        }

        await ShouldCostWhatThePageSaysAsync(shop, frozen, place, name);

        await ForBothAsync(async basket =>
        {
            var line = basket.LineItems[0];
            line.FrozenUnitPrice.HasValue.ShouldBe(settings.FreezeBasketPrices, name);
        });
        var frozenInvoice = await OrderAsync(shop, frozen);
        var liveInvoice = await OrderAsync(shop, live);
        (frozenInvoice.SubTotal, frozenInvoice.Tax, frozenInvoice.Total).ShouldBe((liveInvoice.SubTotal, liveInvoice.Tax, liveInvoice.Total), name);
        var (display, currencies) = GetDisplay(place, frozen.PricesIncludeTax);
        var shownTotal = frozen.GetDisplayAmounts(display, currencies).Total;
        // Tax is converted from the store currency, so there the total can be a little off
        var tolerance = isExempt == frozen.PricesIncludeTax
            ? frozen.LineItems.Sum(li => li.Quantity) * Math.Max(0.01m, 0.01m * place.Rate)
            : 0m;
        shownTotal.ShouldBe(frozenInvoice.Total, tolerance, $"{name} shown total");
        foreach (var charged in frozenInvoice.Orders!.SelectMany(o => o.LineItems!).Where(li => li.LineItemType == LineItemType.Product))
        {
            var line = frozen.LineItems.Single(li => li.ProductId == charged.ProductId);
            if (line.PresentmentUnitPriceOverride is { } listPrice)
            {
                charged.Amount.ShouldBe(listPrice, name); // a list price is charged exactly
            }
        }
    }

    private async Task ShouldCostWhatThePageSaysAsync(
        Shop shop, Basket basket, (string Country, string Currency, decimal Rate, decimal TaxRate) place, string name)
    {
        var (display, currencies) = GetDisplay(place, basket.PricesIncludeTax);
        // The converter of the fixture does not round
        var prices = ActivatorUtilities.CreateInstance<PriceResolutionService>(fixture.ServiceProvider, new CurrencyConversionService(currencies));
        foreach (var line in basket.LineItems.Where(li => li.Quantity < 5))
        {
            var product = shop.Products.Single(p => p.Id == line.ProductId);
            var page = await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
                product,
                display with { CatalogPricesIncludeTax = shop.IsGross },
                fixture.GetService<ITaxService>(),
                currencies,
                prices);
            line.GetDisplayLineItemUnitPrice(display, currencies).ShouldBe(page.Amount, $"{name} page {product.Name}");
        }
    }

    private (StorefrontDisplayContext, ICurrencyService) GetDisplay(
        (string Country, string Currency, decimal Rate, decimal TaxRate) place, bool pricesIncludeTax)
    {
        var currencies = fixture.GetService<ICurrencyService>();
        return (new StorefrontDisplayContext(
            place.Currency, place.Currency, currencies.GetDecimalPlaces(place.Currency), place.Rate, "GBP", true, place.Country, null)
        {
            CatalogPricesIncludeTax = pricesIncludeTax
        }, currencies);
    }

    private static List<string> Describe(Basket basket) => basket.LineItems
        .Select(li => $"{li.Name} {li.Quantity} x {li.Amount} list {li.PresentmentUnitPriceOverride} {li.PriceListId} tax {li.TaxRate} gross {li.ExtendedData.GetValueOrDefault("LinePricesIncludeTax")}")
        .ToList();

    private async Task<Invoice> OrderAsync(Shop shop, Basket basket)
    {
        await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        fixture.DbContext.ChangeTracker.Clear();
        var created = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [shop.Warehouse.Id] = $"so:{shop.Delivery.Id}" }
        }, suppressNotifications: true);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
        return created.ResultObject!;
    }

    private async Task<Shop> CreateShopAsync(Random random)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.MockHttpContext.ClearSession();
        foreach (var (_, currency, rate, _) in Places.Where(p => p.Currency != "GBP"))
        {
            fixture.SetExchangeRate("GBP", currency, rate);
            fixture.SetExchangeRate(currency, "GBP", 1m / rate);
        }

        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(0m));
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var tax = builder.CreateTaxGroup("VAT", 0m);
        foreach (var place in Places)
        {
            builder.AddServiceRegion(warehouse, place.Country);
            tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = place.Country, TaxPercentage = place.TaxRate });
        }

        var delivery = builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        List<Product> products = [];
        for (var i = 0; i < 4; i++)
        {
            var root = builder.CreateProductRoot($"P{i}", tax);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct($"P{i}", root, random.Next(100, 30000) / 100m);
            product.Sku = $"P{i}";
            builder.CreateProductWarehouse(product, warehouse, stock: 100000);
            products.Add(product);
        }

        var buyer = builder.CreateCustomer("a@example.com");
        var exempt = builder.CreateCustomer("exempt@example.com");
        exempt.TaxExempt = true;
        exempt.MemberKey = Guid.NewGuid();
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        foreach (var place in Places.Where(_ => random.Next(3) > 0))
        {
            var market = await fixture.GetService<IMarketService>().CreateMarketAsync(new CreateMarketDto
            {
                Name = place.Country, Alias = place.Country.ToLowerInvariant(), CurrencyCode = place.Currency, CountryCodes = [place.Country], IsActive = true,
                PercentageAdjustment = random.Next(3) == 0 ? 7.5m : 0m,
                RoundingRule = random.Next(3) == 0 ? MarketRoundingRule.NearestWhole : MarketRoundingRule.None,
                PricesIncludeTax = random.Next(3) switch { 0 => true, 1 => false, _ => null }
            });
            market.Success.ShouldBeTrue();
            var lists = fixture.GetService<IPriceListService>();
            var list = await lists.CreatePriceListAsync(new CreatePriceListDto
            {
                Name = place.Country, Alias = place.Country.ToLowerInvariant(), CurrencyCode = place.Currency, IsActive = true,
                PricesIncludeTax = random.Next(3) switch { 0 => true, 1 => false, _ => null },
                Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = market.ResultObject!.Id }]
            });
            list.Success.ShouldBeTrue();
            List<UpsertPriceListEntryDto> entries = [];
            foreach (var product in products.Where(_ => random.Next(2) == 0))
            {
                var price = place.Currency == "JPY" ? random.Next(200, 40000) : random.Next(200, 40000) / 100m;
                entries.Add(new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = place.Currency, Price = price, MinQuantity = 1 });
                var cheaper = place.Currency == "JPY" ? Math.Floor(price * 0.8m) : Math.Round(price * 0.8m, 2);
                entries.Add(new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = place.Currency, Price = cheaper, MinQuantity = 5 });
            }

            if (entries.Count > 0)
            {
                (await lists.UpsertEntriesAsync(list.ResultObject!.Id, entries)).Success.ShouldBeTrue();
            }
        }

        return new Shop(products, buyer, exempt, warehouse, delivery, settings.PricesIncludeTax);
    }

    private static Address CreateAddress(string country) => new()
    {
        Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Town", PostalCode = "10115", Country = country, CountryCode = country
    };

    private sealed record Shop(List<Product> Products, Customer Buyer, Customer ExemptBuyer, Warehouse Warehouse, ShippingOption Delivery, bool IsGross);
}
