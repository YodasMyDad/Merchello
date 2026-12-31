using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// What a sale costs with the tax that a tax provider worked out. A basket and its order both use this, so the shopper is
/// charged what the checkout shows.
/// </summary>
internal sealed record ProviderTaxedSale
{
    /// <summary>All lines, with the tax rates of the provider.</summary>
    public required IReadOnlyCollection<LineItem> LineItems { get; init; }

    public required TaxCalculationResult ProviderTax { get; init; }

    public required decimal Shipping { get; init; }

    public required decimal TaxableShipping { get; init; }

    public required string CurrencyCode { get; init; }

    public required OrderRoundingMode RoundingMode { get; init; }

    public required bool PricesIncludeTax { get; init; }

    public required bool ShippingPricesIncludeTax { get; init; }

    public required bool IsTaxExempt { get; init; }

    /// <summary>
    /// Whether the home country's tax was taken out of the prices before the provider was asked: for an exempt buyer, and
    /// for a destination with its own tax.
    /// </summary>
    public required bool RemovesHomeTax { get; init; }

    public decimal? HomeTaxRate { get; init; }

    public IReadOnlyDictionary<Guid, decimal>? HomeTaxRatesByGroup { get; init; }

    /// <summary>The fee of the payment method, when the lines do not hold it.</summary>
    public decimal? PaymentFee { get; init; }

    /// <summary>The tax rate of <see cref="PaymentFee"/>, or 0.</summary>
    public decimal PaymentFeeTaxRate { get; init; }

    /// <summary>
    /// Adds everything up.
    /// </summary>
    public ProviderTaxedTotals Calculate(ILineItemService lineItemService, ICurrencyService currencyService)
    {
        // The provider's own tax for lines priced without it
        var charged = lineItemService.CalculateFromLineItems(CreateParameters(
            IsTaxExempt,
            providerTaxByLineItemId: IsTaxExempt ? null : ProviderLineTaxes.ByLineItemId(LineItems, ProviderTax.LineResults)));

        var tax = IsTaxExempt ? 0m : Round(ProviderTax.TotalTax);
        var shippingTax = IsTaxExempt ? 0m : Round(ProviderTax.ShippingTax);
        var lineTax = Math.Max(0m, Round(tax - shippingTax));
        var adjustedSubTotal = charged.AdjustedSubTotal;
        var netShipping = charged.NetShipping;
        if (!IsTaxExempt && RemovesHomeTax)
        {
            // The price without the home country's tax, plus the tax of the destination
            var withoutTax = lineItemService.CalculateFromLineItems(CreateParameters(isTaxExempt: true));
            adjustedSubTotal = PricesIncludeTax ? Round(withoutTax.AdjustedSubTotal + lineTax) : adjustedSubTotal;
            netShipping = ShippingPricesIncludeTax ? Round(Math.Max(0m, withoutTax.NetShipping + shippingTax)) : netShipping;
        }

        var addedTax = (PricesIncludeTax ? 0m : lineTax) + (ShippingPricesIncludeTax ? 0m : shippingTax);
        var feeTax = IsTaxExempt ? 0m : Round(charged.PaymentFee * (GetPaymentFeeTaxRate() / 100m));
        return new ProviderTaxedTotals
        {
            SubTotal = charged.SubTotal,
            Discount = charged.Discount,
            AdjustedSubTotal = adjustedSubTotal,
            Shipping = Round(netShipping + Math.Max(0m, charged.Shipping - charged.NetShipping)),
            NetShipping = netShipping,
            PaymentFee = charged.PaymentFee,
            PaymentFeeTax = feeTax,
            LineTax = lineTax,
            ShippingTax = shippingTax,
            Tax = Round(tax + feeTax),
            Total = Math.Max(0m, Round(adjustedSubTotal + addedTax + feeTax + netShipping + charged.PaymentFee))
        };

        decimal Round(decimal amount) => currencyService.Round(amount, CurrencyCode);
    }

    /// <summary>
    /// The total that a percentage fee of a payment method is taken of: with the provider's tax, but without the fee itself
    /// and without what price adjusters add or take off, as in a store without a tax provider.
    /// </summary>
    public decimal CalculateFeeBase(ILineItemService lineItemService, ICurrencyService currencyService)
    {
        var lines = LineItems.Where(li => li.LineItemType != LineItemType.PaymentFee).ToList();
        var total = (this with { LineItems = lines, PaymentFee = null }).Calculate(lineItemService, currencyService).Total;
        if (!lines.Any(li => li.IsPriceAdjustment()))
        {
            return total;
        }

        // The provider taxed everything together. Our own calculation, with its rates, tells what the adjustments cost.
        var goods = this with { LineItems = lines.Where(li => !li.IsPriceAdjustment()).ToList() };
        var adjustments = CalculateWithRates(this with { LineItems = lines }) - CalculateWithRates(goods);
        return Math.Max(0m, currencyService.Round(total - adjustments, CurrencyCode));

        decimal CalculateWithRates(ProviderTaxedSale sale) =>
            lineItemService.CalculateFromLineItems(
                sale.CreateParameters(IsTaxExempt, replacesHomeTax: RemovesHomeTax && !IsTaxExempt)).Total;
    }

    private decimal GetPaymentFeeTaxRate()
    {
        if (PaymentFee.HasValue)
        {
            return PaymentFeeTaxRate;
        }

        var fees = LineItems
            .Where(li => li.LineItemType == LineItemType.PaymentFee)
            .Select(li => (Amount: Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)), TaxRate: li.IsTaxable ? Math.Max(0m, li.TaxRate) : 0m))
            .ToList();
        var total = fees.Sum(fee => fee.Amount);
        return total > 0m ? fees.Sum(fee => fee.Amount * fee.TaxRate) / total : 0m;
    }

    private CalculateLineItemsParameters CreateParameters(
        bool isTaxExempt,
        bool replacesHomeTax = false,
        IReadOnlyDictionary<Guid, decimal>? providerTaxByLineItemId = null) => new()
    {
        LineItems = [.. LineItems],
        ShippingAmount = Shipping,
        TaxableShippingAmount = IsTaxExempt && !ShippingPricesIncludeTax ? 0m : TaxableShipping,
        CurrencyCode = CurrencyCode,
        IsShippingTaxable = false,
        ShippingTaxRate = 0m,
        IsTaxExempt = isTaxExempt,
        RoundingMode = RoundingMode,
        PaymentFeeAmount = PaymentFee,
        PricesIncludeTax = PricesIncludeTax,
        ShippingPricesIncludeTax = ShippingPricesIncludeTax,
        EnableCrossBorderDynamicVat = replacesHomeTax,
        HomeTaxRate = HomeTaxRate,
        HomeTaxRatesByGroup = HomeTaxRatesByGroup,
        ProviderTaxByLineItemId = providerTaxByLineItemId
    };
}
