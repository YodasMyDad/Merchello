using System.Reflection;
using Merchello.Automate.Configuration;
using Merchello.Core.Settings.Services.Interfaces;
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
        if (!string.IsNullOrWhiteSpace(requestedStore))
        {
            var resolvedStoreId = await ResolveStoreIdAsync(requestedStore, cancellationToken);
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
}
