using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Security;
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
    ILogger<MerchelloUserGroupPrivilegeGuardHandler> logger)
    : INotificationAsyncHandler<UserGroupSavingNotification>
{
    public async Task HandleAsync(UserGroupSavingNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
            if (currentUser == null || permissionEvaluator.IsAdministrator(currentUser))
            {
                // System/startup operations and Umbraco Administrators are exempt.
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
        // Unchanged cap is never an escalation (allows non-admins to edit unrelated group properties).
        if (existingCap.CanRefund == incomingCap.CanRefund &&
            existingCap.IsUnlimited == incomingCap.IsUnlimited &&
            existingCap.MaxRefundAmount == incomingCap.MaxRefundAmount &&
            existingCap.EnforcePerInvoiceCumulative == incomingCap.EnforcePerInvoiceCumulative)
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

        if (incomingCap.MaxRefundAmount.GetValueOrDefault() > actorCap.MaxRefundAmount.GetValueOrDefault())
        {
            return true;
        }

        // Actor is constrained per-invoice cumulative; switching off the cumulative constraint is always an escalation
        // because multiple non-cumulative refunds against one invoice can exceed the actor's cumulative ceiling.
        if (actorCap.EnforcePerInvoiceCumulative &&
            !incomingCap.EnforcePerInvoiceCumulative)
        {
            return true;
        }

        return false;
    }
}
