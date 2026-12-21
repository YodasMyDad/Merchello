namespace Merchello.Core.ApiKeys.Security;

/// <summary>
/// Claim types emitted on <see cref="System.Security.Claims.ClaimsPrincipal"/> instances authenticated via M2M Admin API keys.
/// </summary>
public static class CommerceApiKeyClaimTypes
{
    public const string KeyId = "merchello:api_key:id";
    public const string KeyPrefix = "merchello:api_key:prefix";
    public const string KeyName = "merchello:api_key:name";
    public const string StoreId = "merchello:api_key:store_id";
    public const string Permission = "merchello:api_key:permission";
    public const string RateLimitPerMinute = "merchello:api_key:rpm";
}
