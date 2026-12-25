using Renci.SshNet;
using Renci.SshNet.Common;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>File operations over SFTP. The client must be connected.</summary>
internal sealed class SftpRemoteFiles(SftpClient client) : IRemoteFiles
{
    public Task<bool> ExistsAsync(string path, CancellationToken ct) => client.ExistsAsync(path, ct);

    public async Task<long?> GetSizeAsync(string path, CancellationToken ct) =>
        (await client.GetAttributesAsync(path, ct)).Size;

    public async Task<byte[]?> ReadAsync(string path, CancellationToken ct)
    {
        await using var remoteStream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, ct);
        using var content = new MemoryStream();
        await remoteStream.CopyToAsync(content, ct);
        return content.ToArray();
    }

    public async Task WriteAsync(string path, byte[] content, CancellationToken ct)
    {
        await CreateFolderAsync(path[..Math.Max(0, path.LastIndexOf('/'))], ct);
        await using var remoteStream = await client.OpenAsync(path, FileMode.Create, FileAccess.Write, ct);
        await remoteStream.WriteAsync(content, ct);
        await remoteStream.FlushAsync(ct);
    }

    // The protocol refuses a rename to a name that exists, so a file of another order is never replaced.
    public Task RenameAsync(string path, string newPath, CancellationToken ct) => client.RenameFileAsync(path, newPath, ct);

    public Task DeleteAsync(string path, CancellationToken ct) => client.DeleteFileAsync(path, ct);

    public bool IsRefusal(Exception exception) =>
        exception is NotSupportedException ||
        (exception is SshException and not (SshConnectionException or SshOperationTimeoutException or SftpPathNotFoundException));

    private async Task CreateFolderAsync(string folder, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(folder) || await client.ExistsAsync(folder, ct))
        {
            return;
        }

        var current = "";
        foreach (var part in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = $"{current}/{part}";
            if (!await client.ExistsAsync(current, ct))
            {
                await client.CreateDirectoryAsync(current, ct);
            }
        }
    }
}
