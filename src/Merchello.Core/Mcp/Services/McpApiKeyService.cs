using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpApiKeyService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    McpApiKeyFactory apiKeyFactory,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IMcpAuditService auditService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IOptionsMonitor<McpOptions>? mcpOptions = null) : IMcpApiKeyService
{
    private const int MaxKeyNameLength = 200;
    private const int MinExpiryDays = 1;
    private const int MaxExpiryDays = 3650;

    public async Task<CrudResult<CreateMcpApiKeyResultDto>> CreateApiKeyAsync(
        CreateMcpApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CreateMcpApiKeyResultDto>();
        if (mcpOptions != null && !mcpOptions.CurrentValue.AllowEnable)
        {
            result.AddErrorMessage("MCP server is disabled by host configuration.");
            return result;
        }

        if (parameters == null)
        {
            result.AddErrorMessage("API key parameters are required.");
            return result;
        }

        var name = parameters.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            result.AddErrorMessage("API key name is required.");
            return result;
        }

        if (name.Length > MaxKeyNameLength)
        {
            result.AddErrorMessage($"API key name must be {MaxKeyNameLength} characters or fewer.");
            return result;
        }

        var user = parameters.AuthorizingUser;
        if (user == null || !user.IsApproved || user.IsLockedOut)
        {
            result.AddErrorMessage("An active, approved Backoffice user is required to create an MCP API key.");
            return result;
        }

        var hasSectionAccess = permissionEvaluator.HasSectionAccess(user);
        if (!hasSectionAccess)
        {
            result.AddErrorMessage("You do not have access to the Merchello section.");
            return result;
        }

        var stampedStoreId = storeContext?.GetStampStoreId();
        if (multiStoreService != null && stampedStoreId.HasValue)
        {
            var activeStore = await multiStoreService.GetStoreByIdAsync(stampedStoreId.Value, ct);
            if (activeStore != null && !permissionEvaluator.HasStoreAccess(user, activeStore))
            {
                result.AddErrorMessage($"You do not have permission to create an API key for store '{activeStore.DisplayName}'.");
                return result;
            }
        }

        var (validScopes, invalidScopes) = McpScopes.ParseAndValidate(parameters.Scopes);
        if (invalidScopes.Count > 0)
        {
            result.AddErrorMessage($"Unknown MCP scope(s): {string.Join(", ", invalidScopes)}.");
            return result;
        }

        if (validScopes.Count == 0)
        {
            result.AddErrorMessage("At least one valid MCP scope must be selected.");
            return result;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (runtimeSettings.Mcp.AllowedScopes is { Count: > 0 })
        {
            var allowedSet = new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase);
            var disallowed = validScopes.Where(s => !allowedSet.Contains(s)).ToList();
            if (disallowed.Count > 0)
            {
                result.AddErrorMessage($"Scope(s) not enabled by store policy: {string.Join(", ", disallowed)}.");
                return result;
            }
        }

        if (parameters.ExpiresInDays.HasValue &&
            parameters.ExpiresInDays.Value is < MinExpiryDays or > MaxExpiryDays)
        {
            result.AddErrorMessage($"Expiration days must be between {MinExpiryDays} and {MaxExpiryDays}.");
            return result;
        }

        var livePermissions = permissionEvaluator.GetEffectivePermissions(user);
        foreach (var scope in validScopes)
        {
            if (!McpScopes.CanUserHoldScope(scope, hasSectionAccess, livePermissions))
            {
                result.AddErrorMessage(
                    $"Cannot grant scope '{scope}' because your Umbraco user lacks the required permission(s).");
                return result;
            }
        }

        var finalScopes = validScopes.ToList();
        if (!finalScopes.Contains(McpScopes.McpRead, StringComparer.OrdinalIgnoreCase))
        {
            finalScopes.Insert(0, McpScopes.McpRead);
        }

        var rateLimit = parameters.RateLimitPerMinute.HasValue
            ? Math.Clamp(parameters.RateLimitPerMinute.Value, 1, 10_000)
            : Math.Clamp(runtimeSettings.Mcp.DefaultRateLimitPerMinute, 1, 10_000);

        var plaintextKey = McpCryptoHelper.GenerateToken(McpCryptoHelper.ApiKeyPrefix);
        var keyPrefix = McpCryptoHelper.ExtractPrefix(plaintextKey, 14);
        var keyHash = McpCryptoHelper.ComputeSha256Hex(plaintextKey);
        var expiresAtUtc = parameters.ExpiresInDays.HasValue
            ? DateTime.UtcNow.AddDays(parameters.ExpiresInDays.Value)
            : (DateTime?)null;

        var entity = apiKeyFactory.Create(new CreateMcpApiKeyEntityParameters
        {
            Name = name,
            KeyPrefix = keyPrefix,
            KeyHash = keyHash,
            UserKey = user.Key,
            UserName = !string.IsNullOrWhiteSpace(user.Username) ? user.Username : (user.Name ?? user.Key.ToString("N")),
            ScopesJson = JsonSerializer.Serialize(finalScopes),
            RateLimitPerMinute = rateLimit,
            ExpiresAtUtc = expiresAtUtc
        });
        entity.StoreId = stampedStoreId;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.McpApiKeys.Add(entity);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeApiKey,
            EntityId = entity.Id,
            EntityReference = entity.KeyPrefix,
            Action = AuditAction.AccessGranted,
            ActionDescription = "mcp.api_key.created",
            UserId = user.Key,
            UserName = entity.UserName,
            ExtendedData = new Dictionary<string, object>
            {
                ["name"] = entity.Name,
                ["scopes"] = string.Join(' ', finalScopes),
                ["rateLimitPerMinute"] = entity.RateLimitPerMinute
            }
        }, ct);

        result.ResultObject = new CreateMcpApiKeyResultDto
        {
            ApiKey = MapToDto(entity, DateTime.UtcNow),
            PlaintextKey = plaintextKey
        };
        return result;
    }

    public async Task<McpApiKeyListDto> ListApiKeysAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        List<McpApiKey> entities;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            entities = await scope.ExecuteWithContextAsync(async db =>
                await db.McpApiKeys
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, k => k.StoreId)
                    .OrderByDescending(k => k.DateCreatedUtc)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var items = entities.Select(e => MapToDto(e, now)).ToList();
        return new McpApiKeyListDto
        {
            Items = items,
            TotalCount = items.Count
        };
    }

    public async Task<CrudResult<bool>> RevokeApiKeyAsync(
        Guid id,
        Guid actorUserKey,
        string actorUserName,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var now = DateTime.UtcNow;
        string? revokedPrefix = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var found = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var key = await db.McpApiKeys
                    .ApplyStoreScope(storeContext, k => k.StoreId)
                    .FirstOrDefaultAsync(k => k.Id == id, ct);
                if (key == null)
                {
                    return false;
                }

                revokedPrefix = key.KeyPrefix;
                if (key.RevokedAtUtc == null)
                {
                    key.RevokedAtUtc = now;
                    key.RevokedByUserKey = actorUserKey;
                    await db.SaveChangesAsync(ct);
                }

                return true;
            });
            scope.Complete();

            if (!found)
            {
                result.AddErrorMessage("API key not found.");
                return result;
            }
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeApiKey,
            EntityId = id,
            EntityReference = revokedPrefix,
            Action = AuditAction.AccessRevoked,
            ActionDescription = "mcp.api_key.revoked",
            UserId = actorUserKey,
            UserName = actorUserName
        }, ct);

        result.ResultObject = true;
        return result;
    }

    public async Task<McpApiKey?> AuthenticateApiKeyAsync(
        string rawToken,
        string? clientIpHash,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) ||
            !rawToken.StartsWith(McpCryptoHelper.ApiKeyPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var keyHash = McpCryptoHelper.ComputeSha256Hex(rawToken);
        var now = DateTime.UtcNow;

        McpApiKey? entity;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            entity = await readScope.ExecuteWithContextAsync(async db =>
                await db.McpApiKeys
                    .AsNoTracking()
                    .FirstOrDefaultAsync(k => k.KeyHash == keyHash, ct));
            readScope.Complete();
        }

        if (entity == null ||
            entity.RevokedAtUtc != null ||
            (entity.ExpiresAtUtc.HasValue && entity.ExpiresAtUtc.Value <= now))
        {
            return null;
        }

        if (!entity.LastUsedAtUtc.HasValue || (now - entity.LastUsedAtUtc.Value) >= TimeSpan.FromMinutes(1))
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync(async db =>
                await db.McpApiKeys
                    .Where(k => k.Id == entity.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(k => k.LastUsedAtUtc, now)
                        .SetProperty(k => k.LastUsedIpHash, clientIpHash), ct));
            writeScope.Complete();

            entity.LastUsedAtUtc = now;
            entity.LastUsedIpHash = clientIpHash;
        }

        return entity;
    }

    internal static List<string> DeserializeScopes(string? scopesJson)
    {
        if (string.IsNullOrWhiteSpace(scopesJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(scopesJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static McpApiKeyDto MapToDto(McpApiKey entity, DateTime now) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        KeyPrefix = entity.KeyPrefix,
        UserKey = entity.UserKey,
        UserName = entity.UserName,
        Scopes = DeserializeScopes(entity.ScopesJson),
        RateLimitPerMinute = entity.RateLimitPerMinute,
        ExpiresAtUtc = entity.ExpiresAtUtc,
        LastUsedAtUtc = entity.LastUsedAtUtc,
        RevokedAtUtc = entity.RevokedAtUtc,
        IsActive = entity.RevokedAtUtc == null && (!entity.ExpiresAtUtc.HasValue || entity.ExpiresAtUtc.Value > now),
        DateCreatedUtc = entity.DateCreatedUtc
    };
}
