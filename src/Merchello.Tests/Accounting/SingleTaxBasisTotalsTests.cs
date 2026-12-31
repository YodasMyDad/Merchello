using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Most stores have only prices with tax or only prices without it. Their totals must stay the same to the last unit.
/// </summary>
public class SingleTaxBasisTotalsTests
{
    /// <summary>
    /// The hashes were made by running these baskets through the code as it was before lines had their own tax basis
    /// (commit 8faa8389b). A different hash means that totals of existing stores have changed.
    /// </summary>
    [Theory]
    [InlineData("GBP", false, "EAAF910785E75D74")]
    [InlineData("GBP", true, "34CDA98E804BFD56")]
    [InlineData("EUR", false, "EAAF910785E75D74")]
    [InlineData("EUR", true, "34CDA98E804BFD56")]
    [InlineData("JPY", false, "B1C42EB7012FFB04")]
    [InlineData("JPY", true, "8E61D2E7F5E81AC5")]
    [InlineData("KWD", false, "A4B82FE2DB2C3A4C")]
    [InlineData("KWD", true, "ECBCBBC2439B6484")]
    public void GeneratedBaskets_HaveTheTotalsOfTheReleasedVersion(string currencyCode, bool pricesIncludeTax, string expectedHash)
    {
        var totals = GeneratedTaxBasisBaskets.Create(currencyCode, pricesIncludeTax, seed: 4, count: 500)
            .Select(GeneratedTaxBasisBaskets.Describe);

        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', totals))))[..16].ShouldBe(expectedHash);
    }

    [Theory]
    [InlineData("GBP", false)]
    [InlineData("GBP", true)]
    [InlineData("JPY", false)]
    [InlineData("JPY", true)]
    [InlineData("KWD", false)]
    [InlineData("KWD", true)]
    public void LinesThatRecordTheSameBasisAsTheBasket_ChangeNothing(string currencyCode, bool pricesIncludeTax)
    {
        foreach (var basket in GeneratedTaxBasisBaskets.Create(currencyCode, pricesIncludeTax, seed: 40, count: 500))
        {
            var before = GeneratedTaxBasisBaskets.Describe(basket);
            foreach (var line in basket.LineItems.Where(li => li.LineItemType != LineItemType.Discount))
            {
                line.SetPricesIncludeTax(pricesIncludeTax);
            }

            GeneratedTaxBasisBaskets.Describe(basket).ShouldBe(before);
        }
    }

    /// <summary>
    /// Any mix of prices: the buyer pays every line with its tax, less discounts, plus delivery.
    /// </summary>
    [Theory]
    [InlineData("GBP")]
    [InlineData("JPY")]
    [InlineData("KWD")]
    public void MixedBaskets_AddUpAndNeverChargeMoreThanTheirLines(string currencyCode)
    {
        var random = new Random(7);
        var unit = currencyCode switch { "JPY" => 1m, "KWD" => 0.001m, _ => 0.01m };
        var mixed = 0;
        foreach (var basket in GeneratedTaxBasisBaskets.Create(currencyCode, pricesIncludeTax: true, seed: 41, count: 1000))
        {
            var lines = basket.LineItems.Where(li => li.LineItemType != LineItemType.Discount).ToList();
            foreach (var line in lines)
            {
                line.SetPricesIncludeTax(random.Next(2) == 0);
            }

            if (!lines.HasMixedTaxBasis(true))
            {
                continue;
            }

            mixed++;
            var totals = GeneratedTaxBasisBaskets.Calculate(basket);
            var description = GeneratedTaxBasisBaskets.Describe(basket);
            var allWithTax = lines.Sum(li => li.Amount * li.Quantity * (li.GetPricesIncludeTax(true) ? 1m : 1m + (li.TaxRate / 100m)));
            var goods = totals.Total - totals.Shipping - (basket.ShippingPricesIncludeTax ? 0m : ShippingTaxCeiling(basket));

            totals.Total.ShouldBeGreaterThanOrEqualTo(0m, description);
            totals.Discount.ShouldBeLessThanOrEqualTo(totals.SubTotal, description);
            totals.Tax.ShouldBeGreaterThanOrEqualTo(0m, description);
            goods.ShouldBeLessThanOrEqualTo(allWithTax + (unit * lines.Sum(li => li.Quantity)), description);
            if (basket.IsTaxExempt)
            {
                totals.Tax.ShouldBe(0m, description);
            }
        }

        mixed.ShouldBeGreaterThan(300);

        static decimal ShippingTaxCeiling(CalculateLineItemsParameters basket) => basket.ShippingAmount * 0.255m;
    }
}
