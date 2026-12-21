using Merchello.Authorization;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// Prevents non-administrator users (who have access to Umbraco's Users section) from escalating
/// Merchello granular permissions or refund caps beyond their own effective privileges when creating
/// or updating an Umbraco User Group.
/// </summary>
public sealed class MerchelloUserGroupPrivilegeGuardHandler(
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IUserGroupService userGroupService,
    ILogger<MerchelloUserGroupPrivilegeGuardHandler> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    IAuthorizationHelper? authorizationHelper = null)
    : INotificationAsyncHandler<UserGroupSavingNotification>
{
    private static readonly AsyncLocal<int> TrustedStartupScopeDepth = new();

    /// <summary>
    /// Marks the current async execution flow as a trusted Merchello startup user-group update
    /// (such as <see cref="EnsureAdminSectionAccessHandler"/> or <see cref="EnsureMerchelloPermissionsHandler"/>)
    /// so in-process Umbraco installer restarts (where <see cref="HttpContext"/> belongs to the installer request
    /// and no Backoffice user is signed in yet) are permitted without weakening fail-closed HTTP enforcement.
    /// </summary>
    internal static IDisposable BeginTrustedStartupScope()
    {
        TrustedStartupScopeDepth.Value++;
        return new TrustedStartupScopeHandle();
    }

    public async Task HandleAsync(UserGroupSavingNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var httpContext = httpContextAccessor?.HttpContext;
            var httpUser = httpContext?.User;
            var currentUser = GlobalResourceAuthorizationHelper.GetCurrentBackOfficeUser(
                backOfficeSecurityAccessor,
                authorizationHelper,
                httpUser);

            if (currentUser == null)
            {
                // System/startup operations either have no active HTTP request or run inside an explicit
                // internal trusted startup scope (for example during Umbraco's interactive web installer
                // in-process restart where HttpContext belongs to POST /umbraco/management/api/v1/install/setup).
                if (httpContext == null || TrustedStartupScopeDepth.Value > 0)
                {
                    return;
                }

                // Any authenticated HTTP request (e.g. Management API / OpenIddict / M2M API key) whose
                // Backoffice user cannot be resolved MUST fail closed; unauthenticated requests (e.g. Umbraco
                // installer before first login) must still fail closed if any Merchello verbs/caps are touched.
                var isAuthenticatedRequest = httpUser?.Identity?.IsAuthenticated == true;
                var touchesMerchelloPrivileges = notification.SavedEntities.Any(g =>
                    (g.Permissions?.Any(MerchelloPermissions.IsMerchelloPermission) ?? false) ||
                    (g.GranularPermissions?.OfType<MerchelloRefundCapGranularPermission>().Any() ?? false));

                if (isAuthenticatedRequest || touchesMerchelloPrivileges)
                {
                    logger.LogWarning(
                        "Blocked UserGroupSavingNotification during HTTP request ({Method} {Path}) because the acting Backoffice user could not be resolved.",
                        httpContext.Request?.Method,
                        httpContext.Request?.Path.Value);

                    notification.CancelOperation(new EventMessage(
                        "Security",
                        "Unable to resolve the acting Backoffice user to validate Merchello privilege boundaries. Save cancelled.",
                        EventMessageType.Error));
                }

                return;
            }

            if (permissionEvaluator.IsAdministrator(currentUser))
            {
                // Umbraco Administrators are exempt.
                return;
            }

            var actorRefundCap = permissionEvaluator.GetExplicitRefundCap(currentUser);

            foreach (var savingGroup in notification.SavedEntities)
            {
                var existingGroup = savingGroup.HasIdentity
                    ? await userGroupService.GetAsync(savingGroup.Key)
                    : null;

                var existingVerbs = existingGroup?.Permissions?
                    .Where(MerchelloPermissions.IsMerchelloPermission)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                    ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var incomingVerbs = savingGroup.Permissions?
                    .Where(MerchelloPermissions.IsMerchelloPermission)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                    ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Block adding any Merchello.* verb the acting user does not explicitly hold.
                var newlyAddedVerbs = incomingVerbs.Except(existingVerbs, StringComparer.OrdinalIgnoreCase).ToList();
                var unauthorizedVerbs = newlyAddedVerbs
                    .Where(v => !permissionEvaluator.HasExplicitPermission(currentUser, v))
                    .ToList();

                if (unauthorizedVerbs.Count > 0)
                {
                    logger.LogWarning(
                        "Blocked non-admin user {UserKey} ({UserName}) from granting unauthorized Merchello permission(s) [{Verbs}] on user group '{GroupAlias}'.",
                        currentUser.Key,
                        currentUser.Username,
                        string.Join(", ", unauthorizedVerbs),
                        savingGroup.Alias);

                    notification.CancelOperation(new EventMessage(
                        "Authorization",
                        $"You cannot grant Merchello permissions you do not possess: {string.Join(", ", unauthorizedVerbs)}.",
                        EventMessageType.Error));
                    return;
                }

                // Block escalating refund cap beyond the acting user's own effective refund cap.
                if (incomingVerbs.Contains(MerchelloPermissions.Payments.Refund))
                {
                    var existingCap = existingGroup != null && existingVerbs.Contains(MerchelloPermissions.Payments.Refund)
                        ? MerchelloPermissionEvaluator.ResolveRefundCapFromGranularPermissions(existingGroup.GranularPermissions)
                        : EffectiveRefundCap.Denied;
                    var incomingCap = MerchelloPermissionEvaluator.ResolveRefundCapFromGranularPermissions(savingGroup.GranularPermissions);

                    if (IsRefundCapEscalated(existingCap, incomingCap, actorRefundCap))
                    {
                        logger.LogWarning(
                            "Blocked non-admin user {UserKey} ({UserName}) from escalating Merchello refund cap on user group '{GroupAlias}'.",
                            currentUser.Key,
                            currentUser.Username,
                            savingGroup.Alias);

                        notification.CancelOperation(new EventMessage(
                            "Authorization",
                            "You cannot configure a refund limit higher than your own authorized refund limit.",
                            EventMessageType.Error));
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while validating Merchello privilege boundaries on UserGroupSavingNotification.");
            notification.CancelOperation(new EventMessage(
                "Security",
                "Unable to validate Merchello privilege boundaries. Save cancelled.",
                EventMessageType.Error));
        }
    }

    private static bool IsRefundCapEscalated(
        EffectiveRefundCap existingCap,
        EffectiveRefundCap incomingCap,
        EffectiveRefundCap actorCap)
    {
        var existingBuckets = GetFiniteCapBuckets(existingCap);
        var incomingBuckets = GetFiniteCapBuckets(incomingCap);

        // Unchanged cap is never an escalation (allows non-admins to edit unrelated group properties).
        if (existingCap.CanRefund == incomingCap.CanRefund &&
            existingCap.IsUnlimited == incomingCap.IsUnlimited &&
            existingBuckets.Count == incomingBuckets.Count &&
            incomingBuckets.All(incoming => existingBuckets.Any(existing => IsSameCapBucket(existing, incoming))))
        {
            return false;
        }

        if (!incomingCap.CanRefund)
        {
            return false;
        }

        if (!actorCap.CanRefund)
        {
            return true;
        }

        if (actorCap.IsUnlimited)
        {
            return false;
        }

        // Actor has a finite cap: cannot grant unlimited or a higher ceiling.
        if (incomingCap.IsUnlimited)
        {
            return true;
        }

        // Every currency bucket (GroupCaps), not just the primary one, must stay within the actor's own cap for that
        // currency. Buckets left exactly as they were are never an escalation.
        var actorBuckets = GetFiniteCapBuckets(actorCap);
        foreach (var incomingBucket in incomingBuckets)
        {
            if (existingBuckets.Any(existing => IsSameCapBucket(existing, incomingBucket)))
            {
                continue;
            }

            // Non-admin with a finite cap cannot switch or add a cap currency (e.g. JPY -> USD) they do not hold.
            var actorBucket = actorBuckets.FirstOrDefault(actor =>
                string.Equals(actor.CurrencyCode, incomingBucket.CurrencyCode, StringComparison.OrdinalIgnoreCase));
            if (actorBucket == null)
            {
                return true;
            }

            if (incomingBucket.MaxRefundAmount.GetValueOrDefault() > actorBucket.MaxRefundAmount.GetValueOrDefault())
            {
                return true;
            }

            // Actor is constrained per-invoice cumulative; switching off the cumulative constraint is always an escalation
            // because multiple non-cumulative refunds against one invoice can exceed the actor's cumulative ceiling.
            if (actorBucket.EnforcePerInvoiceCumulative &&
                !incomingBucket.EnforcePerInvoiceCumulative)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the finite per-currency caps of a resolved refund cap: its <see cref="EffectiveRefundCap.GroupCaps"/>
    /// when several currencies are configured, otherwise the cap itself (empty for denied/unlimited caps).
    /// </summary>
    private static IReadOnlyList<EffectiveRefundCap> GetFiniteCapBuckets(EffectiveRefundCap cap)
    {
        if (!cap.CanRefund || cap.IsUnlimited || !cap.MaxRefundAmount.HasValue)
        {
            return [];
        }

        return cap.GroupCaps is { Count: > 0 } groupCaps ? groupCaps : [cap];
    }

    private static bool IsSameCapBucket(EffectiveRefundCap left, EffectiveRefundCap right) =>
        left.MaxRefundAmount == right.MaxRefundAmount &&
        left.EnforcePerInvoiceCumulative == right.EnforcePerInvoiceCumulative &&
        string.Equals(left.CurrencyCode, right.CurrencyCode, StringComparison.OrdinalIgnoreCase);

    private sealed class TrustedStartupScopeHandle : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            TrustedStartupScopeDepth.Value = Math.Max(0, TrustedStartupScopeDepth.Value - 1);
        }
    }
}
