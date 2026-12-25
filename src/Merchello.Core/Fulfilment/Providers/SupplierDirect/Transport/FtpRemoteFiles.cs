using FluentFTP;
using FluentFTP.Exceptions;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>File operations over FTP. The client must be connected.</summary>
internal sealed class FtpRemoteFiles(AsyncFtpClient client) : IRemoteFiles
{
    public Task<bool> ExistsAsync(string path, CancellationToken ct) => client.FileExists(path, ct);

    public async Task<long?> GetSizeAsync(string path, CancellationToken ct) =>
        await client.GetFileSize(path, -1, ct) is >= 0 and var size ? size : null;

    public async Task<byte[]?> ReadAsync(string path, CancellationToken ct) => await client.DownloadBytes(path, ct);

    public async Task WriteAsync(string path, byte[] content, CancellationToken ct)
    {
        using var stream = new MemoryStream(content);
        var status = await client.UploadStream(stream, path, FtpRemoteExists.Overwrite, createRemoteDir: true, token: ct);
        if (status != FtpStatus.Success)
        {
            throw new IOException($"The FTP server did not accept {path}: connection status {status}.");
        }
    }

    public Task RenameAsync(string path, string newPath, CancellationToken ct) => client.Rename(path, newPath, ct);

    public Task DeleteAsync(string path, CancellationToken ct) => client.DeleteFile(path, ct);

    // Replies that start with 5 are permanent refusals. The library wraps some of them.
    public bool IsRefusal(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is FtpCommandException command)
            {
                return command.CompletionCode?.StartsWith('5') == true;
            }
        }

        return false;
    }
}
