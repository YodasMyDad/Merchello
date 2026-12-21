using Merchello.Core.Authorization;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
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
    ILogger<EnsureMerchelloPermissionsHandler> logger,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string KeyValueKey = "Merchello.GranularPermissionsSeeded.v1";
    internal const string PendingKeyValueKey = KeyValueKey + ".Pending";
    internal const string KeyValueKeyV2 = "Merchello.GranularPermissionsSeeded.v2";
    internal const string PendingKeyValueKeyV2 = KeyValueKeyV2 + ".Pending";
    internal const string StepName = "EnsureMerchelloPermissions";

    private static readonly IReadOnlyList<string> V2Permissions =
    [
        MerchelloPermissions.Reviews.Read,
        MerchelloPermissions.Reviews.Write
    ];

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            return Task.CompletedTask;
        }

        return ExecuteAsync(cancellationToken);
    }

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken);

    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    async () =>
                    {
                        if (string.Equals(keyValueService.GetValue(KeyValueKey), "true", StringComparison.OrdinalIgnoreCase))
                        {
                            await RetryPendingGroupsAsync();

                            if (string.Equals(keyValueService.GetValue(KeyValueKeyV2), "true", StringComparison.OrdinalIgnoreCase))
                            {
                                await RetryPendingV2GroupsAsync();
                            }
                            else
                            {
                                await RunV2BackfillAsync();
                            }
                        }
                        else
                        {
                            await RunV1BackfillAsync();
                            // Fresh v1 sweep already grants MerchelloPermissions.All (which includes v2 verbs)
                            keyValueService.SetValue(KeyValueKeyV2, "true");
                        }
                    },
                    logger,
                    StepName,
                    stepCt);

                return true;
            },
            logger,
            cancellationToken);

        if (completed)
        {
            startupState?.MarkStepCompleted(StepName);
        }
    }

    private async Task RunV1BackfillAsync()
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

    /// <summary>
    /// One-time v2 backfill granting Merchello.Reviews.{Read,Write} to existing Merchello groups
    /// that were seeded under v1 (or have Catalog/Customers/Settings permissions) without re-granting revoked verbs.
    /// </summary>
    private async Task RunV2BackfillAsync()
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
                if (!NeedsV2Backfill(group))
                {
                    continue;
                }

                if (await TryBackfillPermissionsAsync(group, V2Permissions))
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
            keyValueService.SetValue(PendingKeyValueKeyV2, string.Join(',', failedGroupKeys));
            logger.LogWarning(
                "{FailedCount} user group update(s) failed during the Merchello v2 reviews permissions backfill; only those group(s) will be retried on next startup.",
                failedGroupKeys.Count);
        }

        keyValueService.SetValue(KeyValueKeyV2, "true");

        if (updatedCount > 0)
        {
            logger.LogInformation(
                "Backfilled Merchello reviews permissions on {Count} existing user group(s).",
                updatedCount);
        }
    }

    private async Task RetryPendingV2GroupsAsync()
    {
        var pendingValue = keyValueService.GetValue(PendingKeyValueKeyV2);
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
            if (group == null || !NeedsV2Backfill(group))
            {
                continue;
            }

            if (await TryBackfillPermissionsAsync(group, V2Permissions))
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
            keyValueService.SetValue(PendingKeyValueKeyV2, string.Join(',', stillFailing));
        }

        if (updatedCount > 0)
        {
            logger.LogInformation(
                "Backfilled Merchello reviews permissions on {Count} previously failed user group(s).",
                updatedCount);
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

    private static bool NeedsV2Backfill(IUserGroup group) =>
        group.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase) &&
        (group.Permissions.Contains(MerchelloPermissions.Catalog.Write, StringComparer.OrdinalIgnoreCase) ||
         group.Permissions.Contains(MerchelloPermissions.Settings.Write, StringComparer.OrdinalIgnoreCase)) &&
        V2Permissions.Any(p => !group.Permissions.Contains(p, StringComparer.OrdinalIgnoreCase));

    private Task<bool> TryBackfillAsync(IUserGroup group) =>
        TryBackfillPermissionsAsync(group, MerchelloPermissions.All);

    private async Task<bool> TryBackfillPermissionsAsync(IUserGroup group, IReadOnlyList<string> permissions)
    {
        foreach (var permission in permissions)
        {
            group.Permissions.Add(permission);
        }

        using var _ = MerchelloUserGroupPrivilegeGuardHandler.BeginTrustedStartupScope();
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
