using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Security;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.Security;

/// <summary>
/// Default backoffice authorization check for Merchello AI tools.
/// Mirrors Umbraco.AI's read authorization pattern by requiring an authenticated backoffice user
/// with access to <see cref="MerchelloCoreConstants.Sections.Merchello"/> and the matching
/// Merchello granular capability permission.
/// </summary>
public sealed class MerchelloAIToolAuthorizer(
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null)
    : IMerchelloAIToolAuthorizer
{
    public bool CanAccessMerchello()
    {
        var user = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (user is null)
        {
            return false;
        }

        if (permissionEvaluator is not null)
        {
            return permissionEvaluator.HasSectionAccess(user);
        }

        return user.AllowedSections.Contains(
            MerchelloCoreConstants.Sections.Merchello,
            StringComparer.OrdinalIgnoreCase);
    }

    public bool HasPermission(string permission)
    {
        var user = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (user is null)
        {
            return false;
        }

        if (permissionEvaluator is not null)
        {
            return permissionEvaluator.HasPermission(user, permission);
        }

        return CanAccessMerchello();
    }

    public (Guid? UserKey, string? UserName) GetCurrentUser()
    {
        var user = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (user is null)
        {
            return (null, null);
        }

        var name = !string.IsNullOrWhiteSpace(user.Username) ? user.Username : user.Name;
        return (user.Key, name);
    }

    public async Task<bool> HasStoreAccessAsync(Guid storeId, CancellationToken cancellationToken = default)
    {
        var user = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (user is null)
        {
            return false;
        }

        if (multiStoreService is null || permissionEvaluator is null)
        {
            return CanAccessMerchello();
        }

        var effectiveStoreId = storeId != Guid.Empty
            ? storeId
            : (storeContext?.CurrentStoreId ?? Guid.Empty);

        var store = effectiveStoreId != Guid.Empty
            ? await multiStoreService.GetStoreByIdAsync(effectiveStoreId, cancellationToken)
            : await multiStoreService.GetDefaultStoreAsync(cancellationToken);

        if (store is null)
        {
            return false;
        }

        return permissionEvaluator.HasStoreAccess(user, store);
    }
}
