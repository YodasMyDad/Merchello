using System.Collections.Concurrent;
using System.Text.Json;
using Merchello.Core.ApiKeys.Dtos;
using Merchello.Core.ApiKeys.Factories;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.ApiKeys.Services.Parameters;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ApiKeys.Services;

/// <summary>
/// Manages scoped M2M Admin API Keys (<c>mk_live_*</c>) with per-key salted HMAC-SHA256 hashing,
/// strict non-escalation RBAC validation, store pinning, and IP allowlisting.
/// </summary>
public class CommerceApiKeyService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CommerceApiKeyFactory apiKeyFactory,
    AuditTrailEntryFactory auditTrailEntryFactory,
    IMerchelloPermissionEvaluator permissionEvaluator,
    ILogger<CommerceApiKeyService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMcpIpHasher? ipHasher = null) : ICommerceApiKeyService
{
    private readonly IMcpIpHasher _ipHasher = ipHasher ?? new McpIpHasher();

    private const int MaxKeyNameLength = 200;
    private const int MaxDescriptionLength = 500;
    private const int MinRateLimitPerMinute = 1;
    private const int MaxRateLimitPerMinute = 10_000;
    private const int DefaultRateLimitPerMinute = 120;
    private const int MinExpiryDays = 1;
    private const int MaxExpiryDays = 3650;
    private const int MaxAllowedIpEntries = 50;
    private static readonly long LastUsedThrottleTicks = TimeSpan.FromMinutes(1).Ticks;
    private static readonly ConcurrentDictionary<Guid, long> LastUsedWriteGateUtcTicks = new();

    private static readonly IReadOnlyList<CommerceApiKeyPermissionOptionDto> AllAssignablePermissions =
    [
        new() { Verb = MerchelloPermissions.Catalog.Read, Group = "Catalog", Label = "View Catalog", Description = "Read products, variants, collections, types, filters, markets, and price lists. E-mail addresses in the waiting list also need View Customers." },
        new() { Verb = MerchelloPermissions.Catalog.Write, Group = "Catalog", Label = "Edit Catalog", Description = "Create and update products, variants, inventory, collections, and price lists." },
        new() { Verb = MerchelloPermissions.Catalog.Delete, Group = "Catalog", Label = "Delete Catalog", Description = "Delete products, collections, types, and filters." },
        new() { Verb = MerchelloPermissions.Orders.Read, Group = "Orders", Label = "View Orders", Description = "Read orders, invoices, draft orders, returns, subscriptions, and shipments." },
        new() { Verb = MerchelloPermissions.Orders.Write, Group = "Orders", Label = "Edit Orders & Payments", Description = "Create/edit orders, draft orders, capture/void payments, and manage returns." },
        new() { Verb = MerchelloPermissions.Orders.Fulfil, Group = "Orders", Label = "Fulfil Orders & Shipments", Description = "Create shipments, update tracking, and confirm local pickup." },
        new() { Verb = MerchelloPermissions.Orders.Delete, Group = "Orders", Label = "Cancel & Delete Orders", Description = "Cancel invoices/orders and delete draft orders." },
        new() { Verb = MerchelloPermissions.Discounts.Read, Group = "Discounts", Label = "View Discounts & Gift Cards", Description = "Read discounts, coupons, gift cards, and upsell rules. The recipient of a gift card also needs View Customers." },
        new() { Verb = MerchelloPermissions.Discounts.Write, Group = "Discounts", Label = "Manage Discounts", Description = "Create/edit discounts and upsell rules." },
        new() { Verb = MerchelloPermissions.GiftCards.Manage, Group = "Discounts", Label = "Manage Gift Cards", Description = "Issue, reload, adjust, suspend, activate, and cancel gift cards." },
        new() { Verb = MerchelloPermissions.GiftCards.ViewCodes, Group = "Discounts", Label = "Reveal Gift Card Codes", Description = "Read the full code of an issued gift card. Whoever has the code can spend the card." },
        new() { Verb = MerchelloPermissions.Customers.Read, Group = "Customers", Label = "View Customers", Description = "Read customer profiles, addresses, and segments, and customer data in logs, waiting lists, and gift cards." },
        new() { Verb = MerchelloPermissions.Customers.Write, Group = "Customers", Label = "Manage Customers", Description = "Create/edit customers, addresses, tags, and segments." },
        new() { Verb = MerchelloPermissions.Customers.Export, Group = "Customers", Label = "Export Customer PII & Orders", Description = "Export customer lists, order CSVs, and DSAR packages." },
        new() { Verb = MerchelloPermissions.Customers.Erase, Group = "Customers", Label = "Erase Customers (GDPR)", Description = "Delete or GDPR-anonymize customer records." },
        new() { Verb = MerchelloPermissions.Reports.Read, Group = "Reports", Label = "View Analytics & Reports", Description = "Query financial, tax, SKU, inventory, and cohort analytics reports." },
        new() { Verb = MerchelloPermissions.Reviews.Read, Group = "Reviews", Label = "View Reviews", Description = "Read product reviews and moderation queues." },
        new() { Verb = MerchelloPermissions.Reviews.Write, Group = "Reviews", Label = "Moderate Reviews", Description = "Approve, reject, reply to, or delete product reviews." },
        new() { Verb = MerchelloPermissions.Settings.Read, Group = "Settings", Label = "View Settings, Webhooks & Audit", Description = "Read store settings, webhooks, warehouses, tax, shipping, and audit trail logs. Customer data in the logs also needs View Customers." },
        new() { Verb = MerchelloPermissions.Settings.Write, Group = "Settings", Label = "Edit Store Settings & Webhooks", Description = "Modify store settings, webhooks, warehouses, tax, and shipping configuration." },
        new() { Verb = MerchelloPermissions.Providers.Manage, Group = "Settings", Label = "Manage Providers", Description = "Configure payment, shipping, tax, fulfilment, and search providers." }
    ];

    private static readonly Dictionary<string, string> AssignablePermissionCanonicalMap =
        AllAssignablePermissions.ToDictionary(p => p.Verb, p => p.Verb, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CommerceApiKeyPermissionOptionDto> GetAssignablePermissions(IUser? authorizingUser)
    {
        if (authorizingUser == null || !permissionEvaluator.HasSectionAccess(authorizingUser))
        {
            return [];
        }

        if (permissionEvaluator.IsAdministrator(authorizingUser))
        {
            return AllAssignablePermissions;
        }

        return AllAssignablePermissions
            .Where(p => UserExplicitlyHoldsPermission(authorizingUser, p.Verb))
            .ToList();
    }

    public async Task<CrudResult<CreateCommerceApiKeyResultDto>> CreateAsync(
        CreateCommerceApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CreateCommerceApiKeyResultDto>();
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

        var description = string.IsNullOrWhiteSpace(parameters.Description)
            ? null
            : parameters.Description.Trim();
        if (description is { Length: > MaxDescriptionLength })
        {
            result.AddErrorMessage($"Description must be {MaxDescriptionLength} characters or fewer.");
            return result;
        }

        var user = parameters.AuthorizingUser;
        if (!ValidateAuthorizingUser(user, result))
        {
            return result;
        }

        var (targetStoreId, storeName, storeError) = await ResolveAndAuthorizeTargetStoreAsync(
            user,
            parameters.StoreId,
            parameters.UseExplicitStoreScope,
            ct);
        if (storeError != null)
        {
            result.AddErrorMessage(storeError);
            return result;
        }

        if (!TryValidatePermissions(parameters.Permissions, user, out var canonicalPermissions, out var permError))
        {
            result.AddErrorMessage(permError!);
            return result;
        }

        if (!TryValidateAllowedIpCidrs(parameters.AllowedIpCidrs, out var normalizedCidrs, out var ipError))
        {
            result.AddErrorMessage(ipError!);
            return result;
        }

        var (expiresAtUtc, expiryError) = ResolveExpiration(parameters.ExpiresInDays, parameters.ExpiresAtUtc);
        if (expiryError != null)
        {
            result.AddErrorMessage(expiryError);
            return result;
        }

        var rateLimit = parameters.RateLimitPerMinute.HasValue
            ? Math.Clamp(parameters.RateLimitPerMinute.Value, MinRateLimitPerMinute, MaxRateLimitPerMinute)
            : DefaultRateLimitPerMinute;

        var (plaintextKey, keyPrefix, keySalt, keyHash) = CommerceApiKeyCryptoHelper.GenerateKey();
        var actorName = FormatUserActorName(user);

        var entity = apiKeyFactory.Create(new CreateCommerceApiKeyEntityParameters
        {
            StoreId = targetStoreId,
            Name = name,
            Description = description,
            KeyPrefix = keyPrefix,
            KeySalt = keySalt,
            KeyHash = keyHash,
            PermissionsJson = JsonSerializer.Serialize(canonicalPermissions),
            RateLimitPerMinute = rateLimit,
            AllowedIpCidrsJson = normalizedCidrs.Count > 0 ? JsonSerializer.Serialize(normalizedCidrs) : null,
            ExpiresAtUtc = expiresAtUtc,
            CreatedByUserKey = user.Key,
            CreatedByUserName = actorName
        });

        var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
        {
            StoreId = targetStoreId,
            EntityType = "CommerceApiKey",
            EntityId = entity.Id,
            EntityReference = entity.KeyPrefix,
            Action = AuditAction.AccessGranted,
            ActionDescription = $"Created M2M Admin API key '{entity.Name}' ({entity.KeyPrefix}).",
            UserId = user.Key,
            UserName = actorName,
            UserEmail = user.Email,
            Source = "Backoffice",
            ExtendedData = new Dictionary<string, object>
            {
                ["name"] = entity.Name,
                ["storeScope"] = targetStoreId?.ToString("D") ?? "all",
                ["permissions"] = string.Join(", ", canonicalPermissions),
                ["rateLimitPerMinute"] = entity.RateLimitPerMinute,
                ["expiresAtUtc"] = expiresAtUtc?.ToString("O") ?? "never"
            }
        });

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.CommerceApiKeys.Add(entity);
                db.AuditTrailEntries.Add(auditEntry);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        logger.LogInformation(
            "Created M2M Admin API key {KeyId} ({KeyPrefix}) by user {UserName} for store scope {StoreScope}.",
            entity.Id,
            entity.KeyPrefix,
            actorName,
            targetStoreId?.ToString("D") ?? "all");

        result.ResultObject = new CreateCommerceApiKeyResultDto
        {
            ApiKey = MapToDto(entity, DateTime.UtcNow, storeName),
            PlaintextKey = plaintextKey
        };
        return result;
    }

    public async Task<CrudResult<CommerceApiKeyDto>> UpdateAsync(
        UpdateCommerceApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CommerceApiKeyDto>();
        if (parameters == null)
        {
            result.AddErrorMessage("Update parameters are required.");
            return result;
        }

        var user = parameters.AuthorizingUser;
        if (!ValidateAuthorizingUser(user, result))
        {
            return result;
        }

        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        CommerceApiKey? existing;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existing = await readScope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct));
            readScope.Complete();
        }

        if (existing == null)
        {
            result.AddErrorMessage("API key not found.");
            return result;
        }

        var accessError = await EnsureUserCanManageKeyStoreAsync(user, existing.StoreId, ct);
        if (accessError != null)
        {
            result.AddErrorMessage(accessError);
            return result;
        }

        if (existing.IsRevoked)
        {
            result.AddErrorMessage("Revoked API keys cannot be modified.");
            return result;
        }

        if (existing.ExpiresAtUtc.HasValue && existing.ExpiresAtUtc.Value <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Expired API keys cannot be modified. Create a new key instead.");
            return result;
        }

        // Non-escalation guard: caller must hold every existing permission on the key before modifying
        // ANY security control (IP allowlist, expiry, rate limit, or scopes).
        var existingPermissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(existing.PermissionsJson);
        if (!TryValidatePermissions(existingPermissions, user, out _, out var existingPermError))
        {
            result.AddErrorMessage(existingPermError!);
            return result;
        }

        string? validatedName = null;
        if (parameters.Name != null)
        {
            validatedName = parameters.Name.Trim();
            if (string.IsNullOrWhiteSpace(validatedName))
            {
                result.AddErrorMessage("API key name cannot be empty.");
                return result;
            }

            if (validatedName.Length > MaxKeyNameLength)
            {
                result.AddErrorMessage($"API key name must be {MaxKeyNameLength} characters or fewer.");
                return result;
            }
        }

        string? validatedDescription = null;
        var hasDescriptionUpdate = parameters.Description != null;
        if (hasDescriptionUpdate)
        {
            validatedDescription = string.IsNullOrWhiteSpace(parameters.Description)
                ? null
                : parameters.Description!.Trim();
            if (validatedDescription is { Length: > MaxDescriptionLength })
            {
                result.AddErrorMessage($"Description must be {MaxDescriptionLength} characters or fewer.");
                return result;
            }
        }

        List<string>? canonicalPermissions = null;
        if (parameters.Permissions != null)
        {
            if (!TryValidatePermissions(parameters.Permissions, user, out canonicalPermissions, out var permError))
            {
                result.AddErrorMessage(permError!);
                return result;
            }
        }

        List<string>? normalizedCidrs = null;
        var hasIpUpdate = parameters.AllowedIpCidrs != null;
        if (hasIpUpdate)
        {
            if (!TryValidateAllowedIpCidrs(parameters.AllowedIpCidrs, out normalizedCidrs, out var ipError))
            {
                result.AddErrorMessage(ipError!);
                return result;
            }
        }

        DateTime? normalizedExpiryUtc = null;
        if (!parameters.ClearExpiration && parameters.ExpiresAtUtc.HasValue)
        {
            normalizedExpiryUtc = NormalizeToUtc(parameters.ExpiresAtUtc.Value);
            if (normalizedExpiryUtc.Value <= DateTime.UtcNow)
            {
                result.AddErrorMessage("Expiration date must be in the future.");
                return result;
            }
        }

        var actorName = FormatUserActorName(user);
        CommerceApiKey? updatedEntity = null;
        string? writeFailureMessage = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updatedEntity = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await ApplyApiKeyStoreScope(db.CommerceApiKeys, isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct);
                if (entity == null ||
                    entity.IsRevoked ||
                    (entity.ExpiresAtUtc.HasValue && entity.ExpiresAtUtc.Value <= DateTime.UtcNow))
                {
                    return null;
                }

                // Re-verify non-escalation inside the write transaction against the tracked entity's current permissions
                // to close any TOCTOU window between the pre-read and the write lock.
                var trackedPermissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(entity.PermissionsJson);
                if (!TryValidatePermissions(trackedPermissions, user, out _, out var trackedPermError))
                {
                    writeFailureMessage = trackedPermError;
                    return null;
                }

                if (validatedName != null)
                {
                    entity.Name = validatedName;
                }

                if (hasDescriptionUpdate)
                {
                    entity.Description = validatedDescription;
                }

                if (canonicalPermissions != null)
                {
                    entity.PermissionsJson = JsonSerializer.Serialize(canonicalPermissions);
                }

                if (parameters.RateLimitPerMinute.HasValue)
                {
                    entity.RateLimitPerMinute = Math.Clamp(
                        parameters.RateLimitPerMinute.Value,
                        MinRateLimitPerMinute,
                        MaxRateLimitPerMinute);
                }

                if (hasIpUpdate)
                {
                    entity.AllowedIpCidrsJson = normalizedCidrs!.Count > 0
                        ? JsonSerializer.Serialize(normalizedCidrs)
                        : null;
                }

                if (parameters.ClearExpiration)
                {
                    entity.ExpiresAtUtc = null;
                }
                else if (normalizedExpiryUtc.HasValue)
                {
                    entity.ExpiresAtUtc = normalizedExpiryUtc.Value;
                }

                entity.DateUpdatedUtc = DateTime.UtcNow;

                var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = entity.StoreId,
                    EntityType = "CommerceApiKey",
                    EntityId = entity.Id,
                    EntityReference = entity.KeyPrefix,
                    Action = AuditAction.Updated,
                    ActionDescription = $"Updated M2M Admin API key '{entity.Name}' ({entity.KeyPrefix}).",
                    UserId = user.Key,
                    UserName = actorName,
                    UserEmail = user.Email,
                    Source = "Backoffice",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["name"] = entity.Name,
                        ["rateLimitPerMinute"] = entity.RateLimitPerMinute,
                        ["permissions"] = string.Join(", ", CommerceApiKeyPrincipalHelper.DeserializeStringList(entity.PermissionsJson))
                    }
                });
                db.AuditTrailEntries.Add(auditEntry);

                await db.SaveChangesAsync(ct);
                return entity;
            });
            scope.Complete();
        }

        if (updatedEntity == null)
        {
            result.AddErrorMessage(writeFailureMessage ?? "API key not found or already revoked.");
            return result;
        }

        var storeNames = await LoadStoreNameMapAsync(ct);
        result.ResultObject = MapToDto(
            updatedEntity,
            DateTime.UtcNow,
            ResolveStoreName(updatedEntity.StoreId, storeNames));
        return result;
    }

    public async Task<CrudResult<CreateCommerceApiKeyResultDto>> RotateAsync(
        RotateCommerceApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CreateCommerceApiKeyResultDto>();
        var user = parameters.AuthorizingUser;
        if (!ValidateAuthorizingUser(user, result))
        {
            return result;
        }

        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        CommerceApiKey? existing;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existing = await readScope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct));
            readScope.Complete();
        }

        if (existing == null)
        {
            result.AddErrorMessage("API key not found.");
            return result;
        }

        var accessError = await EnsureUserCanManageKeyStoreAsync(user, existing.StoreId, ct);
        if (accessError != null)
        {
            result.AddErrorMessage(accessError);
            return result;
        }

        if (existing.IsRevoked)
        {
            result.AddErrorMessage("Revoked API keys cannot be rotated.");
            return result;
        }

        if (existing.ExpiresAtUtc.HasValue && existing.ExpiresAtUtc.Value <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Expired API keys cannot be rotated. Create a new key instead.");
            return result;
        }

        // Prevent a lower-privileged user from rotating a higher-privileged key to gain its credentials
        var existingPermissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(existing.PermissionsJson);
        if (!TryValidatePermissions(existingPermissions, user, out _, out var permError))
        {
            result.AddErrorMessage(permError!);
            return result;
        }

        var (plaintextKey, newPrefix, newSalt, newHash) = CommerceApiKeyCryptoHelper.GenerateKey();
        var oldPrefix = existing.KeyPrefix;
        var actorName = FormatUserActorName(user);
        CommerceApiKey? rotatedEntity = null;
        string? writeFailureMessage = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rotatedEntity = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await ApplyApiKeyStoreScope(db.CommerceApiKeys, isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct);
                if (entity == null ||
                    entity.IsRevoked ||
                    (entity.ExpiresAtUtc.HasValue && entity.ExpiresAtUtc.Value <= DateTime.UtcNow))
                {
                    return null;
                }

                // Re-verify non-escalation inside the write transaction against the tracked entity's current permissions
                // to close any TOCTOU window between the pre-read and the write lock.
                var trackedPermissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(entity.PermissionsJson);
                if (!TryValidatePermissions(trackedPermissions, user, out _, out var trackedPermError))
                {
                    writeFailureMessage = trackedPermError;
                    return null;
                }

                oldPrefix = entity.KeyPrefix;
                entity.KeyPrefix = newPrefix;
                entity.KeySalt = newSalt;
                entity.KeyHash = newHash;
                entity.DateUpdatedUtc = DateTime.UtcNow;

                var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = entity.StoreId,
                    EntityType = "CommerceApiKey",
                    EntityId = entity.Id,
                    EntityReference = newPrefix,
                    Action = AuditAction.Updated,
                    ActionDescription = $"Rotated M2M Admin API key '{entity.Name}' ({oldPrefix} -> {newPrefix}).",
                    UserId = user.Key,
                    UserName = actorName,
                    UserEmail = user.Email,
                    Source = "Backoffice",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["previousKeyPrefix"] = oldPrefix,
                        ["newKeyPrefix"] = newPrefix
                    }
                });
                db.AuditTrailEntries.Add(auditEntry);

                await db.SaveChangesAsync(ct);
                return entity;
            });
            scope.Complete();
        }

        if (rotatedEntity == null)
        {
            result.AddErrorMessage(writeFailureMessage ?? "API key not found or already revoked.");
            return result;
        }

        logger.LogInformation(
            "Rotated M2M Admin API key {KeyId} ({OldPrefix} -> {NewPrefix}) by user {UserName}.",
            rotatedEntity.Id,
            oldPrefix,
            newPrefix,
            actorName);

        var storeNames = await LoadStoreNameMapAsync(ct);
        result.ResultObject = new CreateCommerceApiKeyResultDto
        {
            ApiKey = MapToDto(rotatedEntity, DateTime.UtcNow, ResolveStoreName(rotatedEntity.StoreId, storeNames)),
            PlaintextKey = plaintextKey
        };
        return result;
    }

    public async Task<CrudResult<bool>> RevokeAsync(
        RevokeCommerceApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var user = parameters.AuthorizingUser;
        if (!ValidateAuthorizingUser(user, result))
        {
            return result;
        }

        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        CommerceApiKey? existing;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existing = await readScope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct));
            readScope.Complete();
        }

        if (existing == null)
        {
            result.AddErrorMessage("API key not found.");
            return result;
        }

        var accessError = await EnsureUserCanManageKeyStoreAsync(user, existing.StoreId, ct);
        if (accessError != null)
        {
            result.AddErrorMessage(accessError);
            return result;
        }

        var now = DateTime.UtcNow;
        var actorName = FormatUserActorName(user);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var found = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await ApplyApiKeyStoreScope(db.CommerceApiKeys, isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct);
                if (entity == null)
                {
                    return false;
                }

                if (!entity.IsRevoked)
                {
                    entity.IsRevoked = true;
                    entity.RevokedAtUtc = now;
                    entity.RevokedByUserKey = user.Key;
                    entity.RevokedByUserName = actorName;
                    entity.DateUpdatedUtc = now;

                    var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                    {
                        StoreId = entity.StoreId,
                        EntityType = "CommerceApiKey",
                        EntityId = entity.Id,
                        EntityReference = entity.KeyPrefix,
                        Action = AuditAction.AccessRevoked,
                        ActionDescription = $"Revoked M2M Admin API key '{entity.Name}' ({entity.KeyPrefix}).",
                        UserId = user.Key,
                        UserName = actorName,
                        UserEmail = user.Email,
                        Source = "Backoffice"
                    });
                    db.AuditTrailEntries.Add(auditEntry);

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

        logger.LogInformation(
            "Revoked M2M Admin API key {KeyId} ({KeyPrefix}) by user {UserName}.",
            existing.Id,
            existing.KeyPrefix,
            actorName);

        result.ResultObject = true;
        return result;
    }

    public async Task<CrudResult<bool>> DeleteAsync(
        RevokeCommerceApiKeyParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var user = parameters.AuthorizingUser;
        if (!ValidateAuthorizingUser(user, result))
        {
            return result;
        }

        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        CommerceApiKey? existing;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existing = await readScope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct));
            readScope.Complete();
        }

        if (existing == null)
        {
            result.AddErrorMessage("API key not found.");
            return result;
        }

        var isExpired = existing.ExpiresAtUtc.HasValue && existing.ExpiresAtUtc.Value <= DateTime.UtcNow;
        if (!existing.IsRevoked && !isExpired)
        {
            result.AddErrorMessage("Revoke an active API key before deleting it.");
            return result;
        }

        var accessError = await EnsureUserCanManageKeyStoreAsync(user, existing.StoreId, ct);
        if (accessError != null)
        {
            result.AddErrorMessage(accessError);
            return result;
        }

        var actorName = FormatUserActorName(user);
        string? deleteBlockReason = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await ApplyApiKeyStoreScope(db.CommerceApiKeys, isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == parameters.Id, ct);
                if (entity == null)
                {
                    return false;
                }

                var entityIsExpired = entity.ExpiresAtUtc.HasValue && entity.ExpiresAtUtc.Value <= DateTime.UtcNow;
                if (!entity.IsRevoked && !entityIsExpired)
                {
                    deleteBlockReason = "Revoke an active API key before deleting it.";
                    return false;
                }

                var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = entity.StoreId,
                    EntityType = "CommerceApiKey",
                    EntityId = entity.Id,
                    EntityReference = entity.KeyPrefix,
                    Action = AuditAction.Deleted,
                    ActionDescription = $"Deleted M2M Admin API key '{entity.Name}' ({entity.KeyPrefix}).",
                    UserId = user.Key,
                    UserName = actorName,
                    UserEmail = user.Email,
                    Source = "Backoffice"
                });
                db.AuditTrailEntries.Add(auditEntry);
                db.CommerceApiKeys.Remove(entity);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();

            if (!deleted)
            {
                result.AddErrorMessage(deleteBlockReason ?? "API key not found.");
                return result;
            }
        }

        result.ResultObject = true;
        return result;
    }

    public async Task<CommerceApiKeyListDto> ListAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        List<CommerceApiKey> entities;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            entities = await scope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .OrderByDescending(k => k.DateCreatedUtc)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var storeNames = await LoadStoreNameMapAsync(ct);
        var items = entities
            .Select(e => MapToDto(e, now, ResolveStoreName(e.StoreId, storeNames)))
            .ToList();

        return new CommerceApiKeyListDto
        {
            Items = items,
            TotalCount = items.Count
        };
    }

    public async Task<CommerceApiKeyDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var isMultiStore = await IsMultiStoreDeploymentAsync(ct);
        CommerceApiKey? entity;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            entity = await scope.ExecuteWithContextAsync(async db =>
                await ApplyApiKeyStoreScope(db.CommerceApiKeys.AsNoTracking(), isMultiStore)
                    .FirstOrDefaultAsync(k => k.Id == id, ct));
            scope.Complete();
        }

        if (entity == null)
        {
            return null;
        }

        var storeNames = await LoadStoreNameMapAsync(ct);
        return MapToDto(entity, DateTime.UtcNow, ResolveStoreName(entity.StoreId, storeNames));
    }

    public async Task<CommerceApiKey?> AuthenticateAsync(
        string rawKey,
        string? remoteIpAddress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawKey) ||
            !rawKey.StartsWith(CommerceApiKeyAuthenticationDefaults.LiveKeyPrefix, StringComparison.Ordinal) ||
            rawKey.Length < CommerceApiKeyCryptoHelper.PrefixLength + 8)
        {
            return null;
        }

        var keyPrefix = CommerceApiKeyCryptoHelper.ExtractPrefix(rawKey);
        var now = DateTime.UtcNow;

        CommerceApiKey? candidate;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            candidate = await readScope.ExecuteWithContextAsync(async db =>
                await db.CommerceApiKeys
                    .AsNoTracking()
                    .FirstOrDefaultAsync(k => k.KeyPrefix == keyPrefix, ct));
            readScope.Complete();
        }

        if (candidate == null ||
            candidate.IsRevoked ||
            candidate.RevokedAtUtc != null ||
            (candidate.ExpiresAtUtc.HasValue && candidate.ExpiresAtUtc.Value <= now))
        {
            return null;
        }

        if (!CommerceApiKeyCryptoHelper.VerifySaltedHash(rawKey, candidate.KeySalt, candidate.KeyHash))
        {
            return null;
        }

        var allowedCidrs = CommerceApiKeyPrincipalHelper.DeserializeStringList(candidate.AllowedIpCidrsJson);
        if (allowedCidrs.Count > 0 && !CommerceApiKeyCryptoHelper.IsIpAllowed(remoteIpAddress, allowedCidrs))
        {
            logger.LogWarning(
                "Rejected M2M API key {KeyPrefix} because remote IP did not match IP allowlist.",
                candidate.KeyPrefix);
            return null;
        }

        // Throttled best-effort last-used telemetry guarded by an atomic per-key CAS gate
        // so concurrent read bursts never trigger a SQLite write-lock thundering herd.
        if ((!candidate.LastUsedAtUtc.HasValue || (now - candidate.LastUsedAtUtc.Value) >= TimeSpan.FromMinutes(1)) &&
            TryClaimLastUsedUpdateWindow(candidate.Id, now.Ticks))
        {
            try
            {
                var ipHash = _ipHasher.Hash(remoteIpAddress);
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync(async db =>
                    await db.CommerceApiKeys
                        .Where(k => k.Id == candidate.Id)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(k => k.LastUsedAtUtc, now)
                            .SetProperty(k => k.LastUsedIpHash, ipHash), ct));
                writeScope.Complete();
                candidate.LastUsedAtUtc = now;
                candidate.LastUsedIpHash = ipHash;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Skipped throttled LastUsedAtUtc update for API key {KeyId}.", candidate.Id);
            }
        }

        return candidate;
    }

    private bool ValidateAuthorizingUser<T>(IUser? user, CrudResult<T> result)
    {
        if (user == null || !user.IsApproved || user.IsLockedOut)
        {
            result.AddErrorMessage("An active, approved Backoffice user is required to manage M2M Admin API keys.");
            return false;
        }

        if (!permissionEvaluator.HasSectionAccess(user))
        {
            result.AddErrorMessage("You do not have access to the Merchello section.");
            return false;
        }

        return true;
    }

    private async Task<(Guid? StoreId, string? StoreName, string? Error)> ResolveAndAuthorizeTargetStoreAsync(
        IUser user,
        Guid? requestedStoreId,
        bool useExplicitStoreScope,
        CancellationToken ct)
    {
        Guid? targetStoreId;
        if (useExplicitStoreScope)
        {
            targetStoreId = requestedStoreId.HasValue && requestedStoreId.Value != Guid.Empty
                ? requestedStoreId.Value
                : null;
        }
        else if (storeContext?.IsAllStoresScope == true)
        {
            targetStoreId = null;
        }
        else
        {
            targetStoreId = storeContext?.GetStampStoreId();
        }

        if (targetStoreId.HasValue)
        {
            if (multiStoreService != null)
            {
                var store = await multiStoreService.GetStoreByIdAsync(targetStoreId.Value, ct);
                if (store == null || !store.IsActive)
                {
                    return (null, null, "The selected store was not found or is inactive.");
                }

                if (!permissionEvaluator.HasStoreAccess(user, store))
                {
                    return (null, null, $"You do not have permission to create an API key for store '{store.DisplayName}'.");
                }

                return (store.Id, store.DisplayName, null);
            }

            return (targetStoreId.Value, null, null);
        }

        // Global / All Stores API key: require Administrator or access to all active stores
        if (permissionEvaluator.IsAdministrator(user))
        {
            return (null, null, null);
        }

        if (multiStoreService != null)
        {
            var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
            if (allStores.Count <= 1)
            {
                return (null, null, null);
            }

            var accessible = permissionEvaluator.FilterAccessibleStores(user, allStores);
            if (accessible.Count >= allStores.Count)
            {
                return (null, null, null);
            }

            return (null, null, "Creating an All Stores API key requires Administrator access or access to every active store.");
        }

        return (null, null, null);
    }

    private async Task<string?> EnsureUserCanManageKeyStoreAsync(
        IUser user,
        Guid? keyStoreId,
        CancellationToken ct)
    {
        if (permissionEvaluator.IsAdministrator(user))
        {
            return null;
        }

        if (multiStoreService == null)
        {
            return null;
        }

        if (keyStoreId.HasValue)
        {
            var store = await multiStoreService.GetStoreByIdAsync(keyStoreId.Value, ct);
            if (store != null && !permissionEvaluator.HasStoreAccess(user, store))
            {
                return $"You do not have permission to manage API keys for store '{store.DisplayName}'.";
            }

            return null;
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        if (allStores.Count <= 1)
        {
            return null;
        }

        var accessible = permissionEvaluator.FilterAccessibleStores(user, allStores);
        return accessible.Count >= allStores.Count
            ? null
            : "Managing an All Stores API key requires Administrator access or access to every active store.";
    }

    private bool TryValidatePermissions(
        IReadOnlyCollection<string>? requestedPermissions,
        IUser authorizingUser,
        out List<string> canonicalPermissions,
        out string? error)
    {
        canonicalPermissions = [];
        error = null;

        if (requestedPermissions == null || requestedPermissions.Count == 0)
        {
            error = "At least one permission scope must be selected.";
            return false;
        }

        var isAdmin = permissionEvaluator.IsAdministrator(authorizingUser);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requestedPermissions)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (string.Equals(trimmed, MerchelloPermissions.Payments.Refund, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Permission '{MerchelloPermissions.Payments.Refund}' cannot be assigned to M2M API keys because refunds enforce per-user store-currency caps and require a Backoffice user session.";
                return false;
            }

            if (!AssignablePermissionCanonicalMap.TryGetValue(trimmed, out var canonical))
            {
                error = $"Unknown or unsupported permission scope '{trimmed}'.";
                return false;
            }

            if (!isAdmin && !UserExplicitlyHoldsPermission(authorizingUser, canonical))
            {
                error = $"Cannot grant permission '{canonical}' because your Umbraco user lacks this permission.";
                return false;
            }

            if (seen.Add(canonical))
            {
                canonicalPermissions.Add(canonical);
            }
        }

        if (canonicalPermissions.Count == 0)
        {
            error = "At least one valid permission scope must be selected.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Verifies that a non-admin caller explicitly holds <paramref name="permission"/> via their Umbraco user groups.
    /// Never relies on <see cref="IMerchelloPermissionEvaluator.GetEffectivePermissions"/> or <c>AuditOnly</c>/<c>LegacySectionOnly</c>
    /// fallback grants so permissive enforcement modes can never be converted into permanent high-privilege M2M API keys.
    /// </summary>
    private bool UserExplicitlyHoldsPermission(IUser user, string permission)
    {
        if (permissionEvaluator.IsAdministrator(user))
        {
            return true;
        }

        if (!permissionEvaluator.HasExplicitPermission(user, permission))
        {
            return false;
        }

        if (user.Groups == null)
        {
            return false;
        }

        foreach (var group in user.Groups)
        {
            if (group.Permissions != null &&
                group.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryValidateAllowedIpCidrs(
        IReadOnlyCollection<string>? entries,
        out List<string> normalized,
        out string? error)
    {
        if (!CommerceApiKeyCryptoHelper.TryNormalizeIpAllowlist(entries, out normalized, out error))
        {
            return false;
        }

        if (normalized.Count > MaxAllowedIpEntries)
        {
            error = $"At most {MaxAllowedIpEntries} IP/CIDR entries may be configured per API key.";
            return false;
        }

        return true;
    }

    private static (DateTime? ExpiresAtUtc, string? Error) ResolveExpiration(int? expiresInDays, DateTime? explicitExpiresAtUtc)
    {
        if (explicitExpiresAtUtc.HasValue)
        {
            var utc = NormalizeToUtc(explicitExpiresAtUtc.Value);
            if (utc <= DateTime.UtcNow)
            {
                return (null, "Expiration date must be in the future.");
            }

            return (utc, null);
        }

        if (expiresInDays.HasValue)
        {
            if (expiresInDays.Value is < MinExpiryDays or > MaxExpiryDays)
            {
                return (null, $"Expiration days must be between {MinExpiryDays} and {MaxExpiryDays}.");
            }

            return (DateTime.UtcNow.AddDays(expiresInDays.Value), null);
        }

        return (null, null);
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static bool TryClaimLastUsedUpdateWindow(Guid keyId, long nowTicks)
    {
        if (LastUsedWriteGateUtcTicks.Count > 10_000)
        {
            var staleThreshold = nowTicks - (LastUsedThrottleTicks * 5);
            foreach (var entry in LastUsedWriteGateUtcTicks)
            {
                if (entry.Value < staleThreshold)
                {
                    LastUsedWriteGateUtcTicks.TryRemove(entry.Key, out _);
                }
            }
        }

        while (true)
        {
            if (!LastUsedWriteGateUtcTicks.TryGetValue(keyId, out var lastTicks))
            {
                if (LastUsedWriteGateUtcTicks.TryAdd(keyId, nowTicks))
                {
                    return true;
                }

                continue;
            }

            if ((nowTicks - lastTicks) < LastUsedThrottleTicks)
            {
                return false;
            }

            if (LastUsedWriteGateUtcTicks.TryUpdate(keyId, nowTicks, lastTicks))
            {
                return true;
            }
        }
    }

    private async Task<bool> IsMultiStoreDeploymentAsync(CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return false;
        }

        var activeStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        return activeStores.Count > 1;
    }

    /// <summary>
    /// On CommerceApiKey, <c>StoreId == null</c> explicitly represents an All-Stores Global Key.
    /// In multi-store deployments, never leak Global Keys to callers viewing a single store (even Default Store)
    /// or a restricted store subset — include <c>StoreId == null</c> ONLY for unrestricted All-Stores scopes
    /// (or single-store installs where there is no All-Stores switcher).
    /// </summary>
    private IQueryable<CommerceApiKey> ApplyApiKeyStoreScope(
        IQueryable<CommerceApiKey> query,
        bool isMultiStore)
    {
        if (storeContext == null)
        {
            return query;
        }

        var filter = storeContext.GetScopeFilter();
        if (filter.IsUnrestrictedAllStores)
        {
            return query;
        }

        if (!isMultiStore)
        {
            return query.ApplyStoreScope(filter, k => k.StoreId);
        }

        if (filter.IsAllStores && filter.AllowedStoreIds != null)
        {
            var allowed = filter.AllowedStoreIds.ToList();
            return allowed.Count == 0
                ? query.Where(_ => false)
                : query.Where(k => k.StoreId.HasValue && allowed.Contains(k.StoreId.Value));
        }

        return query.Where(k => k.StoreId == filter.StoreId);
    }

    private async Task<Dictionary<Guid, string>> LoadStoreNameMapAsync(CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return [];
        }

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
        return stores.ToDictionary(s => s.Id, s => s.DisplayName);
    }

    private static string? ResolveStoreName(Guid? storeId, Dictionary<Guid, string> storeNames) =>
        storeId.HasValue && storeNames.TryGetValue(storeId.Value, out var name) ? name : null;

    private static string FormatUserActorName(IUser user) =>
        !string.IsNullOrWhiteSpace(user.Username)
            ? user.Username
            : (!string.IsNullOrWhiteSpace(user.Name) ? user.Name : user.Key.ToString("N"));

    private static CommerceApiKeyDto MapToDto(CommerceApiKey entity, DateTime now, string? storeName)
    {
        var isExpired = entity.ExpiresAtUtc.HasValue && entity.ExpiresAtUtc.Value <= now;
        var isActive = !entity.IsRevoked && !isExpired;
        var (statusLabel, statusCssClass) = entity.IsRevoked
            ? ("Revoked", "badge-danger")
            : isExpired
                ? ("Expired", "badge-warning")
                : ("Active", "badge-positive");

        return new CommerceApiKeyDto
        {
            Id = entity.Id,
            StoreId = entity.StoreId,
            StoreName = storeName,
            Name = entity.Name,
            Description = entity.Description,
            KeyPrefix = entity.KeyPrefix,
            Permissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(entity.PermissionsJson),
            RateLimitPerMinute = entity.RateLimitPerMinute,
            AllowedIpCidrs = CommerceApiKeyPrincipalHelper.DeserializeStringList(entity.AllowedIpCidrsJson),
            ExpiresAtUtc = entity.ExpiresAtUtc,
            LastUsedAtUtc = entity.LastUsedAtUtc,
            IsRevoked = entity.IsRevoked,
            RevokedAtUtc = entity.RevokedAtUtc,
            RevokedByUserName = entity.RevokedByUserName,
            CreatedByUserName = entity.CreatedByUserName,
            IsActive = isActive,
            IsExpired = isExpired,
            StatusLabel = statusLabel,
            StatusCssClass = statusCssClass,
            DateCreatedUtc = entity.DateCreatedUtc,
            DateUpdatedUtc = entity.DateUpdatedUtc
        };
    }
}
