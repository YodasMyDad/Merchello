using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Services;
using Microsoft.Extensions.Options;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Makes the same random baskets on every run: products, add-ons, custom lines, discounts of every kind, shipping, tax
/// exempt buyers and foreign destinations. All prices in one basket either include tax or do not.
/// </summary>
internal static class GeneratedTaxBasisBaskets
{
    private static readonly CurrencyService Currency = new(Options.Create(new MerchelloSettings
    {
        DefaultRounding = MidpointRounding.AwayFromZero,
        StoreCurrencyCode = "GBP"
    }));

    private static readonly LineItemService LineItems = new(Currency, new TaxCalculationService(Currency), new LineItemFactory(Currency));

    private static readonly decimal[] TaxRates = [0m, 5m, 7.7m, 20m, 25.5m];

    private static readonly Guid[] TaxGroupIds = [.. Enumerable.Range(1, 5).Select(i => new Guid(i, 0, 0, new byte[8]))];

    public static IEnumerable<CalculateLineItemsParameters> Create(string currencyCode, bool pricesIncludeTax, int seed, int count)
    {
        var random = new Random(seed);
        var decimals = currencyCode switch { "JPY" => 0, "KWD" => 3, _ => 2 };
        for (var i = 0; i < count; i++)
        {
            yield return CreateOne(random, currencyCode, decimals, pricesIncludeTax);
        }
    }

    public static CalculateLineItemsResult Calculate(CalculateLineItemsParameters basket) => LineItems.CalculateFromLineItems(basket);

    /// <summary>
    /// Writes down every total of the basket and every amount a tax provider would receive.
    /// </summary>
    public static string Describe(CalculateLineItemsParameters basket)
    {
        var totals = Calculate(basket);
        var payload = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            basket.LineItems, Currency, basket.CurrencyCode, basket.PricesIncludeTax);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{totals.SubTotal:0.####}|{totals.Discount:0.####}|{totals.AdjustedSubTotal:0.####}|{totals.Tax:0.####}|{totals.Shipping:0.####}|{totals.ShippingDiscount:0.####}|{totals.Total:0.####}|") +
            string.Join(',', payload.Select(p => $"{p.Quantity}x{p.Amount.ToString("0.########", CultureInfo.InvariantCulture)}"));
    }

    private static CalculateLineItemsParameters CreateOne(Random random, string currencyCode, int decimals, bool pricesIncludeTax)
    {
        List<LineItem> lines = [];
        var lineCount = random.Next(1, 6);
        for (var i = 0; i < lineCount; i++)
        {
            var group = random.Next(TaxRates.Length);
            var type = random.Next(5) switch { 0 => LineItemType.Custom, 1 when i > 0 => LineItemType.Addon, _ => LineItemType.Product };
            lines.Add(CreateLine(random, $"SKU-{i}", type, Money(random, decimals, 250), random.Next(1, 6), group));
        }

        var linkedTo = lines[random.Next(lines.Count)];
        switch (random.Next(7))
        {
            case 1:
                AddDiscount(random, lines, null, Money(random, decimals, 60), "FixedAmount", afterTax: false);
                break;
            case 2:
                AddDiscount(random, lines, null, random.Next(1, 101), "Percentage", afterTax: false);
                break;
            case 3:
                AddDiscount(random, lines, linkedTo, Money(random, decimals, 60), "FixedAmount", afterTax: false);
                break;
            case 4:
                AddDiscount(random, lines, linkedTo, random.Next(1, 101), "Percentage", afterTax: false);
                AddDiscount(random, lines, null, Money(random, decimals, 20), "FixedAmount", afterTax: false);
                break;
            case 5:
                AddDiscount(random, lines, null, Money(random, decimals, 60), "FixedAmount", afterTax: true);
                break;
            case 6:
                AddDiscount(random, lines, linkedTo, random.Next(1, 101), "Percentage", afterTax: true);
                break;
        }

        var homeRates = TaxGroupIds.Zip(TaxRates).ToDictionary(p => p.First, p => p.Second);
        return new CalculateLineItemsParameters
        {
            LineItems = lines,
            ShippingAmount = random.Next(3) == 0 ? 0m : Money(random, decimals, 25),
            CurrencyCode = currencyCode,
            IsShippingTaxable = random.Next(4) != 0,
            ShippingTaxRate = random.Next(2) == 0 ? null : 20m,
            IsTaxExempt = random.Next(4) == 0,
            RoundingMode = (OrderRoundingMode)random.Next(4),
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = random.Next(2) == 0,
            EnableCrossBorderDynamicVat = random.Next(4) == 0,
            HomeTaxRate = 20m,
            HomeTaxRatesByGroup = random.Next(3) == 0 ? null : homeRates
        };
    }

    private static LineItem CreateLine(Random random, string sku, LineItemType type, decimal amount, int quantity, int group) => new()
    {
        Id = NextGuid(random),
        Sku = sku,
        Name = sku,
        LineItemType = type,
        Amount = amount,
        Quantity = quantity,
        IsTaxable = TaxRates[group] > 0m,
        TaxRate = TaxRates[group],
        TaxGroupId = TaxGroupIds[group]
    };

    private static void AddDiscount(Random random, List<LineItem> lines, LineItem? linkedTo, decimal value, string valueType, bool afterTax)
    {
        var discount = new LineItem
        {
            Id = NextGuid(random),
            Sku = $"DISCOUNT-{lines.Count}",
            Name = "Discount",
            LineItemType = LineItemType.Discount,
            Amount = valueType == "Percentage" ? 0m : -value,
            Quantity = 1,
            DependantLineItemSku = linkedTo?.Sku
        };
        discount.ExtendedData[Constants.ExtendedDataKeys.DiscountValueType] = valueType;
        discount.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = value;
        if (afterTax)
        {
            discount.ExtendedData[Constants.ExtendedDataKeys.ApplyAfterTax] = true;
        }

        if (linkedTo != null)
        {
            discount.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = linkedTo.Id.ToString();
        }

        lines.Add(discount);
    }

    private static decimal Money(Random random, int decimals, int max)
    {
        var unit = decimals switch { 0 => 1m, 3 => 0.001m, _ => 0.01m };
        return random.Next(1, (int)(max / unit)) * unit;
    }

    private static Guid NextGuid(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }
}
