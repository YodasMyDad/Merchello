namespace Merchello.Core.DataSync.Models;

/// <summary>
/// An import, export or report file in the DataSync folder of this server.
/// </summary>
public sealed record DataSyncArtifactFile(string FilePath, DateTime LastWriteTimeUtc);
