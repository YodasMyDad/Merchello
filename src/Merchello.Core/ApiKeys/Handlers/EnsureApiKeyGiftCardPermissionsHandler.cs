using System.Text.Json;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ApiKeys.Handlers;

/// <summary>
/// Gives the two gift card permissions, once, to every API key that has <c>Discounts.Write</c>. Until now that
/// permission allowed all changes to gift cards, so integrations keep working. A permission that an administrator takes
/// away later stays away.
/// </summary>
public class EnsureApiKeyGiftCardPermissionsHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IKeyValueService keyValueService,
    IRuntimeState runtimeState,
    ILogger<EnsureApiKeyGiftCardPermissionsHandler> logger,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.ApiKeyGiftCardPermissionsSeeded.v1";
    internal const string StepName = "EnsureApiKeyGiftCardPermissions";

    private static readonly IReadOnlyList<string> NewPermissions =
    [
        MerchelloPermissions.GiftCards.Manage,
        MerchelloPermissions.GiftCards.ViewCodes
    ];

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
            logger.LogWarning("API keys did not get the gift card permissions yet, because the Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    async () =>
                    {
                        if (keyValueService.GetValue(BackfillStateKey) != "done")
                        {
                            await AddPermissionsAsync(stepCt);
                            keyValueService.SetValue(BackfillStateKey, "done");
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

    private async Task AddPermissionsAsync(CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var changed = 0;
            foreach (var apiKey in await db.CommerceApiKeys.ToListAsync(cancellationToken))
            {
                var permissions = CommerceApiKeyPrincipalHelper.DeserializeStringList(apiKey.PermissionsJson);
                var added = NewPermissions.Except(permissions, StringComparer.OrdinalIgnoreCase).ToList();
                if (added.Count == 0 || !permissions.Contains(MerchelloPermissions.Discounts.Write, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                apiKey.PermissionsJson = JsonSerializer.Serialize(permissions.Concat(added));
                changed++;
            }

            await db.SaveChangesAsync(cancellationToken);
            return changed;
        });
        scope.Complete();
        if (count > 0)
        {
            logger.LogInformation("Gave the gift card permissions to {Count} API key(s) that have the permission to change discounts.", count);
        }
    }
}
