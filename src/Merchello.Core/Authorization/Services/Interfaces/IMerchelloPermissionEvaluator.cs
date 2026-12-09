using Merchello.Core.Authorization.Models;
using Merchello.Core.Settings.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Authorization.Services.Interfaces;

/// <summary>
/// Single source of truth for evaluating a backoffice user's Merchello permissions and refund cap
/// from their Umbraco User Groups.
/// </summary>
public interface IMerchelloPermissionEvaluator
{
    /// <summary>
    /// Returns <see langword="true"/> when the user has access to <c>Merchello.Section</c>.
    /// </summary>
    bool HasSectionAccess(IUser? user);

    /// <summary>
    /// Returns <see langword="true"/> when the user is an Umbraco Administrator.
    /// </summary>
    bool IsAdministrator(IUser? user);

    /// <summary>
    /// Evaluates whether the user is permitted to perform <paramref name="permission"/>,
    /// respecting <see cref="MerchelloAuthorizationOptions"/> (enforcement mode &amp; admin bypass).
    /// </summary>
    bool HasPermission(IUser? user, string permission);

    /// <summary>
    /// Evaluates whether the user has at least one of <paramref name="permissions"/>.
    /// </summary>
    bool HasAnyPermission(IUser? user, IEnumerable<string> permissions);

    /// <summary>
    /// Evaluates whether the user has all of <paramref name="permissions"/>.
    /// </summary>
    bool HasAllPermissions(IUser? user, IEnumerable<string> permissions);

    /// <summary>
    /// Checks whether the user explicitly holds <paramref name="permission"/> (ignoring
    /// <see cref="MerchelloAuthorizationEnforcementMode.AuditOnly"/> leniency).
    /// Used for audit logging and privilege-escalation checks.
    /// </summary>
    bool HasExplicitPermission(IUser? user, string permission);

    /// <summary>
    /// Returns the complete set of effective Merchello permission verbs for the user.
    /// </summary>
    IReadOnlySet<string> GetEffectivePermissions(IUser? user);

    /// <summary>
    /// Returns the aggregated effective refund cap across all user groups that grant
    /// <see cref="MerchelloPermissions.Payments.Refund"/>.
    /// </summary>
    EffectiveRefundCap GetEffectiveRefundCap(IUser? user);

    /// <summary>
    /// Returns the user's explicit refund cap (ignoring <see cref="MerchelloAuthorizationEnforcementMode.AuditOnly"/>).
    /// </summary>
    EffectiveRefundCap GetExplicitRefundCap(IUser? user);

    /// <summary>
    /// Parses a single user group's refund cap granular permission (if any).
    /// </summary>
    EffectiveRefundCap GetGroupRefundCap(IReadOnlyUserGroup group);

    /// <summary>
    /// Evaluates whether the user has access to a specific store (Multi-Store P3).
    /// Administrators always have access; stores with empty AllowedUserGroupKeys allow all users with Merchello section access.
    /// Default interface method preserves backward compatibility for existing mocks.
    /// </summary>
    bool HasStoreAccess(IUser? user, MerchelloStore store) => HasSectionAccess(user);

    /// <summary>
    /// Filters the provided stores to those the user is authorized to access.
    /// Default interface method preserves backward compatibility for existing mocks.
    /// </summary>
    IReadOnlyList<MerchelloStore> FilterAccessibleStores(IUser? user, IEnumerable<MerchelloStore> stores) =>
        HasSectionAccess(user) ? stores.ToList() : [];
}
