using System.Text.RegularExpressions;
using Merchello.Core.Markets.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Markets.Factories;

public partial class MarketFactory
{
    public Market CreateMarket(
        string name,
        string? alias,
        string currencyCode,
        Guid? storeId = null,
        string? defaultCulture = null,
        bool? pricesIncludeTax = null,
        bool? shippingPricesIncludeTax = null,
        decimal percentageAdjustment = 0m,
        MarketRoundingRule roundingRule = MarketRoundingRule.None,
        bool isDefault = false,
        bool isActive = true,
        int sortOrder = 0)
    {
        var now = DateTime.UtcNow;
        var trimmedName = name.Trim();
        return new Market
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            Name = trimmedName,
            Alias = NormalizeAlias(string.IsNullOrWhiteSpace(alias) ? trimmedName : alias),
            CurrencyCode = string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant(),
            DefaultCulture = string.IsNullOrWhiteSpace(defaultCulture) ? null : defaultCulture.Trim(),
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            PercentageAdjustment = percentageAdjustment,
            RoundingRule = roundingRule,
            IsDefault = isDefault,
            IsActive = isActive,
            SortOrder = sortOrder,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }

    public MarketCountry CreateMarketCountry(Guid marketId, string countryCode) =>
        new()
        {
            MarketId = marketId,
            CountryCode = countryCode.Trim().ToUpperInvariant()
        };

    public PriceList CreatePriceList(
        string name,
        string? alias,
        string currencyCode,
        Guid? storeId = null,
        bool? pricesIncludeTax = null,
        int priority = 1000,
        bool isActive = true,
        DateTime? startsAtUtc = null,
        DateTime? endsAtUtc = null)
    {
        var now = DateTime.UtcNow;
        var trimmedName = name.Trim();
        return new PriceList
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            Name = trimmedName,
            Alias = NormalizeAlias(string.IsNullOrWhiteSpace(alias) ? trimmedName : alias),
            CurrencyCode = string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant(),
            PricesIncludeTax = pricesIncludeTax,
            Priority = priority,
            IsActive = isActive,
            StartsAtUtc = startsAtUtc,
            EndsAtUtc = endsAtUtc,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }

    public PriceListEntry CreatePriceListEntry(
        Guid priceListId,
        Guid productId,
        string currencyCode,
        decimal price,
        decimal? compareAtPrice = null,
        int minQuantity = 1,
        bool? pricesIncludeTax = null) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            PriceListId = priceListId,
            ProductId = productId,
            CurrencyCode = currencyCode.Trim().ToUpperInvariant(),
            Price = price,
            CompareAtPrice = compareAtPrice,
            MinQuantity = Math.Max(1, minQuantity),
            PricesIncludeTax = pricesIncludeTax
        };

    public PriceListAssignment CreateAssignment(
        Guid priceListId,
        PriceListAssignmentType assignmentType,
        Guid? marketId = null,
        Guid? customerSegmentId = null,
        Guid? memberGroupKey = null,
        string? memberGroupName = null) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            PriceListId = priceListId,
            AssignmentType = assignmentType,
            MarketId = assignmentType == PriceListAssignmentType.Market ? marketId : null,
            CustomerSegmentId = assignmentType == PriceListAssignmentType.CustomerSegment ? customerSegmentId : null,
            MemberGroupKey = assignmentType == PriceListAssignmentType.MemberGroup ? memberGroupKey : null,
            MemberGroupName = assignmentType == PriceListAssignmentType.MemberGroup ? memberGroupName?.Trim() : null
        };

    public static string NormalizeAlias(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var lower = raw.Trim().ToLowerInvariant();
        var cleaned = InvalidAliasCharsRegex().Replace(lower, "-").Trim('-');
        return cleaned.Length > 100 ? cleaned[..100] : cleaned;
    }

    [GeneratedRegex("[^a-z0-9-]+", RegexOptions.Compiled)]
    private static partial Regex InvalidAliasCharsRegex();
}
