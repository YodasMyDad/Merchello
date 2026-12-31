using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Which market a basket is priced for, and when a frozen price has to be worked out again.
/// </summary>
public partial class CheckoutService
{
    private const int PricedForAnotherMarket = 0;

    /// <summary>
    /// Prices the basket for the country the shopper chose in the storefront, when the basket has no country yet.
    /// The product pages already show the prices of that country.
    /// </summary>
    private async Task UseShopperCountryAsync(Basket basket, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
        {
            return;
        }

        var (countryCode, regionCode) = ShopperCountry.Read(httpContextAccessor.HttpContext, storeContext);
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return;
        }

        var countries = await _locationsService.GetAvailableCountriesAsync(
            new Warehouses.Services.Parameters.GetAvailableCountriesParameters(),
            ct);
        var country = countries.FirstOrDefault(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase));
        if (country == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(regionCode))
        {
            var regions = await _locationsService.GetAvailableRegionsAsync(
                new Warehouses.Services.Parameters.GetAvailableRegionsParameters { CountryCode = country.Code },
                ct);
            basket.ShippingAddress.CountyState.RegionCode = regions
                .FirstOrDefault(r => r.RegionCode.Equals(regionCode, StringComparison.OrdinalIgnoreCase))?.RegionCode;
        }

        await RefreshBasketMarketPricingAsync(basket, country.Code, currencyCode: null, ct);
    }

    private async Task<ResolvedProductPrice> ResolveLinePriceAsync(
        Basket basket,
        LineItem lineItem,
        Product? product,
        int quantity,
        string? countryCode,
        bool forceCountryResolution,
        CancellationToken ct)
    {
        var effectiveSettings = await GetEffectiveSettingsAsync(ct);
        var salePricing = product?.GetEffectiveSalePricing();
        // A member who only has the link of an agent's checkout open does not bring their own prices into it
        var isForeignMember = !basket.CustomerId.HasValue && AgentBasket.IsAgentBasket(basket);
        var (segmentIds, memberGroupKeys, memberGroupNames) = isForeignMember
            ? (null, null, null)
            : await ResolvePricingAudienceAsync(basket.CustomerId, ct);

        return await ResolveUnitPriceCoreAsync(
            lineItem.ProductId!.Value,
            lineItem.Sku ?? product?.Sku,
            salePricing?.EffectivePrice ?? lineItem.Amount,
            salePricing?.CompareAtPrice,
            effectiveSettings.StoreCurrencyCode,
            string.IsNullOrWhiteSpace(basket.Currency) ? effectiveSettings.StoreCurrencyCode : basket.Currency,
            quantity,
            countryCode,
            forceCountryResolution && !string.IsNullOrWhiteSpace(countryCode) ? null : basket.MarketId,
            segmentIds,
            memberGroupKeys,
            memberGroupNames,
            effectiveSettings.PricesIncludeTax,
            CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(lineItem.CustomPropertiesJson),
            ct);
    }

    /// <summary>
    /// A frozen price holds for the quantity it was given for, and more. With fewer pieces the line gets today's price,
    /// and a lower price for more pieces counts too. Both are frozen for the time that was left.
    /// </summary>
    private async Task RepriceFrozenLineForQuantityAsync(
        Basket basket,
        LineItem lineItem,
        int previousQuantity,
        Product? product,
        string? countryCode,
        CancellationToken ct)
    {
        if (product == null ||
            lineItem.Quantity == previousQuantity ||
            (priceResolutionService == null && productPricingResolver == null))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(countryCode))
        {
            countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : (await GetEffectiveSettingsAsync(ct)).DefaultShippingCountry;
        }

        var fromQuantity = lineItem.GetPriceFromQuantity();
        if (previousQuantity != PricedForAnotherMarket && (fromQuantity == null || lineItem.Quantity >= fromQuantity))
        {
            if (fromQuantity != null && lineItem.Quantity < previousQuantity)
            {
                return;
            }

            var before = await ResolveLinePriceAsync(
                basket, lineItem, product, previousQuantity, countryCode, forceCountryResolution: false, ct);
            var after = await ResolveLinePriceAsync(
                basket, lineItem, product, lineItem.Quantity, countryCode, forceCountryResolution: false, ct);
            if (before.UnitPrice == after.UnitPrice &&
                before.PricesIncludeTax == after.PricesIncludeTax &&
                string.Equals(before.CurrencyCode, after.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (lineItem.Quantity > previousQuantity && !await IsCheaperTodayAsync(basket, lineItem, product, countryCode, ct))
            {
                return;
            }
        }

        var frozenAtUtc = lineItem.PriceFrozenAtUtc;
        lineItem.FrozenUnitPrice = null;
        lineItem.PriceFrozenAtUtc = null;
        lineItem.Amount = product.GetEffectiveSalePricing().EffectivePrice;
        await ApplyResolvedUnitPriceAsync(basket, lineItem, product, countryCode, ct, isRefresh: true);
        priceFreezerService?.FreezePrice(lineItem, lineItem.Amount, frozenAtUtc);
    }

    private async Task<bool> IsCheaperTodayAsync(Basket basket, LineItem frozenLine, Product product, string? countryCode, CancellationToken ct)
    {
        var today = lineItemFactory.CloneForBasketAdd(frozenLine, frozenLine.Quantity);
        today.PresentmentUnitPriceOverride = null;
        today.Amount = product.GetEffectiveSalePricing().EffectivePrice;
        await ApplyResolvedUnitPriceAsync(basket, today, product, countryCode, ct, deferBasketContextUpdate: true);

        // The fixed prices themselves, when both have one: the frozen amount in store currency has an older exchange rate
        var hasFixedPrices = today.HasMatchingPresentmentOverride(basket.Currency) && frozenLine.HasMatchingPresentmentOverride(basket.Currency);
        return InBasketTerms(today) < InBasketTerms(frozenLine);

        decimal InBasketTerms(LineItem line) => line.ToContainerAmount(
            hasFixedPrices ? line.PresentmentUnitPriceOverride!.Value : line.Amount,
            containerPricesIncludeTax: true);
    }

    /// <summary>
    /// The frozen lines of both baskets, before a guest's basket goes into the customer's own. A line of the guest that
    /// was priced for another country or currency has <see cref="PricedForAnotherMarket"/> as its quantity.
    /// </summary>
    /// <param name="memberPriceListIds">Price lists that the shopper of the first basket may not have a right to.</param>
    private static Dictionary<Guid, int> RememberFrozenLines(
        Basket customerBasket,
        Basket guestBasket,
        MerchelloSettings settings,
        IReadOnlySet<Guid>? memberPriceListIds = null)
    {
        var isSameMarket =
            customerBasket.MarketId == guestBasket.MarketId &&
            settings.IsSameCurrency(customerBasket.Currency, guestBasket.Currency) &&
            settings.IsSameCountry(customerBasket.ShippingAddress?.CountryCode, guestBasket.ShippingAddress?.CountryCode);

        var quantities = customerBasket.LineItems
            .Where(IsFrozenProduct)
            .ToDictionary(li => li.Id, li => li.Quantity);
        foreach (var lineItem in guestBasket.LineItems.Where(IsFrozenProduct))
        {
            var isMemberPrice = lineItem.PriceListId is { } priceListId && memberPriceListIds?.Contains(priceListId) == true;
            quantities.TryAdd(lineItem.Id, isSameMarket && !isMemberPrice ? lineItem.Quantity : PricedForAnotherMarket);
        }

        return quantities;
    }

    /// <summary>
    /// The price lists of these lines that are only for a customer segment or a member group. Somebody else who opens
    /// the customer's recovery link gets a copy of the items, but not those prices.
    /// </summary>
    private async Task<HashSet<Guid>> GetMemberPriceListIdsAsync(Basket basket, CancellationToken ct)
    {
        var ids = basket.LineItems.Where(IsFrozenProduct).Select(li => li.PriceListId).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var memberPriceListIds = await scope.ExecuteWithContextAsync(async db => await db.PriceListAssignments
            .AsNoTracking()
            .Where(a => ids.Contains(a.PriceListId) && a.AssignmentType != PriceListAssignmentType.Market)
            .Select(a => a.PriceListId)
            .ToListAsync(ct));
        scope.Complete();
        return [.. memberPriceListIds];
    }

    /// <inheritdoc />
    public Task RepriceFrozenLineItemAsync(
        Basket basket,
        LineItem lineItem,
        int previousQuantity,
        Product? product,
        string? countryCode,
        CancellationToken cancellationToken = default) =>
        RepriceFrozenLineForQuantityAsync(basket, lineItem, previousQuantity, product, countryCode, cancellationToken);

    private async Task RepriceMergedFrozenLinesAsync(
        Basket basket,
        Dictionary<Guid, int> frozenBeforeMerge,
        string? countryCode,
        CancellationToken ct)
    {
        var lines = basket.LineItems
            .Where(li => IsFrozenProduct(li) &&
                         frozenBeforeMerge.TryGetValue(li.Id, out var quantity) &&
                         quantity != li.Quantity)
            .ToList();
        if (lines.Count == 0)
        {
            return;
        }

        var products = (await productService.GetVariantsByIds(lines.Select(li => li.ProductId!.Value).Distinct().ToList(), ct))
            .ToDictionary(p => p.Id);
        foreach (var lineItem in lines)
        {
            await RepriceFrozenLineForQuantityAsync(
                basket,
                lineItem,
                frozenBeforeMerge[lineItem.Id],
                products.GetValueOrDefault(lineItem.ProductId!.Value),
                countryCode,
                ct);
        }
    }

    private static List<ThawedLine> ThawLines(Basket basket)
    {
        List<ThawedLine> thawed = [];
        foreach (var lineItem in basket.LineItems.Where(IsFrozenProduct))
        {
            thawed.Add(new ThawedLine(lineItem, lineItem.FrozenUnitPrice!.Value, lineItem.PriceFrozenAtUtc));
            lineItem.FrozenUnitPrice = null;
            lineItem.PriceFrozenAtUtc = null;
        }

        return thawed;
    }

    /// <summary>
    /// Freezes the new prices. A line whose product no longer exists has no new price and keeps its old one.
    /// </summary>
    private async Task FreezeLinesAgainAsync(
        List<ThawedLine> thawedLines,
        IReadOnlyCollection<Guid> repricedProductIds,
        CancellationToken ct)
    {
        if (priceFreezerService == null || !(await GetEffectiveSettingsAsync(ct)).FreezeBasketPrices)
        {
            return;
        }

        foreach (var (lineItem, price, frozenAtUtc) in thawedLines)
        {
            if (repricedProductIds.Contains(lineItem.ProductId!.Value))
            {
                priceFreezerService.FreezePrice(lineItem, lineItem.Amount);
            }
            else
            {
                priceFreezerService.FreezePrice(lineItem, price, frozenAtUtc);
            }
        }
    }

    private static bool IsFrozenProduct(LineItem lineItem) =>
        lineItem is { LineItemType: LineItemType.Product, ProductId: not null, FrozenUnitPrice: not null };

    private sealed record ThawedLine(LineItem LineItem, decimal Price, DateTime? FrozenAtUtc);
}
