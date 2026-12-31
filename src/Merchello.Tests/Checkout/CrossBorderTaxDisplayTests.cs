using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A shop in the United Kingdom (20% and 5% VAT) with prices that include VAT, and a shopper in Hungary (27% and 0%).
/// With cross-border dynamic VAT on, the catalogue, the cart, the checkout, the confirmation page and the reports all
/// hold the price with Hungarian VAT.
/// </summary>
[Collection("Integration Tests")]
public class CrossBorderTaxDisplayTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    // 180.00 with 20% and 105.00 with 5%
    private const decimal StandardPriceInHungary = 190.50m;
    private const decimal ReducedPriceInHungary = 100m;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CartAndCheckout_ShowThePricesOfTheCatalogue(bool displayPricesIncTax)
    {
        using var store = await CreateStoreAsync(isEnabled: true);
        var basket = await FillBasketAsync(store);
        var context = CreateContext(displayPricesIncTax, isEnabled: true);

        var checkout = new CheckoutDtoMapper(
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>()).MapBasketToDto(basket, context);
        checkout.DisplayTotal.ShouldBe(481m);
        checkout.TaxInclusiveDisplaySubTotal.ShouldBe(481m);
        checkout.LineItems.Single(li => li.Sku == store.ListProduct.Sku).DisplayUnitPrice.ShouldBe(StandardPriceInHungary);
        checkout.LineItems.Single(li => li.Sku == store.StoreProduct.Sku).DisplayUnitPrice.ShouldBe(ReducedPriceInHungary);
        checkout.LineItems.Sum(li => li.DisplayLineTotal).ShouldBe(481m);

        var cart = new StorefrontDtoMapper(
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<ICurrencyConversionService>(),
            fixture.GetService<IOptions<MerchelloSettings>>()).MapBasket(basket, context, "£");
        cart.DisplayTotal.ShouldBe(481m);
        cart.Items.Sum(li => li.DisplayLineTotal).ShouldBe(481m);

        // Shoppers never see how a line is stored.
        JsonSerializer.Serialize(checkout).ShouldNotContain(Constants.ExtendedDataKeys.ReplacedHomeTaxRate, Case.Insensitive);
        JsonSerializer.Serialize(cart).ShouldNotContain(Constants.ExtendedDataKeys.ReplacedHomeTaxRate, Case.Insensitive);
    }

    [Theory]
    [InlineData(true, true, 190.50, 100)]
    [InlineData(true, false, 150, 100)]
    [InlineData(false, true, 180, 105)]
    public async Task ProductPage_ShowsThePriceOfTheCart(bool isEnabled, bool displayPricesIncTax, decimal expectedStandard, decimal expectedReduced)
    {
        using var store = await CreateStoreAsync(isEnabled);
        var context = CreateContext(displayPricesIncTax, isEnabled);

        (await GetPriceAsync(store.ListProduct)).ShouldBe(expectedStandard);
        (await GetPriceAsync(store.StoreProduct)).ShouldBe(expectedReduced);

        async Task<decimal> GetPriceAsync(Product product)
        {
            await using var db = fixture.CreateDbContext();
            var loaded = await db.Products.Include(p => p.ProductRoot).SingleAsync(p => p.Id == product.Id);
            return (await loaded.GetDisplayPriceAsync(context, fixture.GetService<ITaxService>(), fixture.GetService<ICurrencyService>())).Amount;
        }
    }

    [Theory]
    [InlineData(true, TaxCalculationSource.Destination, 190.50)]
    [InlineData(false, TaxCalculationSource.Destination, 180)]
    [InlineData(true, TaxCalculationSource.Origin, 180)]
    public async Task CatalogueApi_ShowsThePriceOfTheCart(bool isEnabled, TaxCalculationSource source, decimal expected)
    {
        using var store = await CreateStoreAsync(isEnabled);
        var settings = Mock.Of<IMerchelloStoreSettingsService>(x =>
            x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    PricesIncludeTax = true,
                    DisplayPricesIncTax = true,
                    EnableCrossBorderDynamicVat = isEnabled,
                    TaxCalculationSource = source,
                    HomeTaxCountryCode = "GB",
                    DefaultShippingCountry = "GB"
                }
            }));
        var catalogue = new StorefrontCatalogService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            fixture.GetService<IProductSearchService>(),
            fixture.GetService<ICurrencyService>(),
            new SlugHelper(),
            storeSettingsService: settings,
            taxService: fixture.GetService<ITaxService>(),
            exchangeRateCache: Mock.Of<IExchangeRateCache>());

        var product = await catalogue.GetProductAsync(store.ListProduct.ProductRootId.ToString(), countryCode: "HU");

        product.ShouldNotBeNull();
        product.Variants.Single().Price.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, 481)]
    [InlineData(MixedTaxBasisStore.PercentageCode, 432.90)]
    public async Task ConfirmationAndReports_ShowWhatWasCharged(string? code, decimal expectedTotal)
    {
        using var store = await CreateStoreAsync(isEnabled: true);
        var basket = await FillBasketAsync(store, code);
        basket.Total.ShouldBe(expectedTotal);
        var invoice = await store.CheckOutAsync(basket);

        invoice.Total.ShouldBe(expectedTotal);
        var confirmation = await fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(invoice.Id);
        confirmation.ShouldNotBeNull();
        confirmation.Total.ShouldBe(expectedTotal);
        confirmation.SubTotal.ShouldBe(481m);
        confirmation.LineItems.Where(li => li.ProductId.HasValue).Sum(li => li.LineTotal).ShouldBe(481m);
        confirmation.LineItems.Sum(li => li.LineTotal).ShouldBe(expectedTotal);

        var (start, end) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        var tax = await fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(
            new TaxLiabilityReportParameters { StartDate = start, EndDate = end });
        var netStandard = code == null ? 300m : 270m;
        var netReduced = code == null ? 100m : 90m;
        tax.TotalTaxCollected.ShouldBe(invoice.Tax);
        tax.TotalNetSales.ShouldBe(netStandard + netReduced);
        var standard = tax.Items.Single(r => r.TaxRate == 27m);
        (standard.NetSales, standard.TaxCollected).ShouldBe((netStandard, netStandard * 0.27m));
    }

    [Fact]
    public async Task SettingOff_KeepsTheShopPrice()
    {
        using var store = await CreateStoreAsync(isEnabled: false);
        var basket = await FillBasketAsync(store);
        basket.Total.ShouldBe(465m);
        basket.LineItems.ShouldAllBe(li => !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.ReplacedHomeTaxRate));

        var checkout = new CheckoutDtoMapper(
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>()).MapBasketToDto(basket, CreateContext(true, isEnabled: false));

        checkout.DisplayTotal.ShouldBe(465m);
        checkout.LineItems.Single(li => li.Sku == store.ListProduct.Sku).DisplayUnitPrice.ShouldBe(180m);
    }

    [Fact]
    public async Task ShopperMovesHome_ShowsTheShopPriceAgain()
    {
        using var store = await CreateStoreAsync(isEnabled: true);
        var basket = await FillBasketAsync(store);
        basket.LineItems.ShouldAllBe(li => li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.ReplacedHomeTaxRate));

        basket.ShippingAddress = MixedTaxBasisStore.CreateAddress("visitor@example.com");
        await store.CalculateAsync(basket);

        basket.Total.ShouldBe(465m);
        basket.LineItems.ShouldAllBe(li => !li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.ReplacedHomeTaxRate));
    }

    private async Task<EnabledStore> CreateStoreAsync(bool isEnabled)
    {
        var store = await MixedTaxBasisStore.CreateAsync(
            fixture,
            "GBP",
            storePricesIncludeTax: true,
            listPricesIncludeTax: null,
            listPrice: 120m,
            storePrice: 105m);
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        settings.EnableCrossBorderDynamicVat = isEnabled;

        await using var db = fixture.CreateDbContext();
        foreach (var (product, home, hungary) in new[] { (store.ListProduct, 20m, 27m), (store.StoreProduct, 5m, 0m) })
        {
            var taxGroupId = await db.Products.Where(p => p.Id == product.Id).Select(p => p.ProductRoot.TaxGroupId).SingleAsync();
            db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroupId, CountryCode = "GB", TaxPercentage = home });
            db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroupId, CountryCode = "HU", TaxPercentage = hungary });
        }

        var warehouse = await db.Warehouses.SingleAsync(w => w.Id == store.Warehouse.Id);
        warehouse.SetServiceRegions([.. warehouse.ServiceRegions, new WarehouseServiceRegion { CountryCode = "HU" }]);
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return new EnabledStore(store, settings);
    }

    /// <summary>Two products at 180.00 and one at 105.00, for a shopper without the trade price.</summary>
    private async Task<Basket> FillBasketAsync(EnabledStore store, string? code = null)
    {
        var builder = fixture.CreateDataBuilder();
        var visitor = builder.CreateCustomer("visitor@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var basket = await store.Inner.FillBasketAsync(visitor, 2, 1, code);
        basket.ShippingAddress = CreateHungarianAddress();
        await fixture.GetService<ICheckoutService>().CalculateBasketAsync(
            new CalculateBasketParameters { Basket = basket, CountryCode = "HU", ShippingAmountOverride = 0m });
        return basket;
    }

    private static Address CreateHungarianAddress()
    {
        var address = MixedTaxBasisStore.CreateAddress("visitor@example.com");
        address.TownCity = "Budapest";
        address.PostalCode = "1011";
        address.Country = "Hungary";
        address.CountryCode = "HU";
        return address;
    }

    private static StorefrontDisplayContext CreateContext(bool displayPricesIncTax, bool isEnabled) =>
        new("GBP", "£", 2, 1m, "GBP", displayPricesIncTax, "HU", null, true, 20m, ShippingTaxMode.FixedRate, true)
        {
            CrossBorderHomeTaxCountryCode = isEnabled ? "GB" : null
        };

    private sealed class EnabledStore(MixedTaxBasisStore inner, MerchelloSettings settings) : IDisposable
    {
        public MixedTaxBasisStore Inner => inner;
        public Product ListProduct => inner.ListProduct;
        public Product StoreProduct => inner.StoreProduct;
        public Task<Invoice> CheckOutAsync(Basket basket) => inner.CheckOutAsync(basket);
        public Task CalculateAsync(Basket basket) => inner.CalculateAsync(basket);

        public void Dispose()
        {
            settings.EnableCrossBorderDynamicVat = false;
            inner.Dispose();
        }
    }
}
