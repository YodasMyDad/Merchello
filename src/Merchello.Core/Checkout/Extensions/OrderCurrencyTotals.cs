using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// What a basket costs in the shopper's currency, worked out as the order does it: every price is converted and rounded
/// first, and then added up and taxed. The basket itself stays in store currency. Converting its total would give a cent
/// more or less than the order now and then, so the totals the shopper sees are these.
/// </summary>
internal sealed record OrderCurrencyTotals
{
    private const decimal MaxRateDifference = 0.000001m;

    public required string CurrencyCode { get; init; }

    /// <summary>From the shopper's currency to the store currency, as on the order.</summary>
    public required decimal PricingRate { get; init; }

    public required decimal SubTotal { get; init; }
    public required decimal Discount { get; init; }
    public required decimal AdjustedSubTotal { get; init; }
    public required decimal Shipping { get; init; }
    public required decimal Tax { get; init; }
    public required decimal PaymentFee { get; init; }
    public required decimal PaymentFeeTax { get; init; }
    public required decimal Total { get; init; }
    public decimal? ShippingTaxRate { get; init; }

    /// <summary>Kept, because a basket that is read again cannot tell it when none of its products is taxed.</summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>The amounts in store currency that these belong to. With any other amounts they are out of date.</summary>
    public required string StoreAmounts { get; init; }

