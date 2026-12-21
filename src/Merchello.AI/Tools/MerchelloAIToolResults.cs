using Merchello.AI.Security;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.AI.Tools;

internal static class MerchelloAIToolResults
{
    internal static object Unauthorized(string? requiredPermission = null) => new
    {
        error = string.IsNullOrWhiteSpace(requiredPermission)
            ? "Unauthorized: access to the Merchello backoffice section is required to use this tool."
            : $"Unauthorized: Merchello permission '{requiredPermission}' is required to use this tool."
    };

    internal static object UnauthorizedStore() => new
    {
        error = "Unauthorized: you do not have access to the active Merchello store."
    };

    /// <summary>
    /// Verifies that the authenticated backoffice user has access to the active Merchello store
    /// whenever multi-store services or the concrete <see cref="MerchelloAIToolAuthorizer"/> are active.
    /// </summary>
    internal static async Task<object?> EnsureActiveStoreAccessAsync(
        IServiceProvider scopedServices,
        IMerchelloAIToolAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (authorizer is not MerchelloAIToolAuthorizer && storeContext is null && multiStoreService is null)
        {
            return null;
        }

        var activeStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (!await authorizer.HasStoreAccessAsync(activeStoreId, cancellationToken))
        {
            return UnauthorizedStore();
        }

        return null;
    }

    /// <summary>
    /// Verifies that the authenticated backoffice user has access to a specific entity's store
    /// whenever multi-store services or the concrete <see cref="MerchelloAIToolAuthorizer"/> are active.
    /// </summary>
    internal static async Task<bool> HasEntityStoreAccessAsync(
        IServiceProvider scopedServices,
        IMerchelloAIToolAuthorizer authorizer,
        Guid? entityStoreId,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        // Enforce active single-store scope match first so an explicit storeKey (or Store B scope)
        // never returns entities owned by the Default Store (StoreId == null) or another store.
        if (storeContext is { IsAllStoresScope: false } activeStoreContext &&
            activeStoreContext.CurrentStoreId != Guid.Empty &&
            !entityStoreId.MatchesStoreScope(activeStoreContext))
        {
            return false;
        }

        // Resolve legacy StoreId == null (or Guid.Empty) directly to the Default Store ID
        // rather than falling back to ambient storeContext.CurrentStoreId.
        if (!entityStoreId.HasValue || entityStoreId.Value == Guid.Empty)
        {
            if (multiStoreService is not null)
            {
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                if (defaultStore is null)
                {
                    return false;
                }

                return await authorizer.HasStoreAccessAsync(defaultStore.Id, cancellationToken);
            }

            return await authorizer.HasStoreAccessAsync(Guid.Empty, cancellationToken);
        }

        return await authorizer.HasStoreAccessAsync(entityStoreId.Value, cancellationToken);
    }

    internal static object NotFound(string message) => new
    {
        error = message
    };

    internal static object InvalidArgument(string message) => new
    {
        error = message
    };
}
