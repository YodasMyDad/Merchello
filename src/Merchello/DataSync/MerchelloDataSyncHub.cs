using Merchello.Authorization;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.DataSync;

[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]
public sealed class MerchelloDataSyncHub(
    IDataSyncService dataSyncService,
    IAuthorizationHelper authorizationHelper,
    IMerchelloPermissionEvaluator permissionEvaluator) : Hub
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

        var run = await dataSyncService.GetRunAsync(parsed, Context.ConnectionAborted);
        if (run == null)
        {
            return;
        }

        var requiredPermission = run.EntityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => MerchelloPermissions.Catalog.Read,
            DataSyncEntityType.Customers => MerchelloPermissions.Customers.Read,
            DataSyncEntityType.Orders => MerchelloPermissions.Orders.Read,
            _ => null
        };

        if (requiredPermission == null || !permissionEvaluator.HasPermission(user, requiredPermission))
        {
            throw new HubException("You do not have permission to monitor this data sync run.");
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
