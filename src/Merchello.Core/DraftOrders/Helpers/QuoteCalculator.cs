using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// Works out the amounts of a draft order the same way as checkout, so the quote, the order that staff make from it and
/// the order the buyer pays are equal.
/// </summary>
internal static class QuoteCalculator
{
    /// <summary>
    /// Works out the amounts and tax rates of a draft order that staff save, and puts them in it. A rate that staff typed
    /// themselves stays, see <see cref="DraftLineFacts.SetTypedRate"/>. When a tax provider is active it is asked, so call
    /// this outside any EFCoreScope.
    /// </summary>
    /// <param name="shippingPricesIncludeTax">Whether the delivery charge includes tax, or null for the setting of the store.</param>
    public static async Task CalculateNewAsync(
        DraftOrder draft,
        bool? shippingPricesIncludeTax,
        MerchelloSettings settings,
        IBasketCalculationService baskets,
        LineItemFactory lineItems,
        CancellationToken ct)
    {
        QuoteBasis.Set(draft, null);
        var quote = QuoteTerms.From(draft, settings);
        quote = quote with { ShippingPricesIncludeTax = shippingPricesIncludeTax ?? quote.ShippingPricesIncludeTax };
        var typedRates = draft.LineItems
            .Where(line => line.IsTaxable && DraftLineFacts.GetTypedRate(line).HasValue)
            .ToDictionary(line => line.Id, line => DraftLineFacts.GetTypedRate(line)!.Value);
        var calculation = new QuoteCalculation { IsNew = true, TypedRates = typedRates };
        var basket = await CalculateAsync(draft, quote, calculation, baskets, lineItems, ct);
        var amounts = QuotedBasket.GetTerms(basket)!.Payable!;
        (draft.SubTotal, draft.Tax, draft.Total) = (amounts.SubTotal, amounts.Tax, amounts.Total);
        var isFromProvider = calculation.ProviderAnswer is { ProviderResult.Success: true };
        if (!draft.TaxExempt)
        {
            foreach (var line in draft.LineItems)
            {
                line.TaxRate = basket.LineItems.Single(x => x.Id == line.Id).TaxRate;
                if (!typedRates.ContainsKey(line.Id) && (isFromProvider || line.TaxGroupId.HasValue))
                {
                    DraftLineFacts.SetRateSource(line, isFromProvider ? DraftTaxRateSource.Provider : DraftTaxRateSource.TaxGroup);
                }
            }
        }

        QuoteBasis.Set(draft, new QuoteBasis
        {
            CountryCode = quote.CountryCode,
            RegionCode = quote.RegionCode,
            ShippingPricesIncludeTax = quote.ShippingPricesIncludeTax,
            ShippingTaxRate = amounts.ShippingTaxRate,
            ReplacesHomeTax = settings.ReplacesHomeTax(quote.CountryCode),
            IsTaxEstimated = calculation.ProviderAnswer is { UseCentralizedCalculation: true, IsEstimated: true }
        });
    }

    /// <summary>
    /// Works out what an order made from the quote contains. Tax and total are always the quoted ones. When a tax provider
    /// is active it is told about the sale, so call this outside any EFCoreScope.
    /// </summary>
    public static async Task<(QuoteTerms Quote, QuoteCalculation Calculation)> CalculateOrderAsync(
        DraftOrder draft,
        string? taxExemptionNumber,
        MerchelloSettings settings,
        IBasketCalculationService baskets,
        LineItemFactory lineItems,
        CancellationToken ct)
    {
        var quote = QuoteTerms.From(draft, settings);
        var calculation = new QuoteCalculation { SaleReference = $"DRAFT-{draft.Id:N}", TaxExemptionNumber = taxExemptionNumber };
        var basket = await CalculateAsync(draft, quote, calculation, baskets, lineItems, ct);
        return (QuotedBasket.GetTerms(basket)!, calculation);
    }

    /// <summary>The lines of a draft order as they are calculated, in the currency of the quote.</summary>
    public static List<LineItem> CreateLines(DraftOrder draft)
    {
        var lines = draft.LineItems
            .OrderBy(line => line.SortOrder)
            .Select(line =>
            {
                var copy = LineItemFactory.CreateCustomLineItem(
                    Guid.Empty,
                    line.Name,
                    line.Sku ?? $"DRAFT-{line.SortOrder + 1}",
                    line.UnitPrice,
                    line.Cost,
                    line.Quantity,
                    line.IsTaxable,
                    line.TaxRate);
                copy.Id = line.Id;
                copy.ProductId = line.ProductId;
                copy.LineItemType = line.LineItemType;
                copy.TaxGroupId = line.TaxGroupId;
                copy.CopyPricesIncludeTaxFrom(line);
                return copy;
            })
            .ToList();
        DraftAddons.Link(draft, lines.ToDictionary(line => line.Id));
        return lines;
    }

    private static async Task<Basket> CalculateAsync(
        DraftOrder draft,
        QuoteTerms quote,
        QuoteCalculation calculation,
        IBasketCalculationService baskets,
        LineItemFactory lineItems,
        CancellationToken ct)
    {
        var basket = new BasketFactory().Create(draft.CustomerId, draft.CurrencyCode, draft.CurrencySymbol);
        basket.BillingAddress = QuoteBuyer.Copy(draft.BillingAddress);
        basket.ShippingAddress = quote.GetDelivery(draft);
        basket.SetProtectedExtendedData(new Dictionary<string, string>
        {
            [Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString(),
            [Constants.ExtendedDataKeys.IsTaxExempt] = draft.TaxExempt ? "true" : "false"
        });
        QuotedBasket.SetTerms(basket, quote);
        basket.LineItems = CreateLines(draft);
        if (draft.DiscountAmount > 0m)
        {
            basket.LineItems.Add(lineItems.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Draft Discount",
                QuotedBasket.GetDiscountSku(draft.DraftNumber),
                -draft.DiscountAmount));
        }

        await baskets.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = quote.CountryCode,
                RegionCode = quote.RegionCode,
                QuoteCalculation = calculation
            },
            ct);
        calculation.Lines = basket.LineItems;
        return basket;
    }
}
