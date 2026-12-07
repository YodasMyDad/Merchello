using Merchello.Core.Authorization.Dtos;
using Merchello.Core.Authorization.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Authorization.Services.Interfaces;

/// <summary>
/// Web-layer helper resolving the currently authenticated Umbraco backoffice user's Merchello permissions.
/// Used by dynamic dispatchers (DataSync, Actions, SignalR hubs) and <c>PermissionsApiController</c>.
/// </summary>
public interface IMerchelloCurrentUserPermissionService
{
    IUser? GetCurrentUser();

    bool HasPermission(string permission);

    bool HasAnyPermission(params string[] permissions);

    bool HasAllPermissions(params string[] permissions);

    EffectiveRefundCap GetEffectiveRefundCap();

    Task<CurrentUserPermissionsDto> GetCurrentUserPermissionsAsync(CancellationToken ct = default);
}
