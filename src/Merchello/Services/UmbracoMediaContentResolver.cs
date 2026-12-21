using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;

namespace Merchello.Services;

/// <summary>
/// Loads Umbraco media file bytes via <see cref="MediaFileManager"/> (with safe webroot fallback)
/// for server-side PDF branding.
/// </summary>
public class UmbracoMediaContentResolver(
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    MediaFileManager mediaFileManager,
    ILogger<UmbracoMediaContentResolver> logger,
    IWebHostEnvironment? webHostEnvironment = null) : IMediaContentResolver
{
    private const int MaxLogoBytes = 5 * 1024 * 1024; // 5 MB safety cap

    public async Task<byte[]?> ReadMediaBytesAsync(Guid? mediaKey, CancellationToken ct = default)
    {
        if (!mediaKey.HasValue || mediaKey.Value == Guid.Empty)
        {
            return null;
        }

        try
        {
            var media = mediaService.GetById(mediaKey.Value);
            if (media == null || media.Trashed)
            {
                return null;
            }

            if (!media.TryGetMediaPath("umbracoFile", mediaUrlGenerators, out var mediaPath) ||
                string.IsNullOrWhiteSpace(mediaPath))
            {
                return null;
            }

            // Primary path: Umbraco MediaFileManager (works with local disk, Azure Blob, S3, etc.)
            if (mediaFileManager.FileSystem.FileExists(mediaPath))
            {
                await using var stream = mediaFileManager.FileSystem.OpenFile(mediaPath);
                return await ReadBoundedBytesAsync(stream, ct);
            }

            // Fallback: resolve relative /media/... path under WebRootPath with canonical traversal guard
            var webRoot = webHostEnvironment?.WebRootPath;
            if (!string.IsNullOrWhiteSpace(webRoot))
            {
                var trimmed = mediaPath.Trim().TrimStart('~', '/', '\\');
                var fullRoot = Path.GetFullPath(webRoot);
                if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
                {
                    fullRoot += Path.DirectorySeparatorChar;
                }

                var candidate = Path.GetFullPath(Path.Combine(fullRoot, trimmed));
                if (candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(candidate))
                {
                    await using var fileStream = File.OpenRead(candidate);
                    return await ReadBoundedBytesAsync(fileStream, ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to read media bytes for media key {MediaKey}", mediaKey.Value);
        }

        return null;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var totalRead = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > MaxLogoBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }
}
