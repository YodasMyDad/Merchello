using Merchello.Core.Authorization;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// Grants the built-in Administrators user group access to the Merchello section and initial
/// Merchello granular permissions once on first install.
/// Uses Umbraco's key-value store so manually revoking access later is respected.
/// </summary>
public class EnsureAdminSectionAccessHandler(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState,
    ILogger<EnsureAdminSectionAccessHandler> logger)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    private const string KeyValueKey = "Merchello.AdminSectionAccessGranted";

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

            var adminGroup = await userGroupService.GetAsync(Umbraco.Cms.Core.Constants.Security.AdminGroupAlias);
            if (adminGroup == null)
            {
                logger.LogDebug("Administrators user group not found; skipping automatic Merchello section grant.");
                return;
            }

            var updated = false;
            if (!adminGroup.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase))
            {
                adminGroup.AddAllowedSection(Core.Constants.Sections.Merchello);
                updated = true;
            }

            if (!adminGroup.Permissions.Any(MerchelloPermissions.IsMerchelloPermission))
            {
                foreach (var permission in MerchelloPermissions.All)
                {
                    adminGroup.Permissions.Add(permission);
                }
                updated = true;
            }

            if (updated)
            {
                var updateAttempt = await userGroupService.UpdateAsync(
                    adminGroup,
                    Umbraco.Cms.Core.Constants.Security.SuperUserKey);

                if (!updateAttempt.Success)
                {
                    logger.LogWarning(
                        "Failed to grant Merchello section access to Administrators user group: {Status}",
                        updateAttempt.Status);
                    return;
                }

                logger.LogInformation("Granted Merchello section access and permissions to Administrators user group.");
            }

            keyValueService.SetValue(KeyValueKey, "true");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not automatically grant Merchello section access to Administrators user group.");
        }
    }
}
