using System.Reflection;
using Merchello.Automate.Configuration;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Automate.Security;

/// <summary>
/// Enforces Merchello granular RBAC permissions (<see cref="MerchelloRequiredPermissionAttribute"/>),
/// host financial-mutation opt-in, and store-level RBAC across all Merchello actions executed by Umbraco Automate.
/// </summary>
public sealed class MerchelloAutomateAuthorizationMiddleware(
    IMerchelloAutomateAuthorizer authorizer,
    IServiceScopeFactory? serviceScopeFactory = null) : IActionMiddleware
{
    public async Task<ActionResult> ApplyAsync(
        ActionContext context,
        ActionMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        var action = context.Action;
        if (action is null)
        {
            return await next(context, cancellationToken);
        }

        var isMerchelloAction =
            !string.IsNullOrWhiteSpace(context.ActionAlias) &&
            context.ActionAlias.StartsWith(MerchelloAutomateConstants.AliasPrefix, StringComparison.OrdinalIgnoreCase);

        var permissionAttribute = action.GetType().GetCustomAttribute<MerchelloRequiredPermissionAttribute>(inherit: true);
        if (!isMerchelloAction && permissionAttribute is null)
        {
            return await next(context, cancellationToken);
        }

        var requiredPermissions = permissionAttribute?.Permissions ?? [];
        var requiresFinancialMutation = permissionAttribute?.RequiresFinancialMutation ?? false;

        var authorization = await authorizer.AuthorizeActionAsync(
            context,
            requiredPermissions,
            requiresFinancialMutation,
            cancellationToken);

        if (!authorization.Authorized)
        {
            var reason = authorization.FailureReason ?? "Workspace Service Account is not authorized for this Merchello action.";
            context.LogError(reason);
            return ActionResult.Failed(
                new UnauthorizedAccessException(reason),
                StepRunErrorCategory.Authentication);
        }

        var requestedStore = ExtractStoreIdSetting(context.Settings);
        Guid? requestedStoreId = null;
        if (!string.IsNullOrWhiteSpace(requestedStore))
        {
            requestedStoreId = await ResolveStoreIdAsync(requestedStore, cancellationToken);
            if (!requestedStoreId.HasValue || requestedStoreId.Value == Guid.Empty)
            {
                var reason = $"Requested store '{requestedStore}' was not found or is inactive.";
                context.LogError(reason);
                return ActionResult.Failed(
                    new UnauthorizedAccessException(reason),
                    StepRunErrorCategory.Authentication);
            }
        }

        List<Guid> entityStoreIds = [];
        if (serviceScopeFactory is not null)
        {
            entityStoreIds = await ResolveTargetEntityStoreIdsAsync(context.Settings, cancellationToken);
        }

        if (entityStoreIds.Count > 1)
        {
            const string reason = "Target entities belong to different stores; cross-store action execution is not allowed.";
            context.LogError(reason);
            return ActionResult.Failed(
                new UnauthorizedAccessException(reason),
                StepRunErrorCategory.Authentication);
        }

        Guid? entityStoreId = entityStoreIds.Count == 1 ? entityStoreIds[0] : null;

        if (requestedStoreId.HasValue &&
            entityStoreId.HasValue &&
            entityStoreId.Value != Guid.Empty &&
            requestedStoreId.Value != entityStoreId.Value)
        {
            const string reason = "Requested store does not match the target entity's owning store.";
            context.LogError(reason);
            return ActionResult.Failed(
                new UnauthorizedAccessException(reason),
                StepRunErrorCategory.Authentication);
        }

        var resolvedStoreId = requestedStoreId ?? entityStoreId;
        if ((!resolvedStoreId.HasValue || resolvedStoreId.Value == Guid.Empty) && serviceScopeFactory is not null)
        {
            resolvedStoreId = await ResolveDefaultStoreIdAsync(cancellationToken);
        }

        if (resolvedStoreId.HasValue && resolvedStoreId.Value != Guid.Empty)
        {
            var serviceAccount = await authorizer.ResolveServiceAccountAsync(context, cancellationToken);
            var storeAuth = await authorizer.AuthorizeStoreAccessAsync(
                serviceAccount,
                resolvedStoreId.Value,
                cancellationToken);
            if (!storeAuth.Authorized)
            {
                var reason = storeAuth.FailureReason ?? "Workspace Service Account does not have access to the requested store.";
                context.LogError(reason);
                return ActionResult.Failed(
                    new UnauthorizedAccessException(reason),
                    StepRunErrorCategory.Authentication);
            }

            if (serviceScopeFactory is not null)
            {
                var allowlistError = await ValidateCatalogAndWarehouseAllowlistsAsync(
                    resolvedStoreId.Value,
                    context.Settings,
                    cancellationToken);
                if (allowlistError is not null)
                {
                    context.LogError(allowlistError);
                    return ActionResult.Failed(
                        new UnauthorizedAccessException(allowlistError),
                        StepRunErrorCategory.Authentication);
                }
            }
        }

        return await next(context, cancellationToken);
    }

    private static string? ExtractStoreIdSetting(object? settings)
    {
        if (settings is null)
        {
            return null;
        }

        if (settings is IReadOnlyDictionary<string, object?> dict &&
            dict.TryGetValue("StoreId", out var dictVal))
        {
            return dictVal?.ToString()?.Trim();
        }

        var prop = settings.GetType().GetProperty("StoreId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        return prop?.GetValue(settings)?.ToString()?.Trim();
    }

    private async Task<Guid?> ResolveStoreIdAsync(string storeIdOrKey, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(storeIdOrKey, out var parsedId) && parsedId != Guid.Empty)
        {
            if (serviceScopeFactory is null)
            {
                return parsedId;
            }

            using var idScope = serviceScopeFactory.CreateScope();
            var idMultiStoreService = idScope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
            if (idMultiStoreService is null)
            {
                return parsedId;
            }

            var storeById = await idMultiStoreService.GetStoreByIdAsync(parsedId, cancellationToken);
            return storeById is { IsActive: true } ? storeById.Id : null;
        }

        if (serviceScopeFactory is null)
        {
            return null;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
        if (multiStoreService is null)
        {
            return null;
        }

        var store = await multiStoreService.GetStoreByKeyAsync(storeIdOrKey, cancellationToken);
        return store is { IsActive: true } ? store.Id : null;
    }

    private async Task<Guid?> ResolveDefaultStoreIdAsync(CancellationToken cancellationToken)
    {
        if (serviceScopeFactory is null)
        {
            return null;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
        if (multiStoreService is null)
        {
            return null;
        }

        var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
        return defaultStore?.Id;
    }

    private async Task<List<Guid>> ResolveTargetEntityStoreIdsAsync(object? settings, CancellationToken cancellationToken)
    {
        if (serviceScopeFactory is null || settings is null)
        {
            return [];
        }

        using var scope = serviceScopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var multiStoreService = sp.GetService<IMerchelloMultiStoreService>();
        if (multiStoreService is null)
        {
            return [];
        }

        // Lookup each supplied entity's owning store across all stores so store-scoped services don't hide secondary-store IDs during RBAC resolution.
        using var allStoresLookupScope = sp.GetService<IStoreContext>()?.BeginAllStoresScope();

        var resolvedStores = new HashSet<Guid>();
        Guid? cachedDefaultStoreId = null;
        var defaultStoreLoaded = false;

        async Task RecordFoundEntityStoreAsync(Guid? rawStoreId)
        {
            if (rawStoreId.HasValue && rawStoreId.Value != Guid.Empty)
            {
                resolvedStores.Add(rawStoreId.Value);
                return;
            }

            if (!defaultStoreLoaded)
            {
                defaultStoreLoaded = true;
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                cachedDefaultStoreId = defaultStore?.Id;
            }

            if (cachedDefaultStoreId.HasValue && cachedDefaultStoreId.Value != Guid.Empty)
            {
                resolvedStores.Add(cachedDefaultStoreId.Value);
            }
        }

        // Evaluate EVERY supplied entity ID independently (never else-if) so dual-ID settings cannot smuggle a cross-store entity.
        if (TryExtractGuidSetting(settings, "InvoiceId", out var invoiceId))
        {
            var invService = sp.GetService<IInvoiceService>();
            var inv = invService is not null ? await invService.GetInvoiceAsync(invoiceId, cancellationToken) : null;
            if (inv is not null)
            {
                await RecordFoundEntityStoreAsync(inv.StoreId);
            }
        }

        if (TryExtractGuidSetting(settings, "OrderId", out var orderId))
        {
            var invService = sp.GetService<IInvoiceService>();
            var order = invService is not null ? await invService.GetOrderWithDetailsAsync(orderId, cancellationToken) : null;
            if (order is not null)
            {
                await RecordFoundEntityStoreAsync(order.StoreId ?? order.Invoice?.StoreId);
            }
        }

        if (TryExtractGuidSetting(settings, "PaymentId", out var paymentId))
        {
            var payService = sp.GetService<IPaymentService>();
            var invService = sp.GetService<IInvoiceService>();
            var payment = payService is not null ? await payService.GetPaymentAsync(paymentId, cancellationToken) : null;
            if (payment is not null)
            {
                var inv = payment.Invoice ?? (invService is not null ? await invService.GetInvoiceAsync(payment.InvoiceId, cancellationToken) : null);
                if (inv is not null)
                {
                    await RecordFoundEntityStoreAsync(inv.StoreId);
                }
            }
        }

        if (TryExtractGuidSetting(settings, "DraftOrderId", out var draftId))
        {
            var draftService = sp.GetService<IDraftOrderService>();
            var draft = draftService is not null ? await draftService.GetByIdAsync(draftId, cancellationToken) : null;
            if (draft is not null)
            {
                await RecordFoundEntityStoreAsync(draft.StoreId);
            }
        }

        if (TryExtractGuidSetting(settings, "SubscriptionId", out var subId))
        {
            var subService = sp.GetService<ISubscriptionService>();
            var sub = subService is not null ? await subService.GetByIdAsync(subId, cancellationToken) : null;
            if (sub is not null)
            {
                await RecordFoundEntityStoreAsync(sub.StoreId);
            }
        }

        if (TryExtractGuidSetting(settings, "ShipmentId", out var shipmentId))
        {
            var efScopeProvider = sp.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
            if (efScopeProvider is not null)
            {
                Guid? shipmentStoreId;
                bool shipmentFound;
                using (var efScope = efScopeProvider.CreateScope())
                {
                    var shipmentInfo = await efScope.ExecuteWithContextAsync(async db =>
                        await db.Shipments
                            .AsNoTracking()
                            .Where(s => s.Id == shipmentId)
                            .Select(s => new
                            {
                                StoreId = s.Order.StoreId ?? (s.Order.Invoice != null ? s.Order.Invoice.StoreId : null)
                            })
                            .FirstOrDefaultAsync(cancellationToken));
                    efScope.Complete();
                    shipmentFound = shipmentInfo is not null;
                    shipmentStoreId = shipmentInfo?.StoreId;
                }

                if (shipmentFound)
                {
                    await RecordFoundEntityStoreAsync(shipmentStoreId);
                }
            }
        }

        if (TryExtractGuidSetting(settings, "FeedId", out var feedId))
        {
            var efScopeProvider = sp.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
            if (efScopeProvider is not null)
            {
                Guid? feedStoreId;
                bool feedFound;
                using (var efScope = efScopeProvider.CreateScope())
                {
                    var feedInfo = await efScope.ExecuteWithContextAsync(async db =>
                        await db.ProductFeeds
                            .AsNoTracking()
                            .Where(f => f.Id == feedId)
                            .Select(f => new { f.StoreId })
                            .FirstOrDefaultAsync(cancellationToken));
                    efScope.Complete();
                    feedFound = feedInfo is not null;
                    feedStoreId = feedInfo?.StoreId;
                }

                if (feedFound)
                {
                    await RecordFoundEntityStoreAsync(feedStoreId);
                }
            }
        }

        return resolvedStores.ToList();
    }

    private async Task<string?> ValidateCatalogAndWarehouseAllowlistsAsync(
        Guid storeId,
        object? settings,
        CancellationToken cancellationToken)
    {
        if (serviceScopeFactory is null || settings is null)
        {
            return null;
        }

        var hasWarehouseId = TryExtractGuidSetting(settings, "WarehouseId", out var warehouseId);
        var hasProductRootId = TryExtractGuidSetting(settings, "ProductRootId", out var productRootId);
        var hasProductId = TryExtractGuidSetting(settings, "ProductId", out var productId);
        if (!hasWarehouseId && !hasProductRootId && !hasProductId)
        {
            return null;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var multiStoreService = sp.GetService<IMerchelloMultiStoreService>();
        if (multiStoreService is null)
        {
            return null;
        }

        if (hasWarehouseId)
        {
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeId, cancellationToken);
            if (allowedWarehouseIds is not null && !allowedWarehouseIds.Contains(warehouseId))
            {
                return $"Warehouse '{warehouseId}' is not assigned to store '{storeId}'.";
            }
        }

        if (hasProductRootId || hasProductId)
        {
            var allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeId, cancellationToken);
            if (allowedProductRootIds is not null)
            {
                if (hasProductRootId && !allowedProductRootIds.Contains(productRootId))
                {
                    return $"Product root '{productRootId}' is not assigned to store '{storeId}'.";
                }

                if (hasProductId)
                {
                    var efScopeProvider = sp.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
                    if (efScopeProvider is not null)
                    {
                        Guid? owningRootId;
                        using (var efScope = efScopeProvider.CreateScope())
                        {
                            owningRootId = await efScope.ExecuteWithContextAsync(async db =>
                                await db.Products
                                    .AsNoTracking()
                                    .Where(p => p.Id == productId)
                                    .Select(p => (Guid?)p.ProductRootId)
                                    .FirstOrDefaultAsync(cancellationToken));
                            efScope.Complete();
                        }

                        if (owningRootId.HasValue && !allowedProductRootIds.Contains(owningRootId.Value))
                        {
                            return $"Product '{productId}' is not assigned to store '{storeId}'.";
                        }
                    }
                }
            }
        }

        return null;
    }

    private static bool TryExtractGuidSetting(object? settings, string propertyName, out Guid value)
    {
        value = Guid.Empty;
        if (settings is null)
        {
            return false;
        }

        object? raw = null;
        if (settings is IReadOnlyDictionary<string, object?> dict)
        {
            foreach (var kvp in dict)
            {
                if (string.Equals(kvp.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    raw = kvp.Value;
                    break;
                }
            }
        }
        else
        {
            raw = settings.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(settings);
        }

        if (raw is Guid g && g != Guid.Empty)
        {
            value = g;
            return true;
        }

        return raw is string s && Guid.TryParse(s.Trim(), out value) && value != Guid.Empty;
    }
}
