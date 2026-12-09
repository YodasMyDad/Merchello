namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Active store identity metadata returned by storefront bootstrap endpoints so headless and hybrid frontends
/// can verify the resolved store and propagate <c>X-Merchello-Store</c> on follow-up API requests.
/// </summary>
public class StorefrontStoreDto
{
    public Guid Id { get; set; }
    public string StoreKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = string.Empty;
    public string StoreCurrencySymbol { get; set; } = string.Empty;
    public string? PathPrefix { get; set; }
}
