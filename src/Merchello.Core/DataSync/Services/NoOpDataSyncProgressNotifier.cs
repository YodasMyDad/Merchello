using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Core.DataSync.Services;

public class NoOpDataSyncProgressNotifier : IDataSyncProgressNotifier
{
    public Task PublishProgressAsync(DataSyncProgressUpdate update, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
