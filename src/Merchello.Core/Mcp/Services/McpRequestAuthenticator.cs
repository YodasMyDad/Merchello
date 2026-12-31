using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpRequestAuthenticator(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMcpApiKeyService apiKeyService,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IUserService userService,
    IRateLimiter rateLimiter,
    IOptionsMonitor<McpOptions> mcpOptions,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMcpIpHasher? ipHasher = null) : IMcpRequestAuthenticator
{
    private readonly IMcpIpHasher _ipHasher = ipHasher ?? new McpIpHasher();

    public async Task<McpAuthenticationOutcome> AuthenticateAsync(
        string? authorizationHeader,
        string? clientIpAddress,
        CancellationToken ct = default)
    {
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            return McpAuthenticationOutcome.Disabled();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (!runtimeSettings.Mcp.Enabled)
        {
            return McpAuthenticationOutcome.Disabled();
        }

        var token = ExtractBearerToken(authorizationHeader);
        if (string.IsNullOrWhiteSpace(token))
        {
            return McpAuthenticationOutcome.Unauthorized("invalid_token", "Missing or malformed Bearer token.");
        }

        var ipHash = _ipHasher.Hash(clientIpAddress);
        string credentialKind;
        string credentialId;
        string credentialPrefix;
        Guid userKey;
        string userName;
        List<string> grantedScopes;
        int credentialRateLimit;
        Guid? credentialStoreId;

        if (token.StartsWith(McpCryptoHelper.AccessTokenPrefix, StringComparison.Ordinal))
        {
            var grant = await AuthenticateOAuthAccessTokenAsync(token, ipHash, ct);
            if (grant == null)
            {
                return McpAuthenticationOutcome.Unauthorized("invalid_token", "OAuth access token is invalid, expired, or revoked.");
            }

            credentialKind = "oauth";
            credentialId = grant.Id.ToString("D");
            credentialPrefix = grant.AccessTokenPrefix;
            userKey = grant.UserKey;
            userName = grant.UserName;
            grantedScopes = McpApiKeyService.DeserializeScopes(grant.ScopesJson);
            credentialRateLimit = grant.RateLimitPerMinute;
            credentialStoreId = grant.StoreId;
        }
        else if (token.StartsWith(McpCryptoHelper.ApiKeyPrefix, StringComparison.Ordinal))
        {
            var apiKey = await apiKeyService.AuthenticateApiKeyAsync(token, ipHash, ct);
            if (apiKey == null)
            {
                return McpAuthenticationOutcome.Unauthorized("invalid_token", "MCP API key is invalid, expired, or revoked.");
            }

            credentialKind = "api_key";
            credentialId = apiKey.Id.ToString("D");
            credentialPrefix = apiKey.KeyPrefix;
            userKey = apiKey.UserKey;
            userName = apiKey.UserName;
            grantedScopes = McpApiKeyService.DeserializeScopes(apiKey.ScopesJson);
            credentialRateLimit = apiKey.RateLimitPerMinute;
            credentialStoreId = apiKey.StoreId;
        }
        else
        {
            return McpAuthenticationOutcome.Unauthorized("invalid_token", "Unrecognized MCP token format.");
        }

        // Load authorizing Umbraco user fresh on every request so disabling/revoking permissions takes effect immediately
        var user = await userService.GetAsync(userKey);
        if (user == null || !user.IsApproved || user.IsLockedOut)
        {
            return McpAuthenticationOutcome.UserUnavailable("The authorizing Backoffice user is disabled, locked out, or deleted.");
        }

        var hasSectionAccess = permissionEvaluator.HasSectionAccess(user);
        if (!hasSectionAccess)
        {
            return McpAuthenticationOutcome.UserUnavailable("The authorizing Backoffice user no longer has Merchello section access.");
        }

        // Enforce multi-store credential pinning and live Umbraco user-group store access RBAC
        if (multiStoreService != null)
        {
            var activeStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
            var activeStore = activeStoreId != Guid.Empty
                ? await multiStoreService.GetStoreByIdAsync(activeStoreId, ct)
                : await multiStoreService.GetDefaultStoreAsync(ct);

            if (activeStore != null)
            {
                var storeMatches = credentialStoreId.HasValue
                    ? credentialStoreId.Value == activeStore.Id
                    : activeStore.IsDefault;
                if (!storeMatches)
                {
                    return McpAuthenticationOutcome.Unauthorized(
                        "invalid_token",
                        "This MCP credential is scoped to a different store.");
                }
            }

            if (activeStore != null && !permissionEvaluator.HasStoreAccess(user, activeStore))
            {
                return McpAuthenticationOutcome.UserUnavailable(
                    $"The authorizing Backoffice user does not have access to store '{activeStore.DisplayName}'.");
            }
        }

        var livePermissions = permissionEvaluator.GetEffectivePermissions(user);
        var storeAllowedScopes = runtimeSettings.Mcp.AllowedScopes is { Count: > 0 }
            ? new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase)
            : null;
        var allowWriteProposals = runtimeSettings.Mcp.AllowWriteProposals;

        var grantedSet = new HashSet<string>(grantedScopes, StringComparer.OrdinalIgnoreCase);
        var effectiveScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scope in grantedSet)
        {
            if (!McpScopes.IsValid(scope))
            {
                continue;
            }

            if (storeAllowedScopes != null && !storeAllowedScopes.Contains(scope))
            {
                continue;
            }

            if (McpScopes.IsWriteScope(scope) && !allowWriteProposals)
            {
                continue;
            }

            if (!McpScopes.CanUserHoldScope(scope, hasSectionAccess, livePermissions))
            {
                continue;
            }

            effectiveScopes.Add(McpScopes.GetDefinition(scope)!.Name);
        }

        // If credential had functional scopes beyond mcp:read and user lost ALL of them, reject immediately
        var hadFunctionalScopes = grantedSet.Any(s => !string.Equals(s, McpScopes.McpRead, StringComparison.OrdinalIgnoreCase));
        var hasRemainingFunctionalScopes = effectiveScopes.Any(s => !string.Equals(s, McpScopes.McpRead, StringComparison.OrdinalIgnoreCase));
        if (effectiveScopes.Count == 0 || (hadFunctionalScopes && !hasRemainingFunctionalScopes))
        {
            return McpAuthenticationOutcome.UserUnavailable(
                "The authorizing Backoffice user no longer holds the required permissions for this credential.");
        }

        // Enforce per-credential RPM rate limit
        var effectiveRpm = credentialRateLimit > 0
            ? credentialRateLimit
            : Math.Max(1, runtimeSettings.Mcp.DefaultRateLimitPerMinute);
        var rateKey = $"mcp-cred:{credentialKind}:{credentialId}";
        var rateResult = rateLimiter.TryAcquire(rateKey, effectiveRpm, TimeSpan.FromMinutes(1));
        var resetTime = DateTimeOffset.UtcNow.Add(rateResult.RetryAfter ?? TimeSpan.FromMinutes(1)).ToUnixTimeSeconds();

        if (!rateResult.IsAllowed)
        {
            var retryAfterSeconds = (int)Math.Ceiling((rateResult.RetryAfter ?? TimeSpan.FromSeconds(60)).TotalSeconds);
            return McpAuthenticationOutcome.RateLimited(effectiveRpm, resetTime, retryAfterSeconds);
        }

        var remaining = Math.Max(0, effectiveRpm - rateResult.CurrentCount);
        var effectiveUserName = !string.IsNullOrWhiteSpace(user.Username) ? user.Username : userName;

        return McpAuthenticationOutcome.Succeeded(new AuthenticatedMcpContext
        {
            CredentialKind = credentialKind,
            CredentialId = credentialId,
            CredentialPrefix = credentialPrefix,
            UserKey = userKey,
            UserName = effectiveUserName,
            GrantedScopes = grantedSet,
            EffectiveScopes = effectiveScopes,
            EffectivePermissions = livePermissions,
            AllowWriteProposals = allowWriteProposals,
            RateLimitLimit = effectiveRpm,
            RateLimitRemaining = remaining,
            RateLimitResetUnixSeconds = resetTime,
            ClientIpHash = ipHash
        });
    }

    private async Task<McpOAuthGrant?> AuthenticateOAuthAccessTokenAsync(
        string rawToken,
        string? ipHash,
        CancellationToken ct)
    {
        var tokenHash = McpCryptoHelper.ComputeSha256Hex(rawToken);
        var now = DateTime.UtcNow;

        McpOAuthGrant? entity;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            entity = await readScope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthGrants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.AccessTokenHash == tokenHash, ct));
            readScope.Complete();
        }

        if (entity == null ||
            entity.RevokedAtUtc != null ||
            entity.AccessTokenExpiresAtUtc <= now)
        {
            return null;
        }

        if (!entity.LastUsedAtUtc.HasValue || (now - entity.LastUsedAtUtc.Value) >= TimeSpan.FromMinutes(1))
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync(async db =>
                await db.McpOAuthGrants
                    .Where(g => g.Id == entity.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(g => g.LastUsedAtUtc, now)
                        .SetProperty(g => g.LastUsedIpHash, ipHash), ct));
            writeScope.Complete();

            entity.LastUsedAtUtc = now;
            entity.LastUsedIpHash = ipHash;
        }

        return entity;
    }

    private static string? ExtractBearerToken(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return null;
        }

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorizationHeader[prefix.Length..].Trim();
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }
}
