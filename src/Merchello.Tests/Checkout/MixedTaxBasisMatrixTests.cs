using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Store prices, price list prices and delivery can each include tax or not. However they are combined, the buyer pays
/// the same for the same goods, and the basket, the invoice and the lines sent to a tax provider agree.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisMatrixTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    public static TheoryData<bool, bool?, string> Stores()
    {
        var stores = new TheoryData<bool, bool?, string>();
        foreach (var currency in new[] { "GBP", "EUR", "JPY", "KWD" })
        {
            foreach (var store in new[] { false, true })
            {
                foreach (var list in new bool?[] { null, false, true })
                {
                    stores.Add(store, list, currency);
                }
            }
        }

        return stores;
    }

    /// <summary>
    /// Two list products (100 + 20% VAT) and two store products (100 + 5% VAT). Every discount divides evenly, so the
    /// expected totals can be worked out by hand and are the same for every combination.
    /// </summary>
    [Theory]
    [MemberData(nameof(Stores))]
    public async Task EveryCombination_ChargesTheSame(bool storePricesIncludeTax, bool? listPricesIncludeTax, string currency)
    {
        var isListGross = listPricesIncludeTax ?? storePricesIncludeTax;
        var hasGrossPrices = storePricesIncludeTax || isListGross;
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture,
            currency,
            storePricesIncludeTax,
            listPricesIncludeTax,
            listPrice: isListGross ? 120m : 100m,
            storePrice: storePricesIncludeTax ? 105m : 100m,
            fixedDiscount: hasGrossPrices ? 45m : 40m, // 10% either way
            delivery: 12m);

        foreach (var isShippingGross in new[] { false, true })
        {
            store.SetShippingPricesIncludeTax(isShippingGross);
            var (deliveryPrice, deliveryWithTax, deliveryWithoutTax) = isShippingGross ? (12m, 12m, 10m) : (12m, currency == "JPY" ? 14m : 14.4m, 12m);

            foreach (var (code, listNet, storeNet) in new (string?, decimal, decimal)[]
                     {
                         (null, 200m, 200m),
                         (MixedTaxBasisStore.PercentageCode, 180m, 180m),
                         (MixedTaxBasisStore.FixedCode, 180m, 180m),
                         (MixedTaxBasisStore.BuyXGetYCode, 200m, 100m)
                     })
            {
                foreach (var isExempt in new[] { false, true })
                {
                    var name = $"store gross={storePricesIncludeTax}, list gross={listPricesIncludeTax}, shipping gross={isShippingGross}, {currency}, {code ?? "no discount"}, exempt={isExempt}";
                    var expectedTax = isExempt ? 0m : (listNet * 0.2m) + (storeNet * 0.05m) + (deliveryWithTax - deliveryWithoutTax);
                    var expectedTotal = isExempt
                        ? listNet + storeNet + deliveryWithoutTax
                        : (listNet * 1.2m) + (storeNet * 1.05m) + deliveryWithTax;

                    var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 2, 2, code, deliveryPrice);
                    (basket.Total, basket.Tax).ShouldBe((expectedTotal, expectedTax), $"basket: {name}");
                    basket.PricesIncludeTax.ShouldBe(hasGrossPrices, name);

                    var invoice = await store.CheckOutAsync(basket);
                    (invoice.Total, invoice.Tax).ShouldBe((expectedTotal, expectedTax), $"invoice: {name}");
                    invoice.PricesIncludeTax.ShouldBe(hasGrossPrices, name);
                    (invoice.SubTotal, invoice.Discount, invoice.AdjustedSubTotal).ShouldBe((basket.SubTotal, basket.Discount, basket.AdjustedSubTotal), name);

                    var lines = invoice.Orders!.SelectMany(o => o.LineItems!).ToList();
                    var listLine = lines.Single(li => li.ProductId == store.ListProduct.Id);
                    var storeLine = lines.Single(li => li.ProductId == store.StoreProduct.Id);
                    (listLine.Amount, listLine.GetPricesIncludeTax(invoice.PricesIncludeTax)).ShouldBe((isListGross ? 120m : 100m, isListGross), name);
                    (storeLine.Amount, storeLine.GetPricesIncludeTax(invoice.PricesIncludeTax)).ShouldBe((storePricesIncludeTax ? 105m : 100m, storePricesIncludeTax), name);

                    AssertProviderLines(basket.LineItems, basket.PricesIncludeTax, currency, listNet, storeNet, name);
                    AssertProviderLines(lines, invoice.PricesIncludeTax, currency, listNet, storeNet, name);
                }
            }
        }
    }

    /// <summary>
    /// Awkward prices and quantities: nothing divides evenly, and the basket, invoice and tax provider lines still agree.
    /// With both kinds of price, the total is also compared with <see cref="ExpectedMixedBasket"/>. Cases where the
    /// store and the list are alike are controls: that calculation did not change.
    /// </summary>
    [Theory]
    [MemberData(nameof(Stores))]
    public async Task AwkwardPrices_BasketInvoiceAndProviderLinesAgree(bool storePricesIncludeTax, bool? listPricesIncludeTax, string currency)
    {
        var decimals = currency switch { "JPY" => 0, "KWD" => 3, _ => 2 };
        var smallestUnit = currency switch { "JPY" => 1m, "KWD" => 0.001m, _ => 0.01m };
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture,
            currency,
            storePricesIncludeTax,
            listPricesIncludeTax,
            listPrice: Math.Round(1237.773m, decimals),
            storePrice: Math.Round(319.997m, decimals),
            fixedDiscount: Math.Round(77.777m, decimals));
        var currencyService = fixture.GetService<ICurrencyService>();

        foreach (var code in new[] { null, MixedTaxBasisStore.PercentageCode, MixedTaxBasisStore.FixedCode, MixedTaxBasisStore.BuyXGetYCode })
        {
            foreach (var isExempt in new[] { false, true })
            {
                var name = $"store gross={storePricesIncludeTax}, list gross={listPricesIncludeTax}, {currency}, {code ?? "no discount"}, exempt={isExempt}";
                var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 3, 7, code);
                var (total, tax, subTotal) = (basket.Total, basket.Tax, basket.SubTotal);

                var isListGross = listPricesIncludeTax ?? storePricesIncludeTax;
                var isMixed = isListGross != storePricesIncludeTax;
                if (isMixed && !isExempt && code != MixedTaxBasisStore.BuyXGetYCode)
                {
                    var expected = new ExpectedMixedBasket(decimals)
                        .Add(store.ListProduct.Id, Math.Round(1237.773m, decimals), 3, isListGross, 20m)
                        .Add(store.StoreProduct.Id, Math.Round(319.997m, decimals), 7, storePricesIncludeTax, 5m)
                        .Calculate(
                            orderPercentage: code == MixedTaxBasisStore.PercentageCode ? 10m : 0m,
                            orderAmount: code == MixedTaxBasisStore.FixedCode ? Math.Round(77.777m, decimals) : 0m);
                    (total, subTotal).ShouldBe((expected.Total, expected.SubTotal), $"expected: {name}");
                    tax.ShouldBe(expected.Tax, expected.TaxTolerance, $"expected: {name}");
                }

                // Calculating again never adds or removes tax a second time.
                await store.CalculateAsync(basket);
                await store.CalculateAsync(basket);
                (basket.Total, basket.Tax, basket.SubTotal).ShouldBe((total, tax, subTotal), $"again: {name}");

                var invoice = await store.CheckOutAsync(basket);
                (invoice.Total, invoice.Tax).ShouldBe((total, tax), $"invoice: {name}");

                var fromProviderLines = 0m;
                var taxFromProviderLines = 0m;
                foreach (var line in LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                             invoice.Orders!.SelectMany(o => o.LineItems!), currencyService, currency, invoice.PricesIncludeTax))
                {
                    var rate = line.Sku == store.ListProduct.Sku ? 0.2m : 0.05m;
                    var amount = currencyService.Round(line.Amount * line.Quantity, currency);
                    var net = line.PricesIncludeTax == true ? currencyService.Round(amount / (1m + rate), currency) : amount;
                    var lineTax = line.PricesIncludeTax == true ? amount - net : currencyService.Round(net * rate, currency);
                    fromProviderLines += isExempt ? net : net + lineTax;
                    taxFromProviderLines += isExempt ? 0m : lineTax;
                }

                // With one kind of price an order discount is spread line by line, which can move one unit per line.
                var tolerance = code == null || (isMixed && !isExempt) ? 0m : smallestUnit * 2;
                fromProviderLines.ShouldBe(invoice.Total, tolerance, $"provider lines: {name}");
                taxFromProviderLines.ShouldBe(invoice.Tax, tolerance, $"provider tax: {name}");
            }
        }
    }

    private void AssertProviderLines(IEnumerable<LineItem> lines, bool pricesIncludeTax, string currency, decimal listNet, decimal storeNet, string name)
    {
        var providerLines = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            lines, fixture.GetService<ICurrencyService>(), currency, pricesIncludeTax);
        providerLines.Count.ShouldBe(2, name);
        foreach (var line in providerLines)
        {
            var (net, rate) = line.Sku == "LIST-PRODUCT" ? (listNet, 1.2m) : (storeNet, 1.05m);
            (line.Amount * line.Quantity).ShouldBe(line.PricesIncludeTax == true ? net * rate : net, $"provider line {line.Sku}: {name}");
        }
    }
}
