using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Merchello.DataSync;

public class DataSyncSignalRProgressNotifier(
    IHubContext<MerchelloDataSyncHub> hubContext,
    ILogger<DataSyncSignalRProgressNotifier> logger) : IDataSyncProgressNotifier
{
    public async Task PublishProgressAsync(DataSyncProgressUpdate update, CancellationToken cancellationToken = default)
    {
        try
        {
            // Broadcast strictly to subscribers authorized for this specific DataSync run group
            await hubContext.Clients
                .Group(MerchelloDataSyncHub.BuildRunGroupName(update.RunId))
                .SendAsync("DataSyncProgress", update, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Non-fatal SignalR broadcast error for DataSync run {RunId}", update.RunId);
        }
    }
}
