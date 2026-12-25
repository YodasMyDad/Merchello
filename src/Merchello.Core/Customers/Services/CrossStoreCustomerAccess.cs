using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Security;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Merging, exporting or erasing a customer touches the orders of every store, whichever store is selected. So a staff
/// member who may not open all active stores is refused.
/// </summary>
internal static class CrossStoreCustomerAccess
{
    public static async Task<bool> IsRefusedAsync(
        IStoreContext? storeContext,
        IMerchelloPermissionEvaluator? permissionEvaluator,
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor,
        IMerchelloMultiStoreService? multiStoreService,
        CancellationToken ct)
    {
        if (storeContext?.GetScopeFilter() is { IsAllStores: true, AllowedStoreIds: not null })
        {
            return true;
        }

        // Without a staff member this is a background job or other server code, which is not limited to stores.
        if (backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser is not { } currentUser ||
            permissionEvaluator == null ||
            multiStoreService == null ||
            permissionEvaluator.IsAdministrator(currentUser))
        {
            return false;
        }

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        return stores.Count > 1 && permissionEvaluator.FilterAccessibleStores(currentUser, stores).Count < stores.Count;
    }
}
