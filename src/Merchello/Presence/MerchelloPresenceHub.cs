using System.Security.Claims;
using Merchello.Authorization;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Presence.Dtos;
using Merchello.Presence.Models;
using Merchello.Presence.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;

namespace Merchello.Presence;

[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]
public sealed class MerchelloPresenceHub(
    IPresenceTrackingService presenceService,
    IUserService userService,
    IAuthorizationHelper? authorizationHelper = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IInvoiceService? invoiceService = null,
    IProductService? productService = null,
    IMerchelloMultiStoreService? multiStoreService = null) : Hub
{
    private const int MaxEntityKeyLength = 128;
    private const int MaxEntityPrefixLength = 32;

    public override async Task OnConnectedAsync()
    {
        presenceService.RegisterConnection(Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public async Task JoinEntity(string? entityKey)
    {
        if (!IsValidEntityKey(entityKey))
        {
            return;
        }

        var userKey = GetUserKey();
        if (userKey == Guid.Empty || Context.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        var user = await ResolveUserAsync(userKey);
        if (user == null || Context.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        if (!await CanJoinEntityAsync(entityKey!, user, Context.ConnectionAborted))
        {
            return;
        }

        if (Context.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        var displayName = user.Name ?? "Unknown";
        var avatarUrls = string.IsNullOrEmpty(user.Avatar) ? [] : new[] { user.Avatar };

        var record = new EntityPresenceRecord(
            userKey,
            displayName,
            avatarUrls,
            Context.ConnectionId,
            DateTimeOffset.UtcNow);

        // Require the connection to still be active (protects against OnDisconnectedAsync firing during authorization/lookups)
        // and enforces the per-connection entity cap.
        if (!presenceService.Join(entityKey!, record, requireActiveConnection: true))
        {
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, entityKey!);

        if (Context.ConnectionAborted.IsCancellationRequested)
        {
            presenceService.Leave(entityKey!, Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, entityKey!);
            return;
        }

        await BroadcastPresence(entityKey!);
    }

    public async Task LeaveEntity(string? entityKey)
    {
        if (!IsValidEntityKey(entityKey))
        {
            return;
        }

        var wasPresent = presenceService.Leave(entityKey!, Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, entityKey!);

        if (wasPresent)
        {
            await BroadcastPresence(entityKey!);
        }
    }

    public Task Heartbeat()
    {
        presenceService.Heartbeat(Context.ConnectionId);
        return Task.CompletedTask;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var affectedEntityKeys = presenceService.LeaveAll(Context.ConnectionId);

        foreach (var entityKey in affectedEntityKeys)
        {
            await BroadcastPresence(entityKey);
        }

        await base.OnDisconnectedAsync(exception);
    }

    private async Task BroadcastPresence(string entityKey)
    {
        var records = presenceService.GetPresence(entityKey);
        var users = DeduplicateByUser(records);
        await Clients.Group(entityKey).SendAsync("PresenceUpdated", entityKey, users);
    }

    private static List<PresenceUserDto> DeduplicateByUser(IReadOnlyList<EntityPresenceRecord> records) =>
        records
            .GroupBy(r => r.UserKey)
            .Select(g => g.OrderByDescending(r => r.LastSeen).First())
            .Select(r => new PresenceUserDto(r.UserKey.ToString(), r.DisplayName, r.AvatarUrls))
            .ToList();

    private async Task<IUser?> ResolveUserAsync(Guid userKey)
    {
        if (Context.User != null &&
            authorizationHelper != null &&
            authorizationHelper.TryGetUmbracoUser(Context.User, out IUser? authUser) &&
            authUser != null)
        {
            return authUser;
        }

        return await userService.GetAsync(userKey);
    }

    private async Task<bool> CanJoinEntityAsync(string entityKey, IUser user, CancellationToken ct)
    {
        if (permissionEvaluator == null)
        {
            return false;
        }

        var separatorIndex = entityKey.IndexOf(':');
        if (separatorIndex <= 0 || separatorIndex >= entityKey.Length - 1)
        {
            return false;
        }

        var prefix = entityKey[..separatorIndex];
        var idPart = entityKey[(separatorIndex + 1)..];
        var requiredPermission = ResolveRequiredPermission(prefix);
        if (requiredPermission == null || !permissionEvaluator.HasPermission(user, requiredPermission))
        {
            return false;
        }

        if (multiStoreService == null || permissionEvaluator.IsAdministrator(user))
        {
            return true;
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
        if (allStores.Count == 0)
        {
            return true;
        }

        var accessibleStores = permissionEvaluator.FilterAccessibleStores(user, allStores);
        if (accessibleStores.Count == 0)
        {
            return false;
        }

        if (!Guid.TryParse(idPart, out var entityGuid))
        {
            return true;
        }

        if (prefix.Equals("invoice", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("order", StringComparison.OrdinalIgnoreCase))
        {
            if (invoiceService == null)
            {
                return false;
            }

            Core.Accounting.Models.Invoice? invoice;
            if (prefix.Equals("invoice", StringComparison.OrdinalIgnoreCase))
            {
                invoice = await invoiceService.GetInvoiceAsync(entityGuid, ct);
            }
            else
            {
                var order = await invoiceService.GetOrderWithDetailsAsync(entityGuid, ct);
                invoice = order?.Invoice;
                if (invoice == null && order != null && order.InvoiceId != Guid.Empty)
                {
                    invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
                }
            }

            if (invoice == null)
            {
                return false;
            }

            var targetStore = invoice.StoreId.HasValue
                ? allStores.FirstOrDefault(s => s.Id == invoice.StoreId.Value)
                : allStores.FirstOrDefault(s => s.IsDefault);
            return targetStore != null && permissionEvaluator.HasStoreAccess(user, targetStore);
        }

        if (prefix.Equals("product", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("product-root", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("productroot", StringComparison.OrdinalIgnoreCase))
        {
            if (accessibleStores.Any(s => !s.RestrictCatalogToAssignedProducts))
            {
                return true;
            }

            Guid? resolvedRootId = null;
            if (productService != null)
            {
                var lookups = await productService.GetVariantLookupsAsync([entityGuid], ct);
                var match = lookups.FirstOrDefault(l => l.Id == entityGuid);
                if (match is { Found: true, ProductRootId: not null })
                {
                    resolvedRootId = match.ProductRootId.Value;
                }
            }

            foreach (var store in accessibleStores)
            {
                var assignedIds = await multiStoreService.GetStoreProductIdsAsync(store.Id, ct);
                if (assignedIds.Contains(entityGuid) ||
                    (resolvedRootId.HasValue && assignedIds.Contains(resolvedRootId.Value)))
                {
                    return true;
                }
            }

            return false;
        }

        if (prefix.Equals("warehouse", StringComparison.OrdinalIgnoreCase))
        {
            if (accessibleStores.Any(s => !s.RestrictWarehousesToAssigned))
            {
                return true;
            }

            foreach (var store in accessibleStores)
            {
                var assignedIds = await multiStoreService.GetStoreWarehouseIdsAsync(store.Id, ct);
                if (assignedIds.Contains(entityGuid))
                {
                    return true;
                }
            }

            return false;
        }

        if (prefix.Equals("store", StringComparison.OrdinalIgnoreCase))
        {
            var targetStore = allStores.FirstOrDefault(s => s.Id == entityGuid);
            return targetStore != null && permissionEvaluator.HasStoreAccess(user, targetStore);
        }

        return true;
    }

    private static string? ResolveRequiredPermission(string prefix) =>
        prefix.ToLowerInvariant() switch
        {
            "invoice" or "order" => MerchelloPermissions.Orders.Read,
            "product" or "product-root" or "productroot" or "collection" => MerchelloPermissions.Catalog.Read,
            "customer" or "segment" => MerchelloPermissions.Customers.Read,
            "discount" or "upsell" or "gift-card" or "giftcard" => MerchelloPermissions.Discounts.Read,
            "warehouse" or "supplier" or "settings" or "store" => MerchelloPermissions.Settings.Read,
            _ => null
        };

    private Guid GetUserKey()
    {
        var claim = Context.User?.FindFirst(Constants.Security.OpenIdDictSubClaimType)
                    ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier);

        return claim is not null && Guid.TryParse(claim.Value, out var key) ? key : Guid.Empty;
    }

    private static bool IsValidEntityKey(string? entityKey)
    {
        if (string.IsNullOrWhiteSpace(entityKey) || entityKey.Length > MaxEntityKeyLength)
        {
            return false;
        }

        var separatorIndex = entityKey.IndexOf(':');
        if (separatorIndex <= 0 || separatorIndex > MaxEntityPrefixLength || separatorIndex == entityKey.Length - 1)
        {
            return false;
        }

        for (var i = 0; i < entityKey.Length; i++)
        {
            if (i == separatorIndex)
            {
                continue;
            }

            var c = entityKey[i];
            var isValid = (c >= 'a' && c <= 'z') ||
                          (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') ||
                          c == '-' ||
                          c == '_' ||
                          (i > separatorIndex && c == '.');
            if (!isValid)
            {
                return false;
            }
        }

        return true;
    }
}
