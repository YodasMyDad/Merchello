using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Generated invoices with every kind of price, buyer, currency, discount and rounding. The lines shown must add up to the
/// subtotal, the discounts to the discount, and all of it to the total that was charged.
/// </summary>
public class ShownLinePricesTests
{
    private const int InvoicesPerCase = 400;
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings
    {
        DefaultRounding = MidpointRounding.AwayFromZero,
        StoreCurrencyCode = "GBP"
    }));
    private static readonly LineItemService Calculator = new(Currencies, new TaxCalculationService(Currencies), new LineItemFactory(Currencies));
    private static readonly decimal[] Rates = [5m, 7.7m, 20m];

    public static TheoryData<OrderRoundingMode, string, bool> Cases
    {
        get
        {
            var data = new TheoryData<OrderRoundingMode, string, bool>();
            foreach (var mode in Enum.GetValues<OrderRoundingMode>())
            {
                foreach (var currency in new[] { "GBP", "JPY", "KWD" })
                {
                    data.Add(mode, currency, true);
                    data.Add(mode, currency, false);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void WhatIsShown_AddsUpToWhatWasCharged(OrderRoundingMode mode, string currency, bool isTaxExempt)
    {
        var random = new Random(4711 + (int)mode + (isTaxExempt ? 100 : 0) + currency[0]);
        var unit = Currencies.FromMinorUnits(1, currency);
        for (var i = 0; i < InvoicesPerCase; i++)
        {
            var basis = random.Next(3); // 0 without tax, 1 with tax, 2 both
            var lines = CreateLines(random, unit, basis);
            var shipping = random.Next(2) * random.Next(100, 900) * unit;
            var discounts = CreateDiscounts(random, lines, unit, shipping);
            var hasSavedHomeRates = random.Next(2) == 0;
            var (invoice, homeRates) = Charge([.. lines, .. discounts], currency, mode, basis != 0, isTaxExempt, isDestinationTax: false, shipping, [],
                isShippingTaxed: random.Next(2) == 0, shippingIncludesTax: random.Next(2) == 0, paymentFee: random.Next(3) == 0 ? random.Next(50, 300) * unit : 0m);
            if (hasSavedHomeRates && basis != 0 && isTaxExempt)
            {
                InvoiceHomeTaxRates.Save(invoice, homeRates, isTaxTakenOut: true);
            }

            var name = Describe(i, invoice);
            var shown = ShownLinePrices.For(invoice, Currencies);

            ShouldAddUp(shown, invoice, lines, discounts, name);
            if (basis != 2 && !(basis == 1 && isTaxExempt))
            {
                shown.IsRestated.ShouldBeFalse(name);
                lines.ShouldAllBe(l => shown.UnitPrice(l) == l.Amount && shown.LineTotal(l) == l.Amount * l.Quantity, name);
                discounts.ShouldAllBe(d => shown.DiscountAmount(d, d.Amount) == d.Amount, name);
            }
            else if (isTaxExempt)
            {
                // Each line is close to its own price without tax: no line hides the mistake of another.
                foreach (var line in lines)
                {
                    var factor = line.IsTaxable && line.LineItemType != LineItemType.GiftCard && line.GetPricesIncludeTax(true) ? 1m + (line.TaxRate / 100m) : 1m;
                    shown.LineTotal(line).ShouldBe(line.Amount * line.Quantity / factor, unit * (4 + lines.Sum(l => l.Quantity)), name);
                }
            }
        }
    }

    [Theory]
    [InlineData("GBP", true)]
    [InlineData("GBP", false)]
    [InlineData("KWD", true)]
    [InlineData("JPY", false)]
    public void TaxOfTheDestinationInsteadOfTheShop_AddsUp(string currency, bool hasSavedHomeRates)
    {
        var random = new Random(99);
        var unit = Currencies.FromMinorUnits(1, currency);
        for (var i = 0; i < InvoicesPerCase; i++)
        {
            var lines = CreateLines(random, unit, basis: 1);
            var discounts = CreateDiscounts(random, lines, unit, shipping: 0m);
            var homeRates = new Dictionary<Guid, decimal>();
            foreach (var line in lines)
            {
                homeRates[line.TaxGroupId!.Value] = 20m;
                line.TaxRate = 25m;
            }

            var (invoice, _) = Charge([.. lines, .. discounts], currency, OrderRoundingMode.Default, true, false, isDestinationTax: true, 0m, homeRates);
            if (hasSavedHomeRates)
            {
                InvoiceHomeTaxRates.Save(invoice, homeRates, isTaxTakenOut: true);
            }

            ShouldAddUp(ShownLinePrices.For(invoice, Currencies), invoice, lines, discounts, Describe(i, invoice));
        }
    }

    [Fact]
    public void SmallDiscount_IsNeverHiddenByRounding()
    {
        var lines = Enumerable.Range(0, 5).Select(i => CreateLine($"S{i}", 0.99m, 7, 7.7m, includesTax: i % 2 == 0)).ToList();
        var discount = CreateDiscount(-0.01m, DiscountValueType.FixedAmount, 0.01m);
        foreach (var mode in Enum.GetValues<OrderRoundingMode>())
        {
            var (invoice, _) = Charge([.. lines, discount], "GBP", mode, true, true, false, 0m, []);
            var shown = ShownLinePrices.For(invoice, Currencies);

            shown.Discount.ShouldBeGreaterThan(0m, mode.ToString());
            ShouldAddUp(shown, invoice, lines, [discount], mode.ToString());
        }
    }

    [Fact]
    public void ProductSavedWithoutItsTaxRate_IsStillShownWithoutTax()
    {
        // A product added to the order of an exempt buyer is saved with rate 0, though its price holds 20% tax.
        var (net, gross) = (CreateLine("NET", 100m, 1, 5m, includesTax: false), CreateLine("GROSS", 120m, 1, 20m, includesTax: true));
        var (invoice, homeRates) = Charge([net, gross], "GBP", OrderRoundingMode.Default, true, true, false, 0m, []);
        gross.TaxRate = 0m;

        ShouldBeWithoutTax(ShownLinePrices.For(invoice, Currencies));
        InvoiceHomeTaxRates.Save(invoice, homeRates, isTaxTakenOut: true);
        ShouldBeWithoutTax(ShownLinePrices.For(invoice, Currencies));

        void ShouldBeWithoutTax(ShownLinePrices shown) =>
            new[] { shown.LineTotal(net), shown.LineTotal(gross), shown.SubTotal, shown.Discount }.ShouldBe([100m, 100m, 200m, 0m]);
    }

    [Fact]
    public void ShippingDiscount_IsNotTakenOffTheGoods()
    {
        // Free delivery of 5.00 with a stored value of 8.00, next to 10% off the goods
        var line = CreateLine("A", 120m, 1, 20m, includesTax: true);
        var percentage = CreateDiscount(0m, DiscountValueType.Percentage, 10m);
        var freeDelivery = CreateDiscount(-8m, DiscountValueType.FixedAmount, 8m);
        freeDelivery.ExtendedData[Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping);
        var (invoice, _) = Charge([line, percentage, freeDelivery], "GBP", OrderRoundingMode.Default, true, true, false, 5m, []);

        var shown = ShownLinePrices.For(invoice, Currencies);

        shown.LineTotal(line).ShouldBe(100m);
        shown.SubTotal.ShouldBe(100m);
        shown.Discount.ShouldBe(15m);
        invoice.Total.ShouldBe(90m);
    }

    [Fact]
    public void ImportedInvoiceWithTotalsThatDoNotFollowFromItsLines_IsShownAsStored()
    {
        var line = CreateLine("A", 120m, 1, 20m, includesTax: true);
        var invoice = new Invoice
        {
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            SubTotal = 120m,
            Discount = 0m,
            AdjustedSubTotal = 11m,
            Total = 11m,
            Orders = [new Order { LineItems = [line] }]
        };
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;

        var shown = ShownLinePrices.For(invoice, Currencies);

        (shown.LineTotal(line), shown.SubTotal, shown.Discount).ShouldBe((120m, 120m, 0m));
    }

    private static void ShouldAddUp(ShownLinePrices shown, Invoice invoice, List<LineItem> lines, List<LineItem> discounts, string name)
    {
        var shipping = invoice.Orders!.Sum(o => o.ShippingCost);
        lines.Sum(shown.LineTotal).ShouldBe(shown.SubTotal, $"{name}: lines and subtotal");
        var charges = ShownInvoiceCharges.For(invoice, shown, Currencies);
        (shown.SubTotal - shown.Discount + charges.Shipping + charges.PaymentFee + (invoice.PricesIncludeTax ? 0m : invoice.Tax))
            .ShouldBe(invoice.Total, $"{name}: all and total");
        Math.Abs(charges.Shipping - shipping).ShouldBeLessThanOrEqualTo(invoice.Tax, name);
        (shown.Discount > 0m).ShouldBe(invoice.Discount > 0m, $"{name}: discount");
        if (shown.IsRestated && discounts.All(d => d.Amount != 0m))
        {
            var onDelivery = InvoiceTaxShippingHelper.ResolveNonProductDiscount(discounts, invoice.Discount, shipping);
            discounts.Where(d => !d.IsShippingDiscount())
                .Sum(d => Math.Abs(shown.DiscountAmount(d, d.Amount)))
                .ShouldBe(shown.Discount - onDelivery, $"{name}: discount lines");
        }
    }

    private static (Invoice Invoice, Dictionary<Guid, decimal> HomeRates) Charge(
        List<LineItem> lines,
        string currency,
        OrderRoundingMode mode,
        bool pricesIncludeTax,
        bool isTaxExempt,
        bool isDestinationTax,
        decimal shipping,
        Dictionary<Guid, decimal> homeRates,
        bool isShippingTaxed = false,
        bool shippingIncludesTax = false,
        decimal paymentFee = 0m)
    {
        if (homeRates.Count == 0)
        {
            homeRates = lines.Where(l => l.TaxGroupId.HasValue).GroupBy(l => l.TaxGroupId!.Value).ToDictionary(g => g.Key, g => g.First().TaxRate);
        }

        var result = Calculator.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = lines,
            CurrencyCode = currency,
            ShippingAmount = shipping,
            IsShippingTaxable = isShippingTaxed && !isTaxExempt,
            ShippingTaxRate = 20m,
            ShippingPricesIncludeTax = shippingIncludesTax,
            PaymentFeeAmount = paymentFee,
            IsPaymentFeeTaxable = !isTaxExempt,
            PaymentFeeTaxRate = 20m,
            IsTaxExempt = isTaxExempt,
            RoundingMode = mode,
            PricesIncludeTax = pricesIncludeTax,
            EnableCrossBorderDynamicVat = isDestinationTax,
            HomeTaxRatesByGroup = homeRates
        });
        var invoice = new Invoice
        {
            CurrencyCode = currency,
            PricesIncludeTax = pricesIncludeTax,
            SubTotal = result.SubTotal,
            Discount = result.Discount,
            AdjustedSubTotal = result.AdjustedSubTotal,
            Tax = result.Tax,
            PaymentFee = result.PaymentFee,
            Total = result.Total,
            Orders = [new Order { LineItems = lines, ShippingCost = result.Shipping }]
        };
        // As the checkout stores it
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = shippingIncludesTax;
        if (result.EffectiveShippingTaxRate is { } shippingTaxRate)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = shippingTaxRate;
        }

        if (isTaxExempt)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        }

        return (invoice, homeRates);
    }

    private static List<LineItem> CreateLines(Random random, decimal unit, int basis)
    {
        var lines = Enumerable.Range(0, random.Next(2, 6))
            .Select(i => CreateLine($"S{i}", random.Next(100, 20000) * unit, random.Next(1, 9), Rates[random.Next(3)], basis == 1 || (basis == 2 && (i == 0 || (i != 1 && random.Next(2) == 0)))))
            .ToList();
        if (random.Next(3) == 0)
        {
            var giftCard = CreateLine("GIFT", random.Next(100, 5000) * unit, 1, 0m, basis != 0);
            giftCard.LineItemType = LineItemType.GiftCard;
            giftCard.IsTaxable = false;
            lines.Add(giftCard);
        }

        return lines;
    }

    private static List<LineItem> CreateDiscounts(Random random, List<LineItem> lines, decimal unit, decimal shipping)
    {
        List<LineItem> discounts = [];
        if (random.Next(2) == 0)
        {
            var amount = random.Next(1, 90) * unit;
            discounts.Add(CreateDiscount(-amount, DiscountValueType.FixedAmount, amount));
        }

        if (random.Next(3) == 0)
        {
            var line = lines[0];
            var amount = Math.Max(unit, Currencies.Round(line.Amount * line.Quantity * 0.15m, unit switch { 1m => "JPY", 0.001m => "KWD", _ => "GBP" }));
            var linked = CreateDiscount(-amount, DiscountValueType.FixedAmount, amount);
            linked.DependantLineItemSku = line.Sku;
            linked.SetParentLineItemId(line.Id);
            discounts.Add(linked);
        }

        if (shipping > 0m && random.Next(3) == 0)
        {
            var freeDelivery = CreateDiscount(-shipping, DiscountValueType.FixedAmount, shipping);
            freeDelivery.ExtendedData[Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping);
            discounts.Add(freeDelivery);
        }

        return discounts;
    }

    /// <summary>
    /// An e-mail or webhook about one order holds only that order's lines. The whole invoice: 100 without tax and 120 with
    /// tax (20%), 10 off the first line, which is 12 with tax.
    /// </summary>
    [Theory]
    [InlineData(false, false, 120, -12)]
    [InlineData(true, false, 100, -10)]
    [InlineData(false, true, 120, -12)]
    [InlineData(true, true, 100, -10)]
    public void OneOrderOfSeveral_ShowsADiscountInTheTermsOfItsLine(bool isExempt, bool isGrossLine, int shownLine, int shownDiscount)
    {
        var line = CreateLine("A", isGrossLine ? 120m : 100m, quantity: 1, taxRate: 20m, includesTax: isGrossLine);
        var amount = isGrossLine ? 12m : 10m;
        var discount = CreateDiscount(-amount, DiscountValueType.FixedAmount, amount);
        discount.DependantLineItemSku = line.Sku;
        discount.SetParentLineItemId(line.Id);
        var invoice = CreatePartOfAnInvoice(isExempt, line, discount);

        var shown = ShownLinePrices.For(invoice, Currencies);

        shown.LineTotal(line).ShouldBe(shownLine);
        shown.DiscountAmount(discount, discount.Amount).ShouldBe(shownDiscount);
        shown.TotalAmount(discount).ShouldBe(shownDiscount);
    }

    [Theory]
    [InlineData(false, -12)]
    [InlineData(true, -10)]
    public void OneOrderOfSeveral_ShowsADiscountOnTheWholeOrderLikeTheInvoiceDoes(bool isExempt, int shownDiscount)
    {
        var discount = CreateDiscount(-12m, DiscountValueType.FixedAmount, 12m);
        var invoice = CreatePartOfAnInvoice(isExempt, CreateLine("A", 100m, quantity: 1, taxRate: 20m, includesTax: false), discount);

        var shown = ShownLinePrices.For(invoice, Currencies);

        shown.Discount.ShouldBe(-shownDiscount);
        shown.DiscountAmount(discount, discount.Amount).ShouldBe(shownDiscount);
    }

    private static Invoice CreatePartOfAnInvoice(bool isExempt, params List<LineItem> lines)
    {
        var invoice = new Invoice
        {
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            SubTotal = 240m,
            Discount = 12m,
            AdjustedSubTotal = isExempt ? 190m : 228m,
            Tax = isExempt ? 0m : 38m,
            Total = isExempt ? 190m : 228m,
            Orders = [new Order { LineItems = lines }]
        };
        if (isExempt)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        }

        return invoice;
    }

    private static LineItem CreateLine(string sku, decimal amount, int quantity, decimal taxRate, bool includesTax)
    {
        var line = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = sku,
            LineItemType = LineItemType.Product,
            Amount = amount,
            Quantity = quantity,
            IsTaxable = true,
            TaxRate = taxRate,
            TaxGroupId = Guid.NewGuid()
        };
        line.SetPricesIncludeTax(includesTax);
        return line;
    }

    private static LineItem CreateDiscount(decimal amount, DiscountValueType type, decimal value) => new()
    {
        Id = Guid.NewGuid(),
        Sku = $"D{Guid.NewGuid():N}",
        LineItemType = LineItemType.Discount,
        Quantity = 1,
        Amount = amount,
        ExtendedData = new Dictionary<string, object>
        {
            [Constants.ExtendedDataKeys.DiscountValueType] = type.ToString(),
            [Constants.ExtendedDataKeys.DiscountValue] = value
        }
    };

    private static string Describe(int number, Invoice invoice) =>
        $"#{number} subtotal {invoice.SubTotal} discount {invoice.Discount} adjusted {invoice.AdjustedSubTotal} tax {invoice.Tax} total {invoice.Total}: " +
        string.Join("; ", invoice.Orders!.SelectMany(o => o.LineItems!).Select(l => $"{l.LineItemType} {l.Quantity}x{l.Amount}@{l.TaxRate} gross={l.GetOwnPricesIncludeTax()}"));
}
