using System.Security.Claims;
using System.Text.Json;
using Merchello.Core.ApiKeys.Models;

namespace Merchello.Core.ApiKeys.Security;

/// <summary>
/// Helper for constructing and inspecting <see cref="ClaimsPrincipal"/> instances authenticated via M2M Admin API keys.
/// </summary>
public static class CommerceApiKeyPrincipalHelper
{
    public static bool IsApiKeyPrincipal(ClaimsPrincipal? principal) =>
        principal?.Identities.Any(i =>
            i.IsAuthenticated &&
            string.Equals(i.AuthenticationType, CommerceApiKeyAuthenticationDefaults.AuthenticationScheme, StringComparison.Ordinal)) == true;

    public static ClaimsPrincipal CreatePrincipal(CommerceApiKey apiKey)
    {
        ArgumentNullException.ThrowIfNull(apiKey);

        var actorName = FormatActorName(apiKey.Name, apiKey.KeyPrefix);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, apiKey.Id.ToString("D")),
            new(ClaimTypes.Name, actorName),
            new(CommerceApiKeyClaimTypes.KeyId, apiKey.Id.ToString("D")),
            new(CommerceApiKeyClaimTypes.KeyPrefix, apiKey.KeyPrefix),
            new(CommerceApiKeyClaimTypes.KeyName, apiKey.Name),
            new(CommerceApiKeyClaimTypes.RateLimitPerMinute, apiKey.RateLimitPerMinute.ToString())
        };

        if (apiKey.StoreId.HasValue && apiKey.StoreId.Value != Guid.Empty)
        {
            claims.Add(new Claim(CommerceApiKeyClaimTypes.StoreId, apiKey.StoreId.Value.ToString("D")));
        }

        foreach (var permission in DeserializeStringList(apiKey.PermissionsJson))
        {
            if (!string.IsNullOrWhiteSpace(permission))
            {
                claims.Add(new Claim(CommerceApiKeyClaimTypes.Permission, permission));
            }
        }

        var identity = new ClaimsIdentity(
            claims,
            CommerceApiKeyAuthenticationDefaults.AuthenticationScheme,
            ClaimTypes.Name,
            ClaimTypes.Role);
        return new ClaimsPrincipal(identity);
    }

    public static string FormatActorName(string? keyName, string? keyPrefix)
    {
        var name = string.IsNullOrWhiteSpace(keyName) ? "Unnamed Key" : keyName.Trim();
        return string.IsNullOrWhiteSpace(keyPrefix)
            ? $"API Key: {name}"
            : $"API Key: {name} ({keyPrefix})";
    }

    public static bool TryGetKeyId(ClaimsPrincipal? principal, out Guid keyId)
    {
        keyId = Guid.Empty;
        var claim = GetApiKeyIdentity(principal)?.FindFirst(CommerceApiKeyClaimTypes.KeyId)?.Value;
        return !string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out keyId) && keyId != Guid.Empty;
    }

    public static Guid? GetPinnedStoreId(ClaimsPrincipal? principal)
    {
        var claim = GetApiKeyIdentity(principal)?.FindFirst(CommerceApiKeyClaimTypes.StoreId)?.Value;
        return !string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out var storeId) && storeId != Guid.Empty
            ? storeId
            : null;
    }

    public static string? GetKeyName(ClaimsPrincipal? principal) =>
        GetApiKeyIdentity(principal)?.FindFirst(CommerceApiKeyClaimTypes.KeyName)?.Value;

    public static string? GetKeyPrefix(ClaimsPrincipal? principal) =>
        GetApiKeyIdentity(principal)?.FindFirst(CommerceApiKeyClaimTypes.KeyPrefix)?.Value;

    public static string? GetActorDisplayName(ClaimsPrincipal? principal) =>
        GetApiKeyIdentity(principal)?.Name;

    public static HashSet<string> GetPermissions(ClaimsPrincipal? principal)
    {
        var identity = GetApiKeyIdentity(principal);
        if (identity == null)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return identity.FindAll(CommerceApiKeyClaimTypes.Permission)
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool HasPermission(ClaimsPrincipal? principal, string permission) =>
        !string.IsNullOrWhiteSpace(permission) && GetPermissions(principal).Contains(permission);

    public static List<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static ClaimsIdentity? GetApiKeyIdentity(ClaimsPrincipal? principal) =>
        principal?.Identities.FirstOrDefault(i =>
            i.IsAuthenticated &&
            string.Equals(i.AuthenticationType, CommerceApiKeyAuthenticationDefaults.AuthenticationScheme, StringComparison.Ordinal));
}
