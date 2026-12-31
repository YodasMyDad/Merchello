using Microsoft.AspNetCore.Hosting;
using Umbraco.Cms.Core.IO;

namespace Merchello.Services;

/// <summary>
/// Opens the file behind a download, wherever the site keeps its media.
/// </summary>
internal static class DownloadFile
{
    /// <summary>
    /// Opens the file through Umbraco's media storage, so local disk, Azure Blob Storage and S3 all work. A file that is
    /// not there is looked up under the web root.
    /// </summary>
    /// <returns>The content, or null when the file is in neither place. The caller disposes it.</returns>
    /// <exception cref="UnauthorizedAccessException">The path leaves the folder that media is served from.</exception>
    public static Stream? Open(string path, MediaFileManager? mediaFileManager, IWebHostEnvironment? webHostEnvironment)
    {
        // Checked before any storage is asked, because a cloud file system does not have to resolve ".." itself.
        var fullPath = GetPathUnderWebRoot(path, webHostEnvironment);

        if (mediaFileManager?.FileSystem is { } storage && storage.FileExists(path))
        {
            return storage.OpenFile(path);
        }

        return File.Exists(fullPath) ? File.OpenRead(fullPath) : null;
    }

    private static string GetPathUnderWebRoot(string path, IWebHostEnvironment? webHostEnvironment)
    {
        var webRoot = Path.GetFullPath(!string.IsNullOrWhiteSpace(webHostEnvironment?.WebRootPath)
            ? webHostEnvironment.WebRootPath
            : Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"));
        var webRootPrefix = webRoot.EndsWith(Path.DirectorySeparatorChar) ? webRoot : webRoot + Path.DirectorySeparatorChar;
        var relativePath = path.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(webRoot, relativePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return fullPath.StartsWith(webRootPrefix, comparison) && !path.Split('/', '\\').Contains("..")
            ? fullPath
            : throw new UnauthorizedAccessException("The path of the download is outside the media folder.");
    }
}
