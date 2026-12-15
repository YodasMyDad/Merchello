using Merchello.Authorization;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.DataSync;

[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]
public sealed class MerchelloDataSyncHub(
    IDataSyncService dataSyncService,
    IAuthorizationHelper authorizationHelper,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null) : Hub
{
    public async Task SubscribeRun(string runId)
    {
        if (!Guid.TryParse(runId, out var parsed))
        {
            return;
        }

        if (Context.User == null ||
            !authorizationHelper.TryGetUmbracoUser(Context.User, out IUser? user) ||
            user == null)
        {
            return;
        }

        DataSyncRunDto? run;
        using (storeContext?.BeginAllStoresScope())
        {
            run = await dataSyncService.GetRunAsync(parsed, Context.ConnectionAborted);
        }

        if (run == null)
        {
            return;
        }

        var requiredPermission = run.EntityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => MerchelloPermissions.Catalog.Read,
            DataSyncEntityType.Customers => MerchelloPermissions.Customers.Read,
            DataSyncEntityType.Orders => MerchelloPermissions.Orders.Read,
            DataSyncEntityType.Shipping => MerchelloPermissions.Settings.Read,
            DataSyncEntityType.Reviews => MerchelloPermissions.Reviews.Read,
            _ => null
        };

        if (requiredPermission == null || !permissionEvaluator.HasPermission(user, requiredPermission))
        {
            throw new HubException("You do not have permission to monitor this data sync run.");
        }

        if (!permissionEvaluator.IsAdministrator(user))
        {
            if (multiStoreService != null)
            {
                var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, Context.ConnectionAborted);
                if (allStores.Count > 0)
                {
                    var targetStore = run.StoreId.HasValue
                        ? allStores.FirstOrDefault(s => s.Id == run.StoreId.Value)
                        : allStores.FirstOrDefault(s => s.IsDefault);

                    if (targetStore == null || !permissionEvaluator.HasStoreAccess(user, targetStore))
                    {
                        throw new HubException("You do not have permission to monitor this data sync run.");
                    }
                }
            }
            else if (run.StoreId.HasValue && storeContext != null && !run.StoreId.MatchesStoreScope(storeContext))
            {
                throw new HubException("You do not have permission to monitor this data sync run.");
            }
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, BuildRunGroupName(parsed));
    }

    public async Task UnsubscribeRun(string runId)
    {
        if (Guid.TryParse(runId, out var parsed))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, BuildRunGroupName(parsed));
        }
    }

    public static string BuildRunGroupName(Guid runId) => $"datasync-run:{runId:N}";
}
