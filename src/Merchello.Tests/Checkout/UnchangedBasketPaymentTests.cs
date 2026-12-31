using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A basket that did not change since its invoice was made finds that invoice again and may pay it, whatever its prices
/// include, whoever buys and in any currency. A basket that costs something else is refused.
/// </summary>
[Collection("Integration Tests")]
public class UnchangedBasketPaymentTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("JPY", 16712, 2, 11058, 4, 11, MixedTaxBasisStore.FixedCode)]
    [InlineData("JPY", 5815, 18, 9070, 29, 11, MixedTaxBasisStore.PercentageCode)]
    [InlineData("GBP", 143.91, 3, 77.77, 4, 3.33, MixedTaxBasisStore.FixedCode)]
    public async Task MixedBasketWithAnOrderDiscount_MayBePaid(
        string currency, decimal listPrice, int listQuantity, decimal storePrice, int storeQuantity, decimal fixedDiscount, string code)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, currency, false, true, listPrice, storePrice, fixedDiscount);
        var basket = await store.FillBasketAsync(store.Buyer, listQuantity, storeQuantity, code);
        await store.SaveAsync(basket);

        var invoice = await store.CheckOutAsync(basket);

        await AssertMayBePaidAsync(basket, invoice, "unchanged");
        if (code == MixedTaxBasisStore.FixedCode)
        {
            basket.Discount.ShouldBe(fixedDiscount);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABasketOfABuyerWhoseExemptionChanged_IsRefused(bool isExemptAtCheckout)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", false, false, 100m, 50m);
        var basket = await store.FillBasketAsync(isExemptAtCheckout ? store.ExemptBuyer : store.Buyer, 1, 1);
        await store.SaveAsync(basket);
        var invoice = await store.CheckOutAsync(basket);
        await AssertMayBePaidAsync(basket, invoice, "unchanged");

        await using (var db = fixture.CreateDbContext())
        {
            var buyer = (await db.Customers.FindAsync(basket.CustomerId))!;
            buyer.TaxExempt = !isExemptAtCheckout;
            buyer.MemberKey ??= Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        (await fixture.GetService<IInvoiceService>().GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldBeNull();
    }

    /// <summary>
    /// Generated baskets in five currencies. After each one a price goes up by the smallest amount the shopper can see.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task GeneratedBaskets_MayBePaidUntilAPriceChanges(int seed)
    {
        var random = new Random(seed * 991);
        for (var i = 0; i < 25; i++)
        {
            var storeCurrency = random.Next(5) switch { 0 => "JPY", 1 => "KWD", _ => "GBP" };
            var shopperCurrency = random.Next(5) switch { 0 => storeCurrency, 1 => "JPY", 2 => "KWD", 3 => "EUR", _ => "USD" };
            var rate = Math.Round(PoundsWorth(shopperCurrency) / PoundsWorth(storeCurrency), 6);
            var unit = SmallestUnit(storeCurrency);
            var top = storeCurrency switch { "JPY" => 30000, "KWD" => 60000, _ => 15000 };
            var (storeGross, listGross, isExempt) = (random.Next(2) == 0, random.Next(2) == 0, random.Next(4) == 0);
            var delivery = random.Next(3) == 0 ? 0m : random.Next(top / 100, top / 20) * unit;
            using var store = await MixedTaxBasisStore.CreateAsync(
                fixture,
                storeCurrency,
                storeGross,
                listGross,
                random.Next(top / 100, top) * unit,
                random.Next(top / 100, top) * unit,
                fixedDiscount: random.Next(1, top / 100) * unit,
                delivery: delivery,
                listCurrency: random.Next(3) == 0 ? shopperCurrency : null);
            if (shopperCurrency != storeCurrency)
            {
                fixture.SetExchangeRate(storeCurrency, shopperCurrency, rate);
                fixture.SetExchangeRate(shopperCurrency, storeCurrency, 1m / rate);
            }

            store.SetShippingPricesIncludeTax(random.Next(2) == 0);
            var code = random.Next(5) switch { 0 => MixedTaxBasisStore.PercentageCode, 1 => MixedTaxBasisStore.FixedCode, _ => null };
            var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, random.Next(1, 40), random.Next(1, 60), code, delivery, shopperCurrency);
            await store.SaveAsync(basket);
            var invoice = await store.CheckOutAsync(basket);
            var name = $"{storeCurrency} to {shopperCurrency}, store gross={storeGross}, list gross={listGross}, exempt={isExempt}, {code}, basket {basket.Total}, invoice {invoice.Total}";

            await AssertMayBePaidAsync(basket, invoice, name);

            var line = basket.LineItems.First(l => l.LineItemType == LineItemType.Product && !l.PresentmentUnitPriceOverride.HasValue);
            line.Amount += Math.Max(unit, Math.Ceiling(1.01m * SmallestUnit(shopperCurrency) / rate / unit) * unit);
            await store.CalculateAsync(basket, delivery);
            basket.DateUpdated = invoice.DateCreated.AddMinutes(1);
            CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket).ShouldNotBeNull($"changed: {name}");
        }

        static decimal PoundsWorth(string currency) => currency switch { "JPY" => 187.53m, "KWD" => 0.3907m, "EUR" => 1.1713m, "USD" => 1.3391m, _ => 1m };
        static decimal SmallestUnit(string currency) => currency switch { "JPY" => 1m, "KWD" => 0.001m, _ => 0.01m };
    }

    private async Task AssertMayBePaidAsync(Basket basket, Invoice invoice, string name)
    {
        (await fixture.GetService<IInvoiceService>().GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull().Id.ShouldBe(invoice.Id, name);
        (await fixture.GetService<IInvoiceService>().GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull(name);
        basket.DateUpdated = invoice.DateCreated.AddMinutes(1); // the check only runs for a basket saved after its invoice
        CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket).ShouldBeNull(name);
    }
}
