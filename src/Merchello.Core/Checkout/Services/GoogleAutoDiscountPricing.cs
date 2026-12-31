using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Brings a line down to the price Google signed, and never below it. A line that is already at or below that price gets
/// no Google discount.
/// </summary>
internal sealed class GoogleAutoDiscountPricing(
    ILineItemService lineItemService,
    IExchangeRateCache? exchangeRateCache,
    ICurrencyService? currencyService,
    IStorefrontContextService? storefrontContext,
    string storeCurrencyCode,
    bool displayPricesIncTax)
{
    /// <summary>
    /// The price of this many pieces, divided by it, is the price of one without the rounding of a single piece.
    /// </summary>
    private const int ManyPieces = 10_000;

    /// <summary>
    /// True when the line's Google discount is worked out again after every price change.
    /// </summary>
    public static bool FollowsPrice(LineItem lineItem) => ReadTerms(lineItem) != null;

    public static void RemoveTerms(Basket basket, LineItem discountLine)
    {
        if (IsGoogleDiscount(discountLine) && FindProductLine(basket, discountLine) is { } product)
        {
            product.ExtendedData.Remove(Constants.ExtendedDataKeys.GoogleAutoDiscountTerms);
        }
    }

    /// <summary>
    /// Works every Google discount in the basket out again. Returns true when one changed.
    /// </summary>
    public async Task<bool> RefreshAsync(Basket basket, CancellationToken ct)
    {
        // Merging a guest basket can move a discount to a line that does not know the terms yet
        foreach (var discount in basket.LineItems.Where(IsGoogleDiscount))
        {
            if (ReadTerms(discount) is { } terms &&
                FindProductLine(basket, discount) is { } product &&
                ReadTerms(product) == null)
            {
                SaveTerms(product, terms);
            }
        }

        var changed = false;
        foreach (var lineItem in basket.LineItems.Where(li => li.LineItemType != LineItemType.Discount && FollowsPrice(li)).ToList())
        {
            changed |= (await ApplyAsync(basket, lineItem, ReadTerms(lineItem)!, ct)).Changed;
        }

        return changed;
    }

    public async Task<(bool Changed, string? Error)> ApplyAsync(
        Basket basket,
        LineItem lineItem,
        GoogleAutoDiscountTerms terms,
        CancellationToken ct)
    {
        SaveTerms(lineItem, terms);

        var percentage = await GetPercentageAsync(basket, lineItem, terms, ct);
        var existing = basket.LineItems.Where(li => IsGoogleDiscount(li) && FindProductLine(basket, li) == lineItem).ToList();
        if (percentage <= 0m ? existing.Count == 0 : existing.Count == 1 && IsSameDiscount(existing[0], percentage, terms))
        {
            return (false, null);
        }

        foreach (var discount in existing)
        {
            basket.LineItems.Remove(discount);
        }

        if (percentage <= 0m)
        {
            return (true, null);
        }

        var errors = lineItemService.AddDiscountLineItem(new AddDiscountLineItemParameters
        {
            LineItems = basket.LineItems,
            Amount = percentage,
            DiscountValueType = DiscountValueType.Percentage,
            CurrencyCode = storeCurrencyCode,
            LinkedSku = lineItem.Sku,
            ParentLineItemId = lineItem.Id,
            Name = $"Google Discount ({Math.Max(1m, Math.Round(percentage, MidpointRounding.AwayFromZero)):0}% off)",
            Reason = "Google automatic discount",
            ExtendedData = new Dictionary<string, string>
            {
                [Constants.ExtendedDataKeys.IsGoogleAutoDiscount] = "true",
                [Constants.ExtendedDataKeys.GoogleAutoDiscountOfferId] = terms.OfferId,
                [Constants.ExtendedDataKeys.GoogleAutoDiscountCode] = terms.DiscountCode,
                [Constants.ExtendedDataKeys.GoogleAutoDiscountTerms] = JsonSerializer.Serialize(terms)
            }
        });

        return (true, errors.FirstOrDefault());
    }

    private async Task<decimal> GetPercentageAsync(Basket basket, LineItem lineItem, GoogleAutoDiscountTerms terms, CancellationToken ct)
    {
        if (lineItem.Amount <= 0m)
        {
            return 0m;
        }

        if (terms.Price is not > 0m || await GetShopperPriceAsync(basket, lineItem, terms.CurrencyCode, ct) is not { } shopperPrice)
        {
            return Math.Clamp(terms.Percentage, 0, 100);
        }

        if (terms.Price.Value >= shopperPrice)
        {
            return 0m;
        }

        var percentage = Math.Round((shopperPrice - terms.Price.Value) / shopperPrice * 100m, 6, MidpointRounding.AwayFromZero);
        var saving = lineItem.Amount * Math.Max(1, lineItem.Quantity) * (percentage / 100m);
        return Round(saving) > 0m ? percentage : 0m;
    }

    /// <summary>
    /// The shop's own price of one piece in the currency Google signed, as this shopper sees it on the product page: with
    /// the tax of their country when the store shows prices with tax. Null when there is no exchange rate.
    /// </summary>
    private async Task<decimal?> GetShopperPriceAsync(Basket basket, LineItem lineItem, string? signedCurrencyCode, CancellationToken ct)
    {
        if (currencyService == null)
        {
            return null;
        }

        var currencyCode = string.IsNullOrWhiteSpace(signedCurrencyCode) ? storeCurrencyCode : signedCurrencyCode.Trim().ToUpperInvariant();
        var exchangeRate = 1m;
        if (!string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            !lineItem.HasMatchingPresentmentOverride(currencyCode))
        {
            var toStoreRate = exchangeRateCache != null ? await exchangeRateCache.GetRateAsync(currencyCode, storeCurrencyCode, ct) : null;
            if (toStoreRate is not > 0m)
            {
                return null;
            }

            // The order divides by this rate too
            exchangeRate = 1m / toStoreRate.Value;
        }

        var shopper = await GetShopperContextAsync(basket, ct);
        return lineItem.GetDisplayPrice(ManyPieces, shopper with { CurrencyCode = currencyCode, ExchangeRate = exchangeRate }, currencyService) / ManyPieces;
    }

    private async Task<StorefrontDisplayContext> GetShopperContextAsync(Basket basket, CancellationToken ct)
    {
        var address = basket.ShippingAddress;
        return storefrontContext != null &&
               await storefrontContext.GetDisplayContextForLocationAsync(address?.CountryCode ?? string.Empty, address?.CountyState?.RegionCode, ct) is { } context
            ? context
            : new StorefrontDisplayContext(
                storeCurrencyCode,
                string.Empty,
                2,
                1m,
                storeCurrencyCode,
                displayPricesIncTax || basket.PricesIncludeTax,
                address?.CountryCode ?? string.Empty,
                address?.CountyState?.RegionCode)
            {
                CatalogPricesIncludeTax = basket.PricesIncludeTax
            };
    }

    private decimal Round(decimal amount) =>
        currencyService?.Round(amount, storeCurrencyCode) ?? Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    private static bool IsSameDiscount(LineItem discount, decimal percentage, GoogleAutoDiscountTerms terms) =>
        discount.Amount == -percentage && ReadTerms(discount) == terms;

    private static bool IsGoogleDiscount(LineItem lineItem) =>
        lineItem.LineItemType == LineItemType.Discount &&
        lineItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsGoogleAutoDiscount);

    private static LineItem? FindProductLine(Basket basket, LineItem discount)
    {
        var parentId = discount.GetParentLineItemId();
        return basket.LineItems.FirstOrDefault(li =>
            li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
            (parentId.HasValue
                ? li.Id == parentId.Value
                : !string.IsNullOrEmpty(li.Sku) &&
                  string.Equals(li.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase)));
    }

    private static void SaveTerms(LineItem lineItem, GoogleAutoDiscountTerms terms) =>
        lineItem.ExtendedData[Constants.ExtendedDataKeys.GoogleAutoDiscountTerms] = JsonSerializer.Serialize(terms);

    private static GoogleAutoDiscountTerms? ReadTerms(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.GoogleAutoDiscountTerms, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<GoogleAutoDiscountTerms>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
