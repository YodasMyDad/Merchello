namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Whether the files of a session or run hold a customer who was removed.
/// </summary>
internal enum DataSyncFileCheck
{
    Clean,

    /// <summary>
    /// The address in the file can also be someone else's. Nothing was changed.
    /// </summary>
    Possible,

    /// <summary>
    /// They did, and are deleted.
    /// </summary>
    Deleted,

    /// <summary>
    /// A file is not on this server, is in use, or the marks were made with other keys. The marks stay.
    /// </summary>
    Unknown
}
