using System.Security.Claims;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Shared Backoffice authorization helpers for global cross-store resources (search providers,
/// tax groups, upgrade actions, and unrestricted catalog bypasses).
/// </summary>
public static class GlobalResourceAuthorizationHelper
{
    public static IUser? GetCurrentBackOfficeUser(
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor,
        IAuthorizationHelper? authorizationHelper,
        ClaimsPrincipal? user)
    {
        // Never fall back to an ambient Backoffice cookie/OpenIddict user on a dual-credential M2M API key request.
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(user))
        {
            return null;
        }

        if (backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser is { } currentUser)
        {
            return currentUser;
        }

        if (authorizationHelper != null &&
            user?.Identity?.IsAuthenticated == true &&
            authorizationHelper.TryGetUmbracoUser(user, out var authUser))
        {
            return authUser;
        }

        return null;
    }

    public static bool IsAdministrator(
        IMerchelloPermissionEvaluator? permissionEvaluator,
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor,
        IAuthorizationHelper? authorizationHelper,
        ClaimsPrincipal? user)
    {
        if (permissionEvaluator == null)
        {
            return false;
        }

        // Administrator-only operations (PCI Checkout.CustomScriptUrl, Upgrade Assistant, unrestricted catalog bypasses)
        // must always require an authenticated human Umbraco Administrator session, never an M2M API key.
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(user))
        {
            return false;
        }

        var currentUser = GetCurrentBackOfficeUser(backOfficeSecurityAccessor, authorizationHelper, user);
        return currentUser != null && permissionEvaluator.IsAdministrator(currentUser);
    }

    /// <summary>
    /// Returns true if the caller may mutate system-wide cross-store configuration:
    /// either an Umbraco Administrator, a single-store installation, or a user with access to all active stores.
    /// Fails closed when authentication or multi-store evaluation is configured and the user cannot be resolved.
    /// </summary>
    public static async Task<bool> CanMutateGlobalResourceAsync(
        IMerchelloPermissionEvaluator? permissionEvaluator,
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor,
        IMerchelloMultiStoreService? multiStoreService,
        IAuthorizationHelper? authorizationHelper,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        if (permissionEvaluator == null)
        {
            return false;
        }

        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(user))
        {
            // Only an unrestricted All-Stores API key (StoreId == null) may mutate global cross-store resources.
            return !CommerceApiKeyPrincipalHelper.GetPinnedStoreId(user).HasValue;
        }

        var currentUser = GetCurrentBackOfficeUser(backOfficeSecurityAccessor, authorizationHelper, user);
        if (currentUser == null)
        {
            return false;
        }

        if (permissionEvaluator.IsAdministrator(currentUser))
        {
            return true;
        }

        if (multiStoreService == null)
        {
            return false;
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        if (allStores.Count <= 1)
        {
            return true;
        }

        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
        return accessible.Count >= allStores.Count;
    }

    public static bool RequiresGlobalProviderAuthorization(
        Guid? existingProviderStoreId,
        IStoreContext? storeContext)
    {
        if (ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(existingProviderStoreId, storeContext))
        {
            return true;
        }

        return storeContext != null &&
            !existingProviderStoreId.HasValue &&
            (storeContext.IsAllStoresScope || (!storeContext.IsDefaultStore && storeContext.CurrentStoreId == Guid.Empty));
    }

    public static bool RequiresGlobalMutationAuthorization(IStoreContext? storeContext)
    {
        return storeContext != null &&
            (storeContext.IsAllStoresScope || (!storeContext.IsDefaultStore && storeContext.CurrentStoreId == Guid.Empty));
    }
}