    /// <summary>
    /// The lines as the order has them in another currency. Fixed prices of a price list are taken as they are.
    /// </summary>
    /// <param name="lineItems">The lines in store currency. They are not changed.</param>
    /// <param name="pricingRate">From the shopper's currency to the store currency.</param>
    /// <param name="currencyCode">The shopper's currency.</param>
    /// <param name="currencyService">Used to convert and round.</param>
    public static List<LineItem> ConvertLines(
        IEnumerable<LineItem> lineItems,
        decimal pricingRate,
        string currencyCode,
        ICurrencyService currencyService)
    {
        var factory = new LineItemFactory(currencyService);
        return lineItems.Select(line => line.LineItemType == LineItemType.Discount ? ConvertDiscount(line) : ConvertItem(line)).ToList();

        LineItem ConvertItem(LineItem line)
        {
            var unitPrice = line.HasMatchingPresentmentOverride(currencyCode)
                ? currencyService.Round(line.PresentmentUnitPriceOverride!.Value, currencyCode)
                : currencyService.ConvertToPresentmentCurrency(line.Amount, pricingRate, currencyCode);
            var copy = factory.CreateForOrder(line, line.Quantity, unitPrice, line.Cost);
            copy.Id = line.Id;
            copy.PriceListId = line.PriceListId;
            copy.PresentmentUnitPriceOverride = line.PresentmentUnitPriceOverride;
            return copy;
        }

        LineItem ConvertDiscount(LineItem line)
        {
            var valueType = line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var raw)
                ? raw.UnwrapJsonElement()?.ToString()
                : null;
            var isShareOfPrice = Is(DiscountValueType.Percentage) || Is(DiscountValueType.Free);
            var copy = factory.CreateDiscountForOrder(
                line,
                allocatedQuantity: 1,
                originalQuantity: 1,
                isShareOfPrice ? line.Amount : currencyService.ConvertToPresentmentCurrency(line.Amount, pricingRate, currencyCode),
                currencyCode);
            copy.Id = line.Id;
            if (Is(DiscountValueType.FixedAmount))
            {
                copy.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = Math.Abs(copy.Amount).ToString(CultureInfo.InvariantCulture);
            }

            return copy;

            bool Is(DiscountValueType type) => string.Equals(valueType, type.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The basket as the shopper pays it, with the context to show it in: a copy in the currency of its order, so nothing
    /// is converted any more. Null when the basket is shown in store currency, or in a currency it was not calculated in.
    /// </summary>
    public static (Basket Basket, StorefrontDisplayContext Context)? ForDisplay(
        Basket basket,
        StorefrontDisplayContext context,
        ICurrencyService currencyService)
    {
        if (QuoteTax.ForDisplay(basket, context) is { } quote)
        {
            return quote;
        }

        return !string.Equals(context.StoreCurrencyCode, context.CurrencyCode, StringComparison.OrdinalIgnoreCase) &&
               context.ExchangeRate > 0m &&
               InOrderCurrency(basket, context.CurrencyCode, 1m / context.ExchangeRate, currencyService) is { } shown
            ? (shown, context with { ExchangeRate = 1m, StoreCurrencyCode = shown.Currency! })
            : null;
    }

    /// <summary>
    /// A copy of the basket with the amounts of its order, or null when it was not calculated in this currency at this rate.
    /// </summary>
    /// <param name="basket">The basket in store currency. It is not changed.</param>
    /// <param name="currencyCode">The shopper's currency.</param>
    /// <param name="pricingRate">From the shopper's currency to the store currency.</param>
    /// <param name="currencyService">Used to convert and round.</param>
    public static Basket? InOrderCurrency(Basket basket, string currencyCode, decimal pricingRate, ICurrencyService currencyService)
    {
        if (Read(basket) is not { } totals ||
            !string.Equals(totals.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase) ||
            Math.Abs((totals.PricingRate / pricingRate) - 1m) > MaxRateDifference ||
            totals.StoreAmounts != DescribeStoreAmounts(basket))
        {
            return null;
        }

        var shown = QuotedBasket.CopyWithoutTerms(basket);
        var data = shown.GetProtectedExtendedData();
        data.Remove(Constants.ExtendedDataKeys.OrderCurrencyTotals);
        data.Remove(Constants.ExtendedDataKeys.PaymentFeeTax);
        shown.SetProtectedExtendedData(data);
        shown.MarketId = basket.MarketId;
        shown.IsTaxExempt = totals.IsTaxExempt;
        shown.SubTotal = totals.SubTotal;
        shown.Discount = totals.Discount;
        shown.AdjustedSubTotal = totals.AdjustedSubTotal;
        shown.Shipping = totals.Shipping;
        shown.Tax = totals.Tax;
        shown.PaymentFee = totals.PaymentFee > 0m ? totals.PaymentFee : null;
        shown.PaymentFeeTax = totals.PaymentFeeTax;
        shown.Total = totals.Total;
        shown.EffectiveShippingTaxRate = totals.ShippingTaxRate;
        shown.AppliedPriceAdjustments = ShownPriceAdjustments.Read(basket) is { } adjustments
            ? adjustments.PriceAdjustments.Concat(adjustments.AmountAdjustments).Select(ConvertAdjustment).ToList()
            : [];
        shown.LineItems = ConvertLines(basket.LineItems, totals.PricingRate, totals.CurrencyCode, currencyService);
        shown.Currency = totals.CurrencyCode;
        return shown;

        PriceAdjustment ConvertAdjustment(PriceAdjustment adjustment) => new()
        {
            AdjusterAlias = adjustment.AdjusterAlias,
            Name = adjustment.Name,
            Amount = currencyService.ConvertToPresentmentCurrency(adjustment.Amount, totals.PricingRate, totals.CurrencyCode),
            LineItemId = adjustment.LineItemId,
            IsTaxable = adjustment.IsTaxable,
            IsPostTax = adjustment.IsPostTax,
            Metadata = adjustment.Metadata
        };
    }

    /// <summary>Remembers these totals with the basket.</summary>
    public void Save(Dictionary<string, string> protectedData) =>
        protectedData[Constants.ExtendedDataKeys.OrderCurrencyTotals] = JsonSerializer.Serialize(this);

    public static string DescribeStoreAmounts(Basket basket) =>
        string.Join('|', new[] { basket.SubTotal, basket.Discount, basket.Shipping, basket.Tax, basket.PaymentFee ?? 0m, basket.Total }
            .Select(amount => amount.ToString("0.####", CultureInfo.InvariantCulture)));

    private static OrderCurrencyTotals? Read(Basket basket)
    {
        if (!basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.OrderCurrencyTotals, out var json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OrderCurrencyTotals>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
