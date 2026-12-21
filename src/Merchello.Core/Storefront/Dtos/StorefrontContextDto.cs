using Merchello.Core.Shared.Dtos;

namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Headless-friendly bootstrap context for storefront clients.
/// Combines shipping location, currency, tax display preference, authentication state, and basket summary in one response.
/// </summary>
public class StorefrontContextDto
{
    public required CountryDto Country { get; set; }
    public string? RegionCode { get; set; }
    public string? RegionName { get; set; }
    public required StorefrontCurrencyDto Currency { get; set; }
    public required BasketCountDto Basket { get; set; }
    public bool DisplayPricesIncTax { get; set; }
    public bool IsLoggedIn { get; set; }
    public string? MemberEmail { get; set; }
    public string? Culture { get; set; }
    public Guid? MarketId { get; set; }
    public StorefrontStoreDto? Store { get; set; }

    /// <summary>
    /// Optional shareable discount code captured via <c>/discount/{code}</c> or <c>?discount=</c>
    /// that is currently queued waiting for an eligible basket.
    /// </summary>
    public string? PendingDiscountCode { get; set; }
}
