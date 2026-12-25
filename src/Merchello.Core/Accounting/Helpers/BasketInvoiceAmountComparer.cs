using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Decides whether a basket still costs what its unpaid invoice charges.
/// The invoice remembers the basket it was made from, so a basket that did not change always matches. When it did
/// change, or the invoice was made by an earlier version, the amounts are compared. A foreign-currency invoice rounds
/// each unit price into the shopper's currency and is then converted back, so its store-currency amounts drift from the
/// basket by up to half a minor unit per rounded amount. Each amount is allowed exactly the drift its own roundings can
/// cause, and never more.
/// </summary>
internal static class BasketInvoiceAmountComparer
{
    private const decimal MaxTotalDifference = 0.02m;
    private const decimal MaxPaymentFeeDifference = 0.01m;
    private const decimal MatchingTaxRateDifference = 0.01m;
    private const decimal StoredRatePrecision = 0.00000001m;

    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    /// <summary>
    /// Records on a new invoice which basket it was made from. Not recorded when the basket's total was out of date, so
    /// a shopper is never charged a total that differs from the one shown by more than currency rounding.
    /// </summary>
    public static void RememberBasket(Basket basket, Invoice invoice)
    {
        var storeRounding = MinorUnit(invoice.StoreCurrencyCode) / 2m;
        var presentmentRounding = MinorUnit(invoice.CurrencyCode) / 2m;
        var perRounding = IsForeignCurrency(invoice, out var pricingExchangeRate)
            ? (presentmentRounding * pricingExchangeRate) + storeRounding
            : storeRounding;
        var sellable = basket.LineItems.Where(IsSellable).ToList();
        // Each unit price is rounded once; each line's amount, discount and tax, and each order's shipping, once more.
        var roundings = sellable.Sum(li => li.Quantity) + (3 * sellable.Count) + (invoice.Orders?.Count ?? 0) + 3;
        if (Math.Abs(basket.Total - (invoice.TotalInStoreCurrency ?? invoice.Total)) <= roundings * perRounding)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutBasketHash] = ComputeHash(basket, invoice);
        }
    }

    /// <summary>
    /// True when line prices, discount, shipping, tax, payment fee and total all agree.
    /// </summary>
    public static bool AmountsMatch(Basket basket, Invoice invoice)
    {
        if (IsUnchanged(basket, invoice))
        {
            return true;
        }

        var amounts = InvoiceAmounts.From(invoice);
        return IsForeignCurrency(invoice, out var pricingExchangeRate)
            ? ForeignAmountsMatch(basket, invoice, amounts, pricingExchangeRate)
            : SameCurrencyAmountsMatch(basket, invoice, amounts);
    }

    /// <summary>
    /// True when the payment fee and discount agree. Used for invoices that do not record a payment method.
    /// </summary>
    public static bool FeeAndDiscountMatch(Basket basket, Invoice invoice)
    {
        if (IsUnchanged(basket, invoice))
        {
            return true;
        }

        var amounts = InvoiceAmounts.From(invoice);
        var feeDifference = Math.Abs(amounts.PaymentFee - (basket.PaymentFee ?? 0m));
        var discountDifference = Math.Abs(amounts.Discount - basket.Discount);
        if (!IsForeignCurrency(invoice, out var pricingExchangeRate))
        {
            var minorUnit = MinorUnit(invoice.StoreCurrencyCode);
            return feeDifference <= Math.Min(MaxPaymentFeeDifference, minorUnit) &&
                   discountDifference <= Math.Min(MaxTotalDifference, 2m * minorUnit);
        }

        var drift = LineDrift.Measure(basket, invoice, pricingExchangeRate);
        return feeDifference <= PaymentFeeTolerance(basket, drift) &&
               discountDifference <= DiscountTolerance(basket, invoice, drift);
    }

    private static bool IsUnchanged(Basket basket, Invoice invoice) =>
        invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.CheckoutBasketHash, out var hash) &&
        string.Equals(hash.UnwrapJsonElement()?.ToString(), ComputeHash(basket, invoice), StringComparison.Ordinal);

    /// <summary>
    /// Hashes what the shopper chose, what the basket showed, and what the invoice charges. The invoice is included so
    /// that an invoice edited later no longer counts as made from this basket. The SKU of a discount line is left out
    /// because a discount code gets a new one each time the basket is calculated.
    /// </summary>
    private static string ComputeHash(Basket basket, Invoice invoice)
    {
        var invoiceLines = (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []);
        var parts = new List<string>
        {
            basket.Id.ToString("N"),
            Amounts(basket.SubTotal, basket.Discount, basket.Shipping, basket.Tax, basket.PaymentFee ?? 0m, basket.Total),
            string.Join(';', basket.LineItems.Select(HashPart).Order(StringComparer.Ordinal)),
            invoice.CurrencyCode ?? string.Empty,
            Amounts(invoice.SubTotal, invoice.Discount, (invoice.Orders ?? []).Sum(o => o.ShippingCost), invoice.Tax, invoice.PaymentFee ?? 0m, invoice.Total),
            string.Join(';', invoiceLines.Select(HashPart).Order(StringComparer.Ordinal))
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))));

        static string Amounts(params decimal[] amounts) =>
            string.Join(',', amounts.Select(a => a.ToString("F4", CultureInfo.InvariantCulture)));

        static string HashPart(LineItem line) => string.Create(
            CultureInfo.InvariantCulture,
            $"{line.LineItemType}:{line.ProductId:N}:{(line.LineItemType == LineItemType.Discount ? line.DependantLineItemSku : line.Sku)}:{line.Quantity}:{line.Amount:F4}:{line.PresentmentUnitPriceOverride:F4}:{line.GetOwnPricesIncludeTax()}");
    }

    private static bool SameCurrencyAmountsMatch(Basket basket, Invoice invoice, InvoiceAmounts amounts)
    {
        var minorUnit = MinorUnit(invoice.StoreCurrencyCode);
        var tolerance = Math.Min(MaxTotalDifference, 2m * minorUnit);
        return LineDrift.Measure(basket, invoice, pricingExchangeRate: 1m).PricesMatch &&
               Math.Abs(basket.Discount - amounts.Discount) <= tolerance &&
               Math.Abs(basket.Shipping - amounts.Shipping) <= tolerance &&
               Math.Abs(basket.Tax - amounts.Tax) <= tolerance &&
               Math.Abs(basket.Total - amounts.Total) <= tolerance &&
               Math.Abs((basket.PaymentFee ?? 0m) - amounts.PaymentFee) <= Math.Min(MaxPaymentFeeDifference, minorUnit);
    }

    private static bool ForeignAmountsMatch(Basket basket, Invoice invoice, InvoiceAmounts amounts, decimal pricingExchangeRate)
    {
        var drift = LineDrift.Measure(basket, invoice, pricingExchangeRate);
        if (!drift.PricesMatch)
        {
            return false;
        }

        var discountDifference = Math.Abs(basket.Discount - amounts.Discount);
        var shippingDifference = Math.Abs(basket.Shipping - amounts.Shipping);
        var taxDifference = Math.Abs(basket.Tax - amounts.Tax);
        var feeDifference = Math.Abs((basket.PaymentFee ?? 0m) - amounts.PaymentFee);

        var taxRoundings = drift.TaxRoundings + (basket.Shipping > 0m ? 1 : 0) + (basket.PaymentFee > 0m ? 1 : 0);
        if (discountDifference > DiscountTolerance(basket, invoice, drift) ||
            shippingDifference > drift.PerRounding * Math.Max(1, invoice.Orders?.Count ?? 0) ||
            taxDifference > drift.Tax + (taxRoundings * drift.PerRounding) + drift.StoreRounding ||
            feeDifference > PaymentFeeTolerance(basket, drift))
        {
            return false;
        }

        // Every part was checked above, so the total may differ only by what those parts differ.
        return Math.Abs(basket.Total - amounts.Total) <=
               drift.Lines + discountDifference + shippingDifference + taxDifference + feeDifference + drift.PerRounding;
    }

    private static decimal DiscountTolerance(Basket basket, Invoice invoice, LineDrift drift)
    {
        var discountLineCount = (invoice.Orders ?? [])
            .SelectMany(o => o.LineItems ?? [])
            .Count(li => li.LineItemType == LineItemType.Discount);
        var discountedShare = basket.SubTotal > 0m ? Math.Clamp(basket.Discount / basket.SubTotal, 0m, 1m) : 0m;
        // In a basket with both kinds of price, discounts include tax.
        var discountedDrift = basket.LineItems.HasMixedTaxBasis(basket.PricesIncludeTax) ? drift.Lines + drift.Tax : drift.Lines;
        return (discountedDrift * discountedShare) + (discountLineCount * drift.PerRounding) + drift.StoreRounding;
    }

    private static decimal PaymentFeeTolerance(Basket basket, LineDrift drift)
    {
        var feeShare = basket.Total > 0m ? Math.Clamp((basket.PaymentFee ?? 0m) / basket.Total, 0m, 1m) : 0m;
        return ((drift.Lines + drift.Tax) * feeShare) + drift.PerRounding;
    }

    private static bool IsForeignCurrency(Invoice invoice, out decimal pricingExchangeRate)
    {
        pricingExchangeRate = invoice.PricingExchangeRate ?? 0m;
        return pricingExchangeRate > 0m &&
               !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
               !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
               !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase);
    }

    private static decimal MinorUnit(string? currencyCode) =>
        Currencies.FromMinorUnits(1, currencyCode ?? string.Empty);

    private static bool IsSellable(LineItem lineItem) =>
        lineItem.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon;

    private static (LineItemType, Guid?, string) LineKey(LineItem lineItem) =>
        (lineItem.LineItemType, lineItem.ProductId, (lineItem.Sku ?? string.Empty).ToUpperInvariant());

    /// <summary>The invoice's amounts in store currency.</summary>
    private readonly record struct InvoiceAmounts(decimal Discount, decimal Shipping, decimal Tax, decimal PaymentFee, decimal Total)
    {
        public static InvoiceAmounts From(Invoice invoice)
        {
            var lineItems = (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []).ToList();
            return new InvoiceAmounts(
                // Discount lines hold what was entered; the invoice's own figure is what came off, as on the basket.
                invoice.DiscountInStoreCurrency ??
                    (IsForeignCurrency(invoice, out _) ? Math.Abs(SumInStoreCurrency(lineItems, LineItemType.Discount)) : invoice.Discount),
                (invoice.Orders ?? []).Sum(o => o.ShippingCostInStoreCurrency ?? o.ShippingCost),
                invoice.TaxInStoreCurrency ?? invoice.Tax,
                invoice.PaymentFeeInStoreCurrency ?? SumInStoreCurrency(lineItems, LineItemType.PaymentFee),
                invoice.TotalInStoreCurrency ?? invoice.Total);
        }

        private static decimal SumInStoreCurrency(List<LineItem> lineItems, LineItemType type) =>
            lineItems.Where(li => li.LineItemType == type).Sum(li => (li.AmountInStoreCurrency ?? li.Amount) * li.Quantity);
    }

    /// <summary>
    /// How far the invoice's lines moved from the basket's lines through currency rounding alone.
    /// </summary>
    private sealed record LineDrift(
        bool PricesMatch,
        decimal Lines,
        decimal Tax,
        int TaxRoundings,
        decimal PerRounding,
        decimal StoreRounding)
    {
        public static LineDrift Measure(Basket basket, Invoice invoice, decimal pricingExchangeRate)
        {
            var storeRounding = MinorUnit(invoice.StoreCurrencyCode) / 2m;
            var presentmentRounding = MinorUnit(invoice.CurrencyCode) / 2m;
            var perRounding = (presentmentRounding * pricingExchangeRate) + storeRounding;

            var invoiceLinesByKey = (invoice.Orders ?? [])
                .SelectMany(o => o.LineItems ?? [])
                .Where(IsSellable)
                .ToLookup(LineKey);

            var pricesMatch = true;
            var lines = 0m;
            var tax = 0m;
            var taxRoundings = 0;
            foreach (var group in basket.LineItems.Where(IsSellable).GroupBy(LineKey))
            {
                var invoiceLines = invoiceLinesByKey[group.Key].ToList();
                var quantity = group.Sum(li => li.Quantity);
                if (invoiceLines.Sum(li => li.Quantity) != quantity)
                {
                    pricesMatch = false;
                    continue;
                }

                // The invoice charges a fixed price as it is and rounds every other price to the shopper's currency once.
                var fixedPriceLines = group.Where(li => li.HasMatchingPresentmentOverride(invoice.CurrencyCode)).ToList();
                var convertedLines = group.Except(fixedPriceLines).ToList();
                var expected = fixedPriceLines.Sum(li => li.Quantity * li.PresentmentUnitPriceOverride!.Value) +
                               convertedLines.Sum(li => li.Quantity * li.Amount / pricingExchangeRate);
                var allowed = (convertedLines.Sum(li => li.Quantity) * presentmentRounding) + (Math.Abs(expected) * StoredRatePrecision / pricingExchangeRate);
                if (Math.Abs(invoiceLines.Sum(li => li.Quantity * li.Amount) - expected) > allowed)
                {
                    pricesMatch = false;
                    continue;
                }

                // The invoice converts its totals back as a whole and its lines one by one, so the larger drift counts.
                var basketAmount = group.Sum(li => li.Quantity * li.Amount);
                var linesInStoreCurrency = invoiceLines.Sum(li => li.Quantity * li.Amount) * pricingExchangeRate;
                var roundedLinesInStoreCurrency = invoiceLines.Sum(li => li.Quantity * (li.AmountInStoreCurrency ?? li.Amount * pricingExchangeRate));
                var groupDrift = Math.Max(Math.Abs(linesInStoreCurrency - basketAmount), Math.Abs(roundedLinesInStoreCurrency - basketAmount));
                var basketTaxRate = group.Max(li => li.IsTaxable ? li.TaxRate : 0m);
                var invoiceTaxRate = invoiceLines.Max(li => li.IsTaxable ? li.TaxRate : 0m);
                lines += groupDrift;
                tax += groupDrift * (Math.Max(basketTaxRate, invoiceTaxRate) / 100m);
                if (basketTaxRate > 0m || invoiceTaxRate > 0m)
                {
                    // Stores can round tax per unit. That is only allowed for while the rate itself is unchanged.
                    taxRoundings += Math.Abs(basketTaxRate - invoiceTaxRate) <= MatchingTaxRateDifference
                        ? quantity
                        : 1;
                }
            }

            return new LineDrift(pricesMatch, lines, tax, taxRoundings, perRounding, storeRounding);
        }
    }
}
