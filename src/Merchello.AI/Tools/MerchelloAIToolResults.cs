using Merchello.AI.Security;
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
        if (authorizer is not MerchelloAIToolAuthorizer && storeContext is null && multiStoreService is null && !entityStoreId.HasValue)
        {
            return true;
        }

        return await authorizer.HasStoreAccessAsync(entityStoreId ?? Guid.Empty, cancellationToken);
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
