using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

namespace Merchello.Tests.Fulfilment.Providers.SupplierDirect;

/// <summary>A supplier's server behind the real upload rules.</summary>
internal sealed class FakeSupplierServer : IFtpClient, IFtpClientFactory
{
    public FakeRemoteFiles Remote { get; } = new();

    public bool IsUnreachable { get; set; }

    /// <summary>The supplier's files, without leftovers of uploads.</summary>
    public IReadOnlyList<string> Orders => [.. Remote.Files.Keys.Where(f => !f.EndsWith(".part")).Order()];

    public Task<IFtpClient> CreateClientAsync(FtpConnectionSettings settings, CancellationToken ct = default) =>
        IsUnreachable
            ? throw new IOException("The connection was refused")
            : Task.FromResult<IFtpClient>(this);

    public Task<FtpTestResult> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(FtpTestResult.Succeeded());

    public async Task<bool> UploadFileAsync(string remotePath, byte[] content, bool overwrite = false, CancellationToken ct = default)
    {
        await Task.Yield();
        return await RemoteFileUpload.UploadAsync(Remote, remotePath, content, overwrite, ct);
    }

    public Task<RemoteFileState> CompareFileAsync(string remotePath, byte[] content, CancellationToken ct = default) =>
        RemoteFileUpload.CompareAsync(Remote, remotePath, content, ct);

    public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default) => Remote.ExistsAsync(remotePath, ct);

    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
