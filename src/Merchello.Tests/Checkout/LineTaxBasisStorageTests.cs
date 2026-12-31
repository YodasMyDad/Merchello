using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A line remembers whether its price includes tax. That survives saving, copying and
/// changing the line.
/// </summary>
[Collection("Integration Tests")]
public class LineTaxBasisStorageTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", true)]
    [InlineData("\"False\"", false)]
    [InlineData("null", null)]
    [InlineData("\"yes\"", null)]
    [InlineData("1", null)]
    public void StoredJson_IsRead(string json, bool? expected)
    {
        var line = new LineItem();
        line.ExtendedData[Constants.ExtendedDataKeys.LinePricesIncludeTax] = JsonDocument.Parse(json).RootElement.Clone();

        line.GetOwnPricesIncludeTax().ShouldBe(expected);
        line.GetPricesIncludeTax(containerPricesIncludeTax: true).ShouldBe(expected ?? true);
        line.GetPricesIncludeTax(containerPricesIncludeTax: false).ShouldBe(expected ?? false);
    }

    [Fact]
    public async Task Basis_SurvivesSaving_ChangingTheQuantity_AndAddingTheSameProductAgain()
    {
        using var store = await CreateMixedStoreAsync();
        var checkout = fixture.GetService<ICheckoutService>();
        var basket = await store.FillBasketAsync(store.Buyer, 1, 1);
        await store.SaveAsync(basket);

        await using var db = fixture.CreateDbContext();
        var loaded = await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
        AssertLines(loaded.LineItems, store);

        await checkout.AddToBasketAsync(loaded, checkout.CreateLineItem(store.ListProduct, 2), "GB");
        loaded.LineItems.Count(li => li.LineItemType == LineItemType.Product).ShouldBe(2);
        await store.CalculateAsync(loaded);

        AssertLines(loaded.LineItems, store);
        loaded.Total.ShouldBe(465m); // 3 x 120 + 105
    }

    [Fact]
    public async Task StoreSettingChangedLater_DoesNotChangeTheMeaningOfPricesInTheBasket()
    {
        using var store = await CreateMixedStoreAsync();
        var basket = await store.FillBasketAsync(store.Buyer, 1, 1);
        store.SetStorePricesIncludeTax(false);

        await store.CalculateAsync(basket);

        basket.Total.ShouldBe(225m);
        AssertLines(basket.LineItems, store);
    }

    /// <summary>
    /// A fixed price in the shopper's currency is charged exactly, in its own tax basis, next to converted store prices.
    /// </summary>
    [Theory]
    [InlineData("EUR", 1.17, 99.99, true, false)]
    [InlineData("EUR", 1.17, 99.99, false, true)]
    [InlineData("JPY", 187.5, 12345, true, false)]
    [InlineData("JPY", 187.5, 12345, false, true)]
    [InlineData("KWD", 0.39, 41.255, true, false)]
    [InlineData("KWD", 0.39, 41.255, false, true)]
    public async Task FixedPriceInAnotherCurrency_KeepsItsBasis(string currency, decimal rate, decimal fixedPrice, bool storePricesIncludeTax, bool listPricesIncludeTax)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice: fixedPrice, storePrice: 100m, listCurrency: currency);
        fixture.SetExchangeRate("GBP", currency, rate);
        fixture.SetExchangeRate(currency, "GBP", 1m / rate);
        var currencyService = fixture.GetService<ICurrencyService>();

        var basket = await store.FillBasketAsync(store.Buyer, 2, 1, currency: currency);
        var listLine = basket.LineItems.Single(li => li.ProductId == store.ListProduct.Id);
        (listLine.PresentmentUnitPriceOverride, listLine.GetOwnPricesIncludeTax()).ShouldBe((fixedPrice, listPricesIncludeTax));

        var invoice = await store.CheckOutAsync(basket);

        var storePrice = currencyService.Round(100m * rate, currency);
        var expected = WithTax(fixedPrice * 2, 20m, listPricesIncludeTax) + WithTax(storePrice, 5m, storePricesIncludeTax);
        invoice.CurrencyCode.ShouldBe(currency);
        invoice.Total.ShouldBe(expected);
        invoice.Orders!.SelectMany(o => o.LineItems!).Single(li => li.ProductId == store.ListProduct.Id).Amount.ShouldBe(fixedPrice);

        decimal WithTax(decimal amount, decimal taxRate, bool includesTax) =>
            includesTax ? amount : amount + currencyService.Round(amount * (taxRate / 100m), currency);
    }

    [Fact]
    public async Task ReplacementOfTheStoredInvoiceLines_KeepsTheBasis_ThroughAnEditOfTheQuantity()
    {
        using var store = await CreateMixedStoreAsync();
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 1, 1));
        var listLine = invoice.Orders!.SelectMany(o => o.LineItems!).Single(li => li.ProductId == store.ListProduct.Id);

        var edited = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = new EditInvoiceDto { EditReason = "One more", LineItems = [new EditLineItemDto { Id = listLine.Id, Quantity = 2 }] }
        });

        edited.Success.ShouldBeTrue(edited.ErrorMessage);
        await using var db = fixture.CreateDbContext();
        var after = await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);
        (after.Total, after.Tax, after.PricesIncludeTax).ShouldBe((345m, 45m, true)); // 2 x 120 + 105
        AssertLines(after.Orders!.SelectMany(o => o.LineItems!), store);
    }

    private Task<MixedTaxBasisStore> CreateMixedStoreAsync() =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax: true, listPricesIncludeTax: false, listPrice: 100m, storePrice: 105m);

    private static void AssertLines(IEnumerable<LineItem> lines, MixedTaxBasisStore store)
    {
        var products = lines.Where(li => li.LineItemType == LineItemType.Product).ToList();
        products.Single(li => li.ProductId == store.ListProduct.Id).GetOwnPricesIncludeTax().ShouldBe(false);
        products.Single(li => li.ProductId == store.StoreProduct.Id).GetOwnPricesIncludeTax().ShouldBe(true);
    }
}
