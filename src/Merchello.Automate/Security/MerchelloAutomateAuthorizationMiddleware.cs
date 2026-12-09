using System.Reflection;
using Merchello.Automate.Configuration;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;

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
        Guid? resolvedStoreId = null;
        if (!string.IsNullOrWhiteSpace(requestedStore))
        {
            resolvedStoreId = await ResolveStoreIdAsync(requestedStore, cancellationToken);
            if (!resolvedStoreId.HasValue || resolvedStoreId.Value == Guid.Empty)
            {
                var reason = $"Requested store '{requestedStore}' was not found.";
                context.LogError(reason);
                return ActionResult.Failed(
                    new UnauthorizedAccessException(reason),
                    StepRunErrorCategory.Authentication);
            }
        }
        else if (serviceScopeFactory is not null)
        {
            resolvedStoreId = await ResolveTargetEntityOrDefaultStoreIdAsync(context.Settings, cancellationToken);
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
            return parsedId;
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
        return store?.Id;
    }

    private async Task<Guid?> ResolveTargetEntityOrDefaultStoreIdAsync(object? settings, CancellationToken cancellationToken)
    {
        if (serviceScopeFactory is null)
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

        // Lookup the entity's owning store across all stores so store-scoped services don't hide secondary-store IDs during RBAC resolution
        using var allStoresLookupScope = sp.GetService<IStoreContext>()?.BeginAllStoresScope();

        Guid? entityStoreId = null;
        if (TryExtractGuidSetting(settings, "InvoiceId", out var invoiceId))
        {
            var invService = sp.GetService<IInvoiceService>();
            var inv = invService is not null ? await invService.GetInvoiceAsync(invoiceId, cancellationToken) : null;
            entityStoreId = inv?.StoreId;
        }
        else if (TryExtractGuidSetting(settings, "OrderId", out var orderId))
        {
            var invService = sp.GetService<IInvoiceService>();
            var order = invService is not null ? await invService.GetOrderWithDetailsAsync(orderId, cancellationToken) : null;
            entityStoreId = order?.StoreId ?? order?.Invoice?.StoreId;
        }
        else if (TryExtractGuidSetting(settings, "PaymentId", out var paymentId))
        {
            var payService = sp.GetService<IPaymentService>();
            var invService = sp.GetService<IInvoiceService>();
            var payment = payService is not null ? await payService.GetPaymentAsync(paymentId, cancellationToken) : null;
            if (payment is not null)
            {
                var inv = payment.Invoice ?? (invService is not null ? await invService.GetInvoiceAsync(payment.InvoiceId, cancellationToken) : null);
                entityStoreId = inv?.StoreId;
            }
        }
        else if (TryExtractGuidSetting(settings, "DraftOrderId", out var draftId))
        {
            var draftService = sp.GetService<IDraftOrderService>();
            var draft = draftService is not null ? await draftService.GetByIdAsync(draftId, cancellationToken) : null;
            entityStoreId = draft?.StoreId;
        }
        else if (TryExtractGuidSetting(settings, "SubscriptionId", out var subId))
        {
            var subService = sp.GetService<ISubscriptionService>();
            var sub = subService is not null ? await subService.GetByIdAsync(subId, cancellationToken) : null;
            entityStoreId = sub?.StoreId;
        }

        if (entityStoreId.HasValue && entityStoreId.Value != Guid.Empty)
        {
            return entityStoreId.Value;
        }

        var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
        return defaultStore?.Id;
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
