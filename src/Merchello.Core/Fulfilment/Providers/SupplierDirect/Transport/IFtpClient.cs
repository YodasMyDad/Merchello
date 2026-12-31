namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// Abstraction for FTP/SFTP file operations.
/// Implements IAsyncDisposable for connection cleanup.
/// </summary>
public interface IFtpClient : IAsyncDisposable
{
    /// <summary>
    /// Tests the connection to the remote server.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Test result indicating success or failure with error details.</returns>
    Task<FtpTestResult> TestConnectionAsync(CancellationToken ct = default);

    /// <summary>
    /// Uploads a file to the remote path.
    /// </summary>
    /// <param name="remotePath">Full path on the remote server including filename.</param>
    /// <param name="content">File content as bytes.</param>
    /// <param name="overwrite">Whether to overwrite if file exists.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the whole file has its final name, false if skipped (file exists and overwrite is false).</returns>
    /// <exception cref="FileNotDeliveredException">The upload failed and it is certain that there is no file.</exception>
    Task<bool> UploadFileAsync(
        string remotePath,
        byte[] content,
        bool overwrite = false,
        CancellationToken ct = default);

    /// <summary>
    /// Checks if a file exists at the remote path.
    /// </summary>
    /// <param name="remotePath">Full path on the remote server.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the file exists.</returns>
    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default);

    /// <summary>
    /// Compares the file at the remote path with the contents it should have. A client that does not implement this cannot
    /// tell whether a file that exists is the right one.
    /// </summary>
    async Task<RemoteFileState> CompareFileAsync(string remotePath, byte[] content, CancellationToken ct = default) =>
        await FileExistsAsync(remotePath, ct) ? RemoteFileState.Unknown : RemoteFileState.Missing;

    /// <summary>
    /// Disconnects from the remote server.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task DisconnectAsync(CancellationToken ct = default);
}
