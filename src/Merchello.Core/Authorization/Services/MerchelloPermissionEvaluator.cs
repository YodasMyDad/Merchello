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

        var finiteCaps = new List<EffectiveRefundCap>();
        var parsedAny = false;

        foreach (var entry in refundCapEntries)
        {
            if (!MerchelloRefundCapGranularPermission.TryParsePermission(
                    entry.Permission,
                    out var isUnlimited,
                    out var maxAmount,
                    out var enforcePerInvoice,
                    out var currencyCode))
            {
                continue;
            }

            parsedAny = true;

            if (isUnlimited || !maxAmount.HasValue)
            {
                return EffectiveRefundCap.Unlimited;
            }

            finiteCaps.Add(new EffectiveRefundCap
            {
                CanRefund = true,
                IsUnlimited = false,
                MaxRefundAmount = maxAmount.Value,
                EnforcePerInvoiceCumulative = enforcePerInvoice,
                CurrencyCode = currencyCode
            });
        }

        if (!parsedAny)
        {
            // Explicit refund-cap entries exist on the group, but none parsed cleanly -> fail closed (0.00 cap).
            return new EffectiveRefundCap
            {
                CanRefund = true,
                IsUnlimited = false,
                MaxRefundAmount = 0m,
                EnforcePerInvoiceCumulative = true
            };
        }

        return AggregateFiniteCaps(finiteCaps);
    }

    private static EffectiveRefundCap AggregateFiniteCaps(List<EffectiveRefundCap> finiteCaps)
    {
        if (finiteCaps.Count == 0)
        {
            return EffectiveRefundCap.Denied;
        }

        // Collapse caps per currency (keeping the highest numeric cap per currency bucket).
        var perCurrency = new Dictionary<string, EffectiveRefundCap>(StringComparer.OrdinalIgnoreCase);
        foreach (var cap in finiteCaps)
        {
            var bucketKey = cap.CurrencyCode ?? string.Empty;
            if (!perCurrency.TryGetValue(bucketKey, out var existing) ||
                cap.MaxRefundAmount.GetValueOrDefault() > existing.MaxRefundAmount.GetValueOrDefault())
            {
                perCurrency[bucketKey] = cap;
            }
            else if (cap.MaxRefundAmount.GetValueOrDefault() == existing.MaxRefundAmount.GetValueOrDefault() &&
                     !cap.EnforcePerInvoiceCumulative)
            {
                perCurrency[bucketKey] = existing with { EnforcePerInvoiceCumulative = false };
            }
        }

        if (perCurrency.Count == 1)
        {
            return perCurrency.Values.First();
        }

        // Multiple currencies configured across groups: preserve all currency buckets so RefundAuthorizationService
        // can convert each into the target invoice's store currency via IExchangeRateCache.
        var ordered = perCurrency.Values.ToList();
        var primary = ordered[0];
        return primary with { GroupCaps = ordered };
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

        var finiteCaps = new List<EffectiveRefundCap>();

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

            if (groupCap.GroupCaps is { Count: > 0 })
            {
                finiteCaps.AddRange(groupCap.GroupCaps);
            }
            else
            {
                finiteCaps.Add(groupCap);
            }
        }

        return AggregateFiniteCaps(finiteCaps);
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
