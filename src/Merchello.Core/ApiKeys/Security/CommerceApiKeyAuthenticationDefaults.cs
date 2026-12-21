namespace Merchello.Core.ApiKeys.Security;

/// <summary>
/// Constants for Merchello M2M Admin API Key authentication (<c>X-Merchello-Api-Key</c> / <c>Bearer mk_*</c>).
/// </summary>
public static class CommerceApiKeyAuthenticationDefaults
{
    public const string AuthenticationScheme = "MerchelloApiKey";
    public const string HeaderName = "X-Merchello-Api-Key";
    public const string LiveKeyPrefix = "mk_live_";
    public const string AnyKeyPrefix = "mk_";
    public const string AuthenticatedKeyItemKey = "Merchello.ApiKeys.AuthenticatedKey";
    public const string RateLimitExceededItemKey = "Merchello.ApiKeys.RateLimitExceededSeconds";
}
