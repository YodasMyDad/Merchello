using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

namespace Merchello.Tests.Fulfilment.Providers.SupplierDirect;

/// <summary>The files on a supplier's server, with the faults such a server or its connection can have.</summary>
internal sealed class FakeRemoteFiles : IRemoteFiles
{
    private sealed class RefusedException() : Exception("550 Permission denied");

    public Dictionary<string, byte[]> Files { get; } = [];

    /// <summary>The connection drops during this write (1 is the next one), when this many bytes have arrived.</summary>
    public (int Write, int Bytes)? DropDuringWrite { get; set; }

    /// <summary>The connection drops during the next rename, before or after the server did it.</summary>
    public bool? DropAfterRename { get; set; }

    /// <summary>The server stays connected, but never answers from this step on.</summary>
    public string? HangsAt { get; set; }

    public bool RefusesRename { get; set; }
    public bool RefusesTemporaryNames { get; set; }
    public bool RefusesReading { get; set; }
    public bool RefusesAllWrites { get; set; }

    /// <summary>Runs just before a rename, for example to let another server take the name.</summary>
    public Action? BeforeRename { get; set; }

    public Task<bool> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(Files.ContainsKey(path));

    public Task<long?> GetSizeAsync(string path, CancellationToken ct) =>
        Task.FromResult(RefusesReading ? null : (long?)Files[path].Length);

    public Task<byte[]?> ReadAsync(string path, CancellationToken ct) =>
        Task.FromResult(RefusesReading ? null : Files[path]);

    public async Task WriteAsync(string path, byte[] content, CancellationToken ct)
    {
        await HangAsync("write", ct);
        if (RefusesAllWrites || (RefusesTemporaryNames && path.EndsWith(".part")))
        {
            throw new RefusedException();
        }

        if (DropDuringWrite is { } drop)
        {
            DropDuringWrite = drop.Write > 1 ? (drop.Write - 1, drop.Bytes) : null;
            if (drop.Write <= 1)
            {
                Files[path] = content[..Math.Min(drop.Bytes, content.Length)];
                throw new IOException("The connection was lost");
            }
        }

        Files[path] = content;
    }

    public async Task RenameAsync(string path, string newPath, CancellationToken ct)
    {
        await HangAsync("rename", ct);
        BeforeRename?.Invoke();
        BeforeRename = null;
        if (RefusesRename || Files.ContainsKey(newPath))
        {
            throw new RefusedException();
        }

        var dropped = DropAfterRename;
        DropAfterRename = null;
        if (dropped != false)
        {
            Files[newPath] = Files[path];
            Files.Remove(path);
        }

        if (dropped.HasValue)
        {
            throw new IOException("The connection was lost");
        }
    }

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        Files.Remove(path);
        return Task.CompletedTask;
    }

    public bool IsRefusal(Exception exception) => exception is RefusedException;

    private Task HangAsync(string step, CancellationToken ct) =>
        HangsAt == step ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
}
