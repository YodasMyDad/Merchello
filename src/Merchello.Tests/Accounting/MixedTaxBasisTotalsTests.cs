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
using Merchello.Tests.Checkout;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Totals of generated baskets with both kinds of price, compared with <see cref="ExpectedMixedBasket"/>.
/// </summary>
public class MixedTaxBasisTotalsTests
{
    private const int BasketsPerCase = 1500;

    private static readonly CurrencyService Currency = new(Options.Create(new MerchelloSettings { DefaultRounding = MidpointRounding.AwayFromZero, StoreCurrencyCode = "GBP" }));
    private static readonly LineItemService Service = new(Currency, new TaxCalculationService(Currency), new LineItemFactory(Currency));
    private static readonly decimal[] Rates = [0m, 5m, 7.7m, 20m, 25.5m];

    public static TheoryData<string, string, int> Cases()
    {
        var cases = new TheoryData<string, string, int>();
        foreach (var currency in new[] { "GBP", "JPY", "KWD" })
        {
            var seed = 1000;
            foreach (var discount in new[] { "none", "order %", "order fixed", "line %", "line fixed", "line % and order fixed", "after tax fixed", "after tax %" })
            {
                cases.Add(currency, discount, ++seed);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void GeneratedBaskets_CostWhatTheyShould(string currency, string discountKind, int seed)
    {
        var random = new Random(seed);
        var decimals = Currency.GetDecimalPlaces(currency);
        var unit = Currency.FromMinorUnits(1, currency);
        for (var i = 0; i < BasketsPerCase; i++)
        {
            var lines = CreateLines(random, unit);
            var target = lines[random.Next(2)];
            var percentage = (decimal)random.Next(1, 100);
            var amount = random.Next(1, (int)(60m / unit)) * unit;
            var expected = new ExpectedMixedBasket(decimals);
            foreach (var line in lines)
            {
                expected.Add(line, line.LineItemType == LineItemType.GiftCard || line.GetOwnPricesIncludeTax() == true);
            }

            var discounts = new List<LineItem>();
            switch (discountKind)
            {
                case "none":
                    expected.Calculate();
                    break;
                case "order %":
                    discounts.Add(CreateDiscount(null, percentage, "Percentage"));
                    expected.Calculate(orderPercentage: percentage);
                    break;
                case "order fixed":
                    discounts.Add(CreateDiscount(null, amount, "FixedAmount"));
                    expected.Calculate(orderAmount: amount);
                    break;
                case "line %":
                    discounts.Add(CreateDiscount(target, percentage, "Percentage"));
                    expected.Calculate(target.Id, own => own * percentage / 100m);
                    break;
                case "line fixed":
                    discounts.Add(CreateDiscount(target, amount, "FixedAmount"));
                    expected.Calculate(target.Id, _ => amount);
                    break;
                case "line % and order fixed":
                    discounts.Add(CreateDiscount(target, percentage, "Percentage"));
                    discounts.Add(CreateDiscount(null, amount, "FixedAmount"));
                    expected.Calculate(target.Id, own => own * percentage / 100m, orderAmount: amount);
                    break;
                case "after tax fixed":
                    discounts.Add(CreateDiscount(null, amount, "FixedAmount", isAfterTax: true));
                    expected.Calculate(orderAmount: amount, isTaxableOnly: true);
                    break;
                case "after tax %":
                    discounts.Add(CreateDiscount(null, percentage, "Percentage", isAfterTax: true));
                    expected.Calculate(orderPercentage: percentage, isTaxableOnly: true);
                    break;
            }

            var containerFlag = random.Next(2) == 0; // the lines decide
            var all = lines.Concat(discounts).ToList();
            var charged = Calculate(all, currency, containerFlag, isExempt: false);
            var name = $"basket {i}: {string.Join(", ", all.Select(l => $"{l.LineItemType} {l.Quantity}x{l.Amount} {l.TaxRate}% {l.GetOwnPricesIncludeTax()}"))}";

            charged.SubTotal.ShouldBe(expected.SubTotal, name);
            charged.Total.ShouldBe(expected.Total, expected.CanReachTotal ? 0m : unit, name);
            charged.Discount.ShouldBe(expected.SubTotal - charged.Total, name);
            charged.Tax.ShouldBe(expected.Tax, expected.TaxTolerance, name);

            var exempt = Calculate(all, currency, containerFlag, isExempt: true);
            (exempt.Total, exempt.Tax).ShouldBe((charged.Total - charged.Tax, 0m), name);
        }
    }

    /// <summary>
    /// A fixed discount on the order takes exactly its own amount off, however the store rounds tax and in whatever
    /// order the lines are stored.
    /// </summary>
    [Theory]
    [InlineData(OrderRoundingMode.Default, "GBP", 31)]
    [InlineData(OrderRoundingMode.Unit, "GBP", 32)]
    [InlineData(OrderRoundingMode.Line, "JPY", 33)]
    [InlineData(OrderRoundingMode.Total, "GBP", 34)]
    [InlineData(OrderRoundingMode.Total, "KWD", 35)]
    public void FixedOrderDiscount_TakesItsOwnAmountOff(OrderRoundingMode roundingMode, string currency, int seed)
    {
        var random = new Random(seed);
        var unit = Currency.FromMinorUnits(1, currency);
        for (var i = 0; i < BasketsPerCase; i++)
        {
            var lines = CreateLines(random, unit);
            var amount = random.Next(1, (int)(5m / unit)) * unit;
            var without = Calculate(lines, currency, true, isExempt: false, roundingMode).Total;
            if (amount > without)
            {
                continue;
            }

            var discount = CreateDiscount(null, amount, "FixedAmount");
            var with = Calculate([.. lines, discount], currency, true, isExempt: false, roundingMode);
            var name = $"basket {i}: {amount} off {string.Join(", ", lines.Select(l => $"{l.Quantity}x{l.Amount} {l.TaxRate}% {l.GetOwnPricesIncludeTax()}"))}";
            (without - with.Total).ShouldBe(amount, name);
            with.Discount.ShouldBe(amount, name);

            lines.Reverse();
            var reordered = Calculate([discount, .. lines], currency, true, isExempt: false, roundingMode);
            (reordered.Total, reordered.Tax).ShouldBe((with.Total, with.Tax), name);
        }
    }

    private static List<LineItem> CreateLines(Random random, decimal unit)
    {
        var lines = new List<LineItem>();
        var count = random.Next(2, 6);
        for (var i = 0; i < count; i++)
        {
            // The first line includes tax and the second does not, so every basket is mixed.
            var type = i < 2 ? LineItemType.Product : random.Next(5) switch { 0 => LineItemType.Custom, 1 => LineItemType.Addon, 2 => LineItemType.GiftCard, _ => LineItemType.Product };
            var rate = type == LineItemType.GiftCard ? 0m : Rates[random.Next(Rates.Length)];
            var line = new LineItem
            {
                Id = Guid.NewGuid(),
                Sku = $"SKU-{i}",
                Name = $"Item {i}",
                LineItemType = type,
                Amount = random.Next((int)(1m / unit), (int)(250m / unit)) * unit,
                Quantity = random.Next(1, 6),
                IsTaxable = rate > 0m,
                TaxRate = rate
            };
            if (type != LineItemType.GiftCard)
            {
                line.SetPricesIncludeTax(i == 0 || (i != 1 && random.Next(2) == 0));
            }

            lines.Add(line);
        }

        return lines;
    }

    private static CalculateLineItemsResult Calculate(List<LineItem> lines, string currency, bool pricesIncludeTax, bool isExempt, OrderRoundingMode roundingMode = OrderRoundingMode.Default) =>
        Service.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = lines,
            CurrencyCode = currency,
            ShippingAmount = 0m,
            IsTaxExempt = isExempt,
            RoundingMode = roundingMode,
            PricesIncludeTax = pricesIncludeTax
        });

    private static LineItem CreateDiscount(LineItem? line, decimal value, string valueType, bool isAfterTax = false)
    {
        var discount = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "DISCOUNT",
            Name = "Discount",
            LineItemType = LineItemType.Discount,
            Amount = valueType == "Percentage" ? 0m : -value,
            Quantity = 1,
            DependantLineItemSku = line?.Sku
        };
        discount.ExtendedData[Constants.ExtendedDataKeys.DiscountValueType] = valueType;
        discount.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = value;
        if (isAfterTax)
        {
            discount.ExtendedData[Constants.ExtendedDataKeys.ApplyAfterTax] = true;
        }

        if (line != null)
        {
            discount.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = line.Id.ToString();
        }

        return discount;
    }
}
