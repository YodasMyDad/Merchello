using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncProgressNotifier
{
    Task PublishProgressAsync(DataSyncProgressUpdate update, CancellationToken cancellationToken = default);
}
