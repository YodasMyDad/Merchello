using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Composers;

/// <summary>
/// Until now <c>Orders.Write</c> was enough to issue a gift card with an AI assistant. When a store lets assistants
/// propose changes, the groups with that permission get <c>GiftCards.Manage</c>, once, so they can still do it. Other
/// sites get nothing, because this permission also allows changes to gift cards in the Backoffice.
/// Runs after the migrations, because it reads the settings of the stores.
/// </summary>
public sealed class EnsureMcpGiftCardPermissionsHandler(
    IUserGroupService userGroupService,
    IKeyValueService keyValueService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptionsMonitor<McpOptions> mcpOptions,
    IRuntimeState runtimeState,
    ILogger<EnsureMcpGiftCardPermissionsHandler> logger,
    IMerchelloStartupState? startupState,
    ICoreScopeProvider? coreScopeProvider)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.McpGiftCardPermissionsSeeded.v1";
    internal const string StepName = "EnsureMcpGiftCardPermissions";

    private static readonly MerchelloPermissionBackfill Backfill = new(
        "MCP gift card",
        BackfillStateKey,
        [MerchelloPermissions.GiftCards.Manage],
        IsNeededFor);

    /// <summary>Kept for code that constructs this handler. The container uses the other constructor.</summary>
    public EnsureMcpGiftCardPermissionsHandler(
        IUserGroupService userGroupService,
        IKeyValueService keyValueService,
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        IOptionsMonitor<McpOptions> mcpOptions,
        IRuntimeState runtimeState,
        ILogger<EnsureMcpGiftCardPermissionsHandler> logger,
        IMerchelloStartupState? startupState = null)
        : this(userGroupService, keyValueService, efCoreScopeProvider, mcpOptions, runtimeState, logger, startupState, null)
    {
    }

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken) =>
        notification.RuntimeLevel == RuntimeLevel.Run ? ExecuteAsync(cancellationToken) : Task.CompletedTask;

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken);

    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run || startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogWarning("User groups that issue gift cards with an AI assistant did not get the gift card permission yet, because the Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => RunAsync(stepCt),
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

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (keyValueService.GetValue(BackfillStateKey) != "true" && !await CanAssistantsProposeChangesAsync(cancellationToken))
        {
            keyValueService.SetValue(BackfillStateKey, "true");
            return;
        }

        await new MerchelloPermissionBackfillRunner(userGroupService, keyValueService, logger, coreScopeProvider).RunAsync(Backfill);
    }

    private async Task<bool> CanAssistantsProposeChangesAsync(CancellationToken cancellationToken)
    {
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var stores = await scope.ExecuteWithContextAsync(db =>
            db.MerchelloStores.AsNoTracking().Where(s => s.IsActive).ToListAsync(cancellationToken));
        scope.Complete();
        return stores.Any(s => s.Mcp is { Enabled: true, AllowWriteProposals: true });
    }

    private static bool IsNeededFor(IUserGroup group) =>
        group.Permissions.Contains(MerchelloPermissions.Orders.Write, StringComparer.OrdinalIgnoreCase) &&
        !group.Permissions.Contains(MerchelloPermissions.GiftCards.Manage, StringComparer.OrdinalIgnoreCase);
}
