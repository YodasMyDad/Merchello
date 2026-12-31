namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// The file operations of an FTP or SFTP server that <see cref="RemoteFileUpload"/> needs.
/// </summary>
internal interface IRemoteFiles
{
    Task<bool> ExistsAsync(string path, CancellationToken ct);

    /// <summary>The size in bytes, or null when the server does not tell.</summary>
    Task<long?> GetSizeAsync(string path, CancellationToken ct);

    /// <summary>The contents, or null when the server does not allow reading.</summary>
    Task<byte[]?> ReadAsync(string path, CancellationToken ct);

    /// <summary>Writes the file and replaces one that is there. Creates the folder when it is missing.</summary>
    Task WriteAsync(string path, byte[] content, CancellationToken ct);

    Task RenameAsync(string path, string newPath, CancellationToken ct);

    Task DeleteAsync(string path, CancellationToken ct);

    /// <summary>True when the server answered that it does not allow this, so nothing was changed.</summary>
    bool IsRefusal(Exception exception);
}
