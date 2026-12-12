using Merchello.Core.Authorization;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// One-time idempotent startup backfill mirroring Umbraco v16's <c>AddDocumentPropertyPermissions</c> pattern.
/// Grants all initial Merchello granular permission verbs to any existing Umbraco User Group that already has
/// access to <c>Merchello.Section</c> and has zero <c>Merchello.*</c> permissions configured yet, ensuring
/// zero breaking changes for existing installations upon upgrade.
/// Uses Umbraco's key-value store so subsequent manual revocations are permanently respected: the full sweep runs
/// once, and any group whose update failed is remembered under <see cref="PendingKeyValueKey"/> and retried on its
/// own on later startups (never re-sweeping groups an administrator stripped or created afterwards).
/// </summary>
public sealed class EnsureMerchelloPermissionsHandler(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState,
    ILogger<EnsureMerchelloPermissionsHandler> logger)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string KeyValueKey = "Merchello.GranularPermissionsSeeded.v1";
    internal const string PendingKeyValueKey = KeyValueKey + ".Pending";

    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            return;
        }

        try
        {
            if (string.Equals(keyValueService.GetValue(KeyValueKey), "true", StringComparison.OrdinalIgnoreCase))
            {
                await RetryPendingGroupsAsync();
                return;
            }

            const int pageSize = 200;
            var skip = 0;
            long total;
            var updatedCount = 0;
            var failedGroupKeys = new List<Guid>();

            do
            {
                var page = await userGroupService.GetAllAsync(skip, pageSize);
                total = page.Total;
                var items = page.Items.ToList();
                if (items.Count == 0)
                {
                    break;
                }

                foreach (var group in items)
                {
                    if (!NeedsBackfill(group))
                    {
                        continue;
                    }

                    if (await TryBackfillAsync(group))
                    {
                        updatedCount++;
                    }
                    else
                    {
                        failedGroupKeys.Add(group.Key);
                    }
                }

                skip += items.Count;
            } while (skip < total);

            // Remember failed groups BEFORE marking the sweep done, so a crash in between at worst re-runs the sweep.
            if (failedGroupKeys.Count > 0)
            {
                keyValueService.SetValue(PendingKeyValueKey, string.Join(',', failedGroupKeys));
                logger.LogWarning(
                    "{FailedCount} user group update(s) failed during the Merchello granular permissions backfill; only those group(s) will be retried on next startup.",
                    failedGroupKeys.Count);
            }

            keyValueService.SetValue(KeyValueKey, "true");

            if (updatedCount > 0)
            {
                logger.LogInformation(
                    "Backfilled Merchello granular permissions on {Count} existing user group(s) with Merchello section access.",
                    updatedCount);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not automatically backfill Merchello granular permissions on existing user groups.");
        }
    }

    /// <summary>
    /// Retries only the groups whose update failed during the one-time sweep. A group that was deleted, lost
    /// Merchello section access, or has been given any Merchello verb in the meantime is dropped untouched.
    /// </summary>
    private async Task RetryPendingGroupsAsync()
    {
        var pendingValue = keyValueService.GetValue(PendingKeyValueKey);
        if (string.IsNullOrWhiteSpace(pendingValue))
        {
            return;
        }

        var pendingKeys = pendingValue
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var key) ? key : Guid.Empty)
            .Where(key => key != Guid.Empty)
            .Distinct()
            .ToList();

        var stillFailing = new List<Guid>();
        var updatedCount = 0;
        foreach (var groupKey in pendingKeys)
        {
            var group = await userGroupService.GetAsync(groupKey);
            if (group == null || !NeedsBackfill(group))
            {
                continue;
            }

            if (await TryBackfillAsync(group))
            {
                updatedCount++;
            }
            else
            {
                stillFailing.Add(groupKey);
            }
        }

        if (stillFailing.Count != pendingKeys.Count || pendingKeys.Count == 0)
        {
            keyValueService.SetValue(PendingKeyValueKey, string.Join(',', stillFailing));
        }

        if (updatedCount > 0)
        {
            logger.LogInformation(
                "Backfilled Merchello granular permissions on {Count} previously failed user group(s).",
                updatedCount);
        }
    }

    private static bool NeedsBackfill(IUserGroup group) =>
        group.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase) &&
        !group.Permissions.Any(MerchelloPermissions.IsMerchelloPermission);

    private async Task<bool> TryBackfillAsync(IUserGroup group)
    {
        foreach (var permission in MerchelloPermissions.All)
        {
            group.Permissions.Add(permission);
        }

        var updateAttempt = await userGroupService.UpdateAsync(
            group,
            Umbraco.Cms.Core.Constants.Security.SuperUserKey);

        if (!updateAttempt.Success)
        {
            logger.LogWarning(
                "Failed to backfill Merchello granular permissions for user group '{GroupAlias}': {Status}",
                group.Alias,
                updateAttempt.Status);
        }

        return updateAttempt.Success;
    }
}
