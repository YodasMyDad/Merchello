using Merchello.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Merchello.DataSync;

[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]
public sealed class MerchelloDataSyncHub : Hub
{
    public async Task SubscribeRun(string runId)
    {
        if (Guid.TryParse(runId, out var parsed))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, BuildRunGroupName(parsed));
        }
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
