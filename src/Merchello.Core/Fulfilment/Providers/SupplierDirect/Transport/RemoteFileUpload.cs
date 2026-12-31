using System.Security.Cryptography;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// Puts a file on a supplier's server in such a way that the supplier never sees half of it: it is written under a
/// temporary name and renamed when it is complete.
/// </summary>
internal static class RemoteFileUpload
{
    /// <returns>False when there is a file already and <paramref name="overwrite"/> is false.</returns>
    /// <exception cref="FileNotDeliveredException">The upload failed before the file got its final name.</exception>
    public static async Task<bool> UploadAsync(
        IRemoteFiles files,
        string path,
        byte[] content,
        bool overwrite,
        CancellationToken ct)
    {
        var temporaryPath = GetTemporaryPath(path, content);
        try
        {
            if (!overwrite && await files.ExistsAsync(path, ct))
            {
                return false;
            }

            await files.WriteAsync(temporaryPath, content, ct);
            await EnsureCompleteAsync(files, temporaryPath, content, ct);
            if (overwrite && await files.ExistsAsync(path, ct))
            {
                await files.DeleteAsync(path, ct);
            }
        }
        catch (Exception ex) when (files.IsRefusal(ex))
        {
            return await UploadDirectlyAsync(files, path, temporaryPath, content, ct);
        }
        catch (Exception ex)
        {
            throw new FileNotDeliveredException(ex);
        }

        try
        {
            await files.RenameAsync(temporaryPath, path, ct);
            return true;
        }
        catch (Exception ex) when (files.IsRefusal(ex))
        {
            // The server does not allow renaming, or another upload took the name in the meantime.
            if (!overwrite && await files.ExistsAsync(path, ct))
            {
                await TryDeleteAsync(files, temporaryPath, ct);
                return false;
            }

            return await UploadDirectlyAsync(files, path, temporaryPath, content, ct);
        }
    }

    /// <summary>Compares the file at <paramref name="path"/> with the contents it should have.</summary>
    public static async Task<RemoteFileState> CompareAsync(
        IRemoteFiles files,
        string path,
        byte[] content,
        CancellationToken ct)
    {
        if (!await files.ExistsAsync(path, ct))
        {
            return RemoteFileState.Missing;
        }

        byte[]? existing;
        try
        {
            if (await files.GetSizeAsync(path, ct) > content.Length)
            {
                return RemoteFileState.Different;
            }

            existing = await files.ReadAsync(path, ct);
        }
        catch (Exception ex) when (files.IsRefusal(ex))
        {
            existing = null;
        }

        if (existing == null)
        {
            return RemoteFileState.Unknown;
        }

        if (!content.AsSpan().StartsWith(existing))
        {
            return RemoteFileState.Different;
        }

        return existing.Length == content.Length ? RemoteFileState.Same : RemoteFileState.Partial;
    }

    /// <summary>
    /// The name the file has until it is complete. It follows from the contents, so a retry replaces its own leftover and
    /// two orders never write to the same file.
    /// </summary>
    public static string GetTemporaryPath(string path, byte[] content)
    {
        var folderEnd = path.LastIndexOf('/') + 1;
        var hash = Convert.ToHexString(SHA256.HashData(content))[..12].ToLowerInvariant();
        return $"{path[..folderEnd]}.{path[folderEnd..]}.{hash}.part";
    }

    // Some suppliers only allow writing new files. A cut-off upload is then visible to them, but the next attempt sees it.
    private static async Task<bool> UploadDirectlyAsync(
        IRemoteFiles files,
        string path,
        string temporaryPath,
        byte[] content,
        CancellationToken ct)
    {
        try
        {
            await files.WriteAsync(path, content, ct);
        }
        catch (Exception ex) when (files.IsRefusal(ex))
        {
            throw new FileNotDeliveredException(ex);
        }

        await EnsureCompleteAsync(files, path, content, ct);
        await TryDeleteAsync(files, temporaryPath, ct);
        return true;
    }

    private static async Task EnsureCompleteAsync(IRemoteFiles files, string path, byte[] content, CancellationToken ct)
    {
        long? size;
        try
        {
            size = await files.GetSizeAsync(path, ct);
        }
        catch (Exception ex) when (files.IsRefusal(ex))
        {
            return;
        }

        if (size.HasValue && size != content.Length)
        {
            throw new IOException($"The server saved {size} of {content.Length} bytes, as if the connection was lost.");
        }
    }

    private static async Task TryDeleteAsync(IRemoteFiles files, string path, CancellationToken ct)
    {
        try
        {
            await files.DeleteAsync(path, ct);
        }
        catch (Exception)
        {
            // Only the leftover of an upload.
        }
    }
}
