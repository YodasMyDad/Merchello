using Merchello.Core.Authorization;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// One-time idempotent startup backfill mirroring Umbraco v16's <c>AddDocumentPropertyPermissions</c> pattern.
/// Grants all initial Merchello granular permission verbs to any existing Umbraco User Group that already has
/// access to <c>Merchello.Section</c> and has zero <c>Merchello.*</c> permissions configured yet, ensuring
/// zero breaking changes for existing installations upon upgrade.
/// Uses Umbraco's key-value store so subsequent manual revocations are permanently respected.
/// </summary>
public sealed class EnsureMerchelloPermissionsHandler(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState,
    ILogger<EnsureMerchelloPermissionsHandler> logger)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string KeyValueKey = "Merchello.GranularPermissionsSeeded.v1";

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
                return;
            }

            const int pageSize = 200;
            var skip = 0;
            long total;
            var updatedCount = 0;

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
                    if (!group.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (group.Permissions.Any(MerchelloPermissions.IsMerchelloPermission))
                    {
                        continue;
                    }

                    foreach (var permission in MerchelloPermissions.All)
                    {
                        group.Permissions.Add(permission);
                    }

                    var updateAttempt = await userGroupService.UpdateAsync(
                        group,
                        Umbraco.Cms.Core.Constants.Security.SuperUserKey);

                    if (updateAttempt.Success)
                    {
                        updatedCount++;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Failed to backfill Merchello granular permissions for user group '{GroupAlias}': {Status}",
                            group.Alias,
                            updateAttempt.Status);
                    }
                }

                skip += items.Count;
            } while (skip < total);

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
}
