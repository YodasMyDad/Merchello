using Merchello.Core.Authorization;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// Grants the built-in Administrators user group access to the Merchello section and initial
/// Merchello granular permissions once on first install.
/// Uses Umbraco's key-value store so manually revoking access later is respected.
/// Runs during <see cref="UmbracoApplicationStartingNotification"/> before Kestrel accepts requests,
/// with an automatic retry pass on <see cref="UmbracoApplicationStartedNotification"/> if incomplete.
/// </summary>
public class EnsureAdminSectionAccessHandler(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState,
    ILogger<EnsureAdminSectionAccessHandler> logger,
    IMerchelloStartupState? startupState,
    ICoreScopeProvider? coreScopeProvider)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    private const string KeyValueKey = "Merchello.AdminSectionAccessGranted";
    internal const string StepName = "EnsureAdminSectionAccess";

    /// <summary>Kept for code that constructs this handler. The container uses the other constructor.</summary>
    public EnsureAdminSectionAccessHandler(
        IUserGroupService userGroupService,
        IKeyValueService keyValueService,
        IRuntimeState runtimeState,
        ILogger<EnsureAdminSectionAccessHandler> logger,
        IMerchelloStartupState? startupState = null)
        : this(userGroupService, keyValueService, runtimeState, logger, startupState, null)
    {
    }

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
            async stepCt => await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                async () =>
                {
                    if (string.Equals(keyValueService.GetValue(KeyValueKey), "true", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    using (MerchelloUserGroupPrivilegeGuardHandler.BeginTrustedStartupScope())
                    {
                        if (!await StartupUserGroupUpdate.RunAsync(coreScopeProvider, GrantAccessAsync))
                        {
                            return false;
                        }
                    }

                    keyValueService.SetValue(KeyValueKey, "true");
                    return true;
                },
                logger,
                StepName,
                stepCt),
            logger,
            cancellationToken);

        if (completed)
        {
            startupState?.MarkStepCompleted(StepName);
        }
    }

    private async Task<bool> GrantAccessAsync()
    {
        var adminGroup = await userGroupService.GetAsync(Umbraco.Cms.Core.Constants.Security.AdminGroupAlias);
        if (adminGroup == null)
        {
            logger.LogWarning("Administrators user group not found; deferring automatic Merchello section grant.");
            return false;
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
                return false;
            }

            logger.LogInformation("Granted Merchello section access and permissions to Administrators user group.");
        }

        return true;
    }
}
