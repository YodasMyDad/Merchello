using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Models;
using Merchello.Tests.Checkout;
using Merchello.Tests.Tax.Services;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax;

/// <summary>
/// Orders that hold prices with and without tax, sent to a tax provider. The tax it returns is the tax on the invoice,
/// a price that includes tax stays what the shopper saw, and providers that take only one kind get every line without tax.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisProviderTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, false)]
    public async Task ReturnedTax_IsTheTaxCharged(bool supportsMixed, bool storePricesIncludeTax, bool hasDiscount, bool providerHasOtherRate)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax: !storePricesIncludeTax, listPrice: 119.99m, storePrice: 33.33m);
        var listRate = providerHasOtherRate ? 21m : 20m;
        var provider = UseProvider(store, supportsMixed, listRate);

        var basket = await store.FillBasketAsync(store.Buyer, 3, 7, hasDiscount ? MixedTaxBasisStore.PercentageCode : null);
        basket.Tax.ShouldBe(provider.LastResult!.TotalTax);
        var invoice = await store.CheckOutAsync(basket);

        invoice.Tax.ShouldBe(provider.LastResult!.TotalTax);
        invoice.Total.ShouldBe(basket.Total);

        // Lines in their own terms, plus the provider's tax on those without it.
        var request = provider.Requests[^1];
        var netLine = storePricesIncludeTax ? store.ListProduct.Sku : store.StoreProduct.Sku;
        var grossLine = storePricesIncludeTax ? store.StoreProduct.Sku : store.ListProduct.Sku;
        var netAmount = request.LineItems.Where(li => li.Sku == netLine).Sum(li => li.Amount * li.Quantity);
        var netTax = provider.LastResult.LineResults.Single(r => r.Sku == netLine).TaxAmount;
        var grossAmount = request.LineItems.Where(li => li.Sku == grossLine).Sum(li => li.Amount * li.Quantity);
        var grossTax = supportsMixed ? 0m : provider.LastResult.LineResults.Single(r => r.Sku == grossLine).TaxAmount;
        // Taking tax out of a price and adding it again can end one penny away. The shopper pays the price they saw.
        invoice.Total.ShouldBe(Math.Round(netAmount + netTax + grossAmount + grossTax, 2), supportsMixed ? 0m : 0.01m);
        if (!hasDiscount)
        {
            invoice.Total.ShouldBe(storePricesIncludeTax
                ? 359.97m + Math.Round(359.97m * listRate / 100m, 2, MidpointRounding.AwayFromZero) + 233.31m
                : 233.31m + 11.67m + 359.97m);
        }

        if (supportsMixed)
        {
            request.LineItems.Select(li => li.PricesIncludeTax).ShouldBe([true, false], ignoreOrder: true);
        }
        else
        {
            request.PricesIncludeTax.ShouldBeFalse();
            request.LineItems.ShouldAllBe(li => li.PricesIncludeTax == false);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task ExemptBuyer_PaysPricesWithoutTax(bool supportsMixed, bool storePricesIncludeTax, bool hasDiscount)
    {
        using var store = await CreateStoreAsync(
            storePricesIncludeTax,
            !storePricesIncludeTax,
            listPrice: storePricesIncludeTax ? 100m : 120m,
            storePrice: storePricesIncludeTax ? 105m : 100m);
        var provider = UseProvider(store, supportsMixed, 20m);

        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.ExemptBuyer, 2, 1, hasDiscount ? MixedTaxBasisStore.PercentageCode : null));

        var expected = hasDiscount ? 270m : 300m;
        (invoice.Total, invoice.Tax).ShouldBe((expected, 0m));
        provider.Requests[^1].LineItems.Sum(li => li.Amount * li.Quantity).ShouldBe(expected);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task OneKindOfPrice_IsSentOnce_AsBefore(bool pricesIncludeTax, bool supportsMixed)
    {
        using var store = await CreateStoreAsync(pricesIncludeTax, pricesIncludeTax, listPrice: 120m, storePrice: 105m);
        var provider = UseProvider(store, supportsMixed, 20m);
        var basket = await store.FillBasketAsync(store.Buyer, 1, 1);
        provider.Requests.Clear();

        await store.CalculateAsync(basket);

        var request = provider.Requests.ShouldHaveSingleItem();
        request.PricesIncludeTax.ShouldBe(pricesIncludeTax);
        request.LineItems.Select(li => li.Amount).ShouldBe([120m, 105m]);
    }

    private Task<MixedTaxBasisStore> CreateStoreAsync(bool storePricesIncludeTax, bool listPricesIncludeTax, decimal listPrice, decimal storePrice) =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice, storePrice);

    private PerLineTaxProvider UseProvider(MixedTaxBasisStore store, bool supportsMixed, decimal listRate)
    {
        var provider = new PerLineTaxProvider(supportsMixed, new Dictionary<string, decimal>
        {
            [store.ListProduct.Sku!] = listRate,
            [store.StoreProduct.Sku!] = 5m
        });
        fixture.TaxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider, new TaxProviderSetting { ProviderKey = "per-line", IsEnabled = true }, configuration: null));
        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());
        return provider;
    }
}
