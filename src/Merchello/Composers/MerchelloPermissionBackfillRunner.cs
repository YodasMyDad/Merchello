using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// Gives new permissions to the user groups that need them, once.
/// </summary>
internal sealed class MerchelloPermissionBackfillRunner(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    ILogger logger,
    ICoreScopeProvider? coreScopeProvider)
{
    /// <summary>
    /// Runs one backfill: the full sweep once, and after that only the groups whose update failed.
    /// </summary>
    public async Task RunAsync(MerchelloPermissionBackfill backfill)
    {
        if (!string.Equals(keyValueService.GetValue(backfill.Key), "true", StringComparison.OrdinalIgnoreCase))
        {
            await SweepAsync(backfill);
            return;
        }

        await RetryPendingGroupsAsync(backfill);
    }

    private async Task SweepAsync(MerchelloPermissionBackfill backfill)
    {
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
                if (!backfill.IsNeededFor(group))
                {
                    continue;
                }

                if (await TryAddPermissionsAsync(group, backfill.Permissions))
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

        if (failedGroupKeys.Count > 0)
        {
            keyValueService.SetValue(backfill.PendingKey, string.Join(',', failedGroupKeys));
            logger.LogWarning(
                "{FailedCount} user group update(s) failed during the Merchello {Backfill} permissions backfill; only those group(s) will be retried on next startup.",
                failedGroupKeys.Count,
                backfill.Name);
        }

        keyValueService.SetValue(backfill.Key, "true");

        if (updatedCount > 0)
        {
            logger.LogInformation(
                "Backfilled Merchello {Backfill} permissions on {Count} existing user group(s).",
                backfill.Name,
                updatedCount);
        }
    }

    private async Task RetryPendingGroupsAsync(MerchelloPermissionBackfill backfill)
    {
        var pendingValue = keyValueService.GetValue(backfill.PendingKey);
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
            if (group == null || !backfill.IsNeededFor(group))
            {
                continue;
            }

            if (await TryAddPermissionsAsync(group, backfill.Permissions))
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
            keyValueService.SetValue(backfill.PendingKey, string.Join(',', stillFailing));
        }

        if (updatedCount > 0)
        {
            logger.LogInformation(
                "Backfilled Merchello {Backfill} permissions on {Count} previously failed user group(s).",
                backfill.Name,
                updatedCount);
        }
    }

    public async Task<bool> TryAddPermissionsAsync(IUserGroup group, IReadOnlyList<string> permissions)
    {
        foreach (var permission in permissions)
        {
            group.Permissions.Add(permission);
        }

        using var _ = MerchelloUserGroupPrivilegeGuardHandler.BeginTrustedStartupScope();
        return await StartupUserGroupUpdate.RunAsync(coreScopeProvider, async () =>
        {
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
        });
    }
}
