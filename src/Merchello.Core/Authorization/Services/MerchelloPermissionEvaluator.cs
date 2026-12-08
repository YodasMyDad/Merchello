using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;

namespace Merchello.Core.Authorization.Services;

/// <summary>
/// Evaluates Merchello granular permissions and refund caps from Umbraco User Groups.
/// </summary>
public sealed class MerchelloPermissionEvaluator(
    IOptionsMonitor<MerchelloAuthorizationOptions> optionsMonitor) : IMerchelloPermissionEvaluator
{
    public bool HasSectionAccess(IUser? user)
    {
        if (user?.AllowedSections == null)
        {
            return false;
        }

        return user.AllowedSections.Contains(Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsAdministrator(IUser? user)
    {
        if (user?.Groups == null)
        {
            return false;
        }

        return user.Groups.Any(g =>
            string.Equals(g.Alias, Umbraco.Cms.Core.Constants.Security.AdminGroupAlias, StringComparison.OrdinalIgnoreCase));
    }

    public bool HasPermission(IUser? user, string permission)
    {
        if (string.IsNullOrWhiteSpace(permission) || !HasSectionAccess(user))
        {
            return false;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode is MerchelloAuthorizationEnforcementMode.LegacySectionOnly or MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            return true;
        }

        return HasExplicitPermissionCore(user!, permission, options);
    }

    public bool HasAnyPermission(IUser? user, IEnumerable<string> permissions)
    {
        if (!HasSectionAccess(user))
        {
            return false;
        }

        var required = permissions as IReadOnlyCollection<string> ?? permissions.ToList();
        if (required.Count == 0)
        {
            return true;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode is MerchelloAuthorizationEnforcementMode.LegacySectionOnly or MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            return true;
        }

        if (options.AdministratorsBypassGranularPermissions && IsAdministrator(user))
        {
            return true;
        }

        var userPermissions = CollectUserPermissions(user!);
        return required.Any(p => userPermissions.Contains(p));
    }

    public bool HasAllPermissions(IUser? user, IEnumerable<string> permissions)
    {
        if (!HasSectionAccess(user))
        {
            return false;
        }

        var required = permissions as IReadOnlyCollection<string> ?? permissions.ToList();
        if (required.Count == 0)
        {
            return true;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode is MerchelloAuthorizationEnforcementMode.LegacySectionOnly or MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            return true;
        }

        if (options.AdministratorsBypassGranularPermissions && IsAdministrator(user))
        {
            return true;
        }

        var userPermissions = CollectUserPermissions(user!);
        return required.All(p => userPermissions.Contains(p));
    }

    public bool HasExplicitPermission(IUser? user, string permission)
    {
        if (string.IsNullOrWhiteSpace(permission) || !HasSectionAccess(user))
        {
            return false;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return true;
        }

        return HasExplicitPermissionCore(user!, permission, options);
    }

    public IReadOnlySet<string> GetEffectivePermissions(IUser? user)
    {
        if (!HasSectionAccess(user))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode is MerchelloAuthorizationEnforcementMode.LegacySectionOnly or MerchelloAuthorizationEnforcementMode.AuditOnly ||
            (options.AdministratorsBypassGranularPermissions && IsAdministrator(user)))
        {
            return new HashSet<string>(MerchelloPermissions.All, StringComparer.OrdinalIgnoreCase);
        }

        return CollectUserPermissions(user!);
    }

    public EffectiveRefundCap GetEffectiveRefundCap(IUser? user)
    {
        if (!HasSectionAccess(user))
        {
            return EffectiveRefundCap.Denied;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode is MerchelloAuthorizationEnforcementMode.LegacySectionOnly or MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            return EffectiveRefundCap.Unlimited;
        }

        return GetExplicitRefundCapCore(user!, options);
    }

    public EffectiveRefundCap GetExplicitRefundCap(IUser? user)
    {
        if (!HasSectionAccess(user))
        {
            return EffectiveRefundCap.Denied;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return EffectiveRefundCap.Unlimited;
        }

        return GetExplicitRefundCapCore(user!, options);
    }

    public EffectiveRefundCap GetGroupRefundCap(IReadOnlyUserGroup group)
    {
        if (group.Permissions == null ||
            !group.Permissions.Contains(MerchelloPermissions.Payments.Refund, StringComparer.OrdinalIgnoreCase))
        {
            return EffectiveRefundCap.Denied;
        }

        return ResolveRefundCapFromGranularPermissions(group.GranularPermissions);
    }

    public bool HasStoreAccess(IUser? user, MerchelloStore store)
    {
        if (!HasSectionAccess(user))
        {
            return false;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly ||
            (options.AdministratorsBypassGranularPermissions && IsAdministrator(user)))
        {
            return true;
        }

        if (store.AllowedUserGroupKeys == null || store.AllowedUserGroupKeys.Count == 0)
        {
            return true;
        }

        var userGroupKeys = user?.Groups?
            .Select(g => g.Key)
            .ToHashSet();

        return userGroupKeys != null && store.AllowedUserGroupKeys.Any(userGroupKeys.Contains);
    }

    public IReadOnlyList<MerchelloStore> FilterAccessibleStores(IUser? user, IEnumerable<MerchelloStore> stores)
    {
        if (!HasSectionAccess(user))
        {
            return [];
        }

        return stores.Where(s => HasStoreAccess(user, s)).ToList();
    }

    /// <summary>
    /// Resolves a refund cap from a collection of <see cref="IGranularPermission"/> entries
    /// (assuming the group has <see cref="MerchelloPermissions.Payments.Refund"/>).
    /// When no refund cap granular permission is stored, defaults to <see cref="EffectiveRefundCap.Unlimited"/>.
    /// </summary>
    public static EffectiveRefundCap ResolveRefundCapFromGranularPermissions(
        IEnumerable<IGranularPermission>? granularPermissions)
    {
        if (granularPermissions == null)
        {
            return EffectiveRefundCap.Unlimited;
        }

        var refundCapEntries = granularPermissions
            .Where(gp => string.Equals(gp.Context, MerchelloRefundCapGranularPermission.ContextType, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (refundCapEntries.Count == 0)
        {
            return EffectiveRefundCap.Unlimited;
        }

        decimal? highestCap = null;
        var enforcePerInvoiceAtHighest = true;
        var parsedAny = false;

        foreach (var entry in refundCapEntries)
        {
            if (!MerchelloRefundCapGranularPermission.TryParsePermission(
                    entry.Permission,
                    out var isUnlimited,
                    out var maxAmount,
                    out var enforcePerInvoice))
            {
                continue;
            }

            parsedAny = true;

            if (isUnlimited || !maxAmount.HasValue)
            {
                return EffectiveRefundCap.Unlimited;
            }

            if (!highestCap.HasValue || maxAmount.Value > highestCap.Value)
            {
                highestCap = maxAmount.Value;
                enforcePerInvoiceAtHighest = enforcePerInvoice;
            }
            else if (maxAmount.Value == highestCap.Value && !enforcePerInvoice)
            {
                enforcePerInvoiceAtHighest = false;
            }
        }

        if (!parsedAny)
        {
            return EffectiveRefundCap.Unlimited;
        }

        return new EffectiveRefundCap
        {
            CanRefund = true,
            IsUnlimited = false,
            MaxRefundAmount = highestCap,
            EnforcePerInvoiceCumulative = enforcePerInvoiceAtHighest
        };
    }

    private bool HasExplicitPermissionCore(IUser user, string permission, MerchelloAuthorizationOptions options)
    {
        if (options.AdministratorsBypassGranularPermissions && IsAdministrator(user))
        {
            return true;
        }

        return CollectUserPermissions(user).Contains(permission);
    }

    private EffectiveRefundCap GetExplicitRefundCapCore(IUser user, MerchelloAuthorizationOptions options)
    {
        if (options.AdministratorsBypassGranularPermissions && IsAdministrator(user))
        {
            return EffectiveRefundCap.Unlimited;
        }

        if (user.Groups == null)
        {
            return EffectiveRefundCap.Denied;
        }

        var refundGroups = user.Groups
            .Where(g => g.Permissions != null &&
                        g.Permissions.Contains(MerchelloPermissions.Payments.Refund, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (refundGroups.Count == 0)
        {
            return EffectiveRefundCap.Denied;
        }

        decimal? highestCap = null;
        var enforcePerInvoiceAtHighest = true;

        foreach (var group in refundGroups)
        {
            var groupCap = ResolveRefundCapFromGranularPermissions(group.GranularPermissions);
            if (!groupCap.CanRefund)
            {
                continue;
            }

            if (groupCap.IsUnlimited || !groupCap.MaxRefundAmount.HasValue)
            {
                return EffectiveRefundCap.Unlimited;
            }

            if (!highestCap.HasValue || groupCap.MaxRefundAmount.Value > highestCap.Value)
            {
                highestCap = groupCap.MaxRefundAmount.Value;
                enforcePerInvoiceAtHighest = groupCap.EnforcePerInvoiceCumulative;
            }
            else if (groupCap.MaxRefundAmount.Value == highestCap.Value && !groupCap.EnforcePerInvoiceCumulative)
            {
                enforcePerInvoiceAtHighest = false;
            }
        }

        return highestCap.HasValue
            ? new EffectiveRefundCap
            {
                CanRefund = true,
                IsUnlimited = false,
                MaxRefundAmount = highestCap.Value,
                EnforcePerInvoiceCumulative = enforcePerInvoiceAtHighest
            }
            : EffectiveRefundCap.Denied;
    }

    private static HashSet<string> CollectUserPermissions(IUser user)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (user.Groups == null)
        {
            return set;
        }

        foreach (var group in user.Groups)
        {
            if (group.Permissions == null)
            {
                continue;
            }

            foreach (var permission in group.Permissions)
            {
                if (MerchelloPermissions.IsMerchelloPermission(permission))
                {
                    set.Add(permission);
                }
            }
        }

        return set;
    }
}
