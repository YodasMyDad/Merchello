using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.DataSync.Services;

public class DataSyncArtifactService(
    IHostEnvironment hostEnvironment,
    IOptions<DataSyncSettings> settings,
    ILogger<DataSyncArtifactService> logger) : IDataSyncArtifactService
{
    private static readonly char[] InvalidFileNameChars =
        [.. Path.GetInvalidFileNameChars(), '<', '>', ':', '"', '|', '?', '*'];

    private readonly string _baseStoragePath = hostEnvironment.MapPath(settings.Value.ArtifactStoragePath);

    public async Task<(string FileName, string FilePath, long FileSizeBytes)> SaveSessionArtifactAsync(
        string originalFileName,
        Stream content,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        var folderPath = GetSubfolderPath("sessions");
        Directory.CreateDirectory(folderPath);

        var safeOriginalName = SanitizeFileName(string.IsNullOrWhiteSpace(originalFileName) ? "import.csv" : originalFileName);
        var fileName = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}-{safeOriginalName}";
        var fullPath = Path.Combine(folderPath, fileName);

        ValidatePathSecurity(fullPath);

        if (content.CanSeek)
        {
            content.Seek(0, SeekOrigin.Begin);
            if (content.Length > maxBytes)
            {
                throw new InvalidOperationException($"File '{originalFileName}' exceeded the maximum allowed size of {maxBytes} bytes.");
            }
        }

        long totalBytes = 0;
        try
        {
            await using var fileStream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalBytes += read;
                if (totalBytes > maxBytes)
                {
                    throw new InvalidOperationException($"File '{originalFileName}' exceeded the maximum allowed size of {maxBytes} bytes.");
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch
        {
            await DeleteIfExistsAsync(fullPath, CancellationToken.None);
            throw;
        }

        logger.LogDebug("Saved DataSync artifact {FilePath} ({Bytes} bytes)", fullPath, totalBytes);
        return (safeOriginalName, fullPath, totalBytes);
    }

    public Task<(string FileName, string FilePath, Stream Stream)> CreateArtifactAsync(
        string subFolder,
        string suggestedFileName,
        CancellationToken cancellationToken = default)
    {
        var safeFolder = SanitizeFileName(string.IsNullOrWhiteSpace(subFolder) ? "exports" : subFolder);
        var folderPath = GetSubfolderPath(safeFolder);
        Directory.CreateDirectory(folderPath);

        var safeFileName = SanitizeFileName(string.IsNullOrWhiteSpace(suggestedFileName) ? "export.csv" : suggestedFileName);
        var storedName = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}-{safeFileName}";
        var fullPath = Path.Combine(folderPath, storedName);

        ValidatePathSecurity(fullPath);

        Stream stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return Task.FromResult((safeFileName, fullPath, stream));
    }

    public Task<Stream?> OpenReadAsync(string? filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult<Stream?>(null);
        }

        ValidatePathSecurity(filePath);
        if (!File.Exists(filePath))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult<Stream?>(stream);
    }

    public Task DeleteIfExistsAsync(string? filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.CompletedTask;
        }

        try
        {
            ValidatePathSecurity(filePath);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete DataSync artifact {FilePath}", filePath);
        }

        return Task.CompletedTask;
    }

    private string GetSubfolderPath(string subFolder) =>
        Path.Combine(_baseStoragePath, subFolder, DateTime.UtcNow.ToString("yyyyMMdd"));

    private void ValidatePathSecurity(string fullPath)
    {
        var normalized = fullPath.Replace('\\', Path.DirectorySeparatorChar);
        var resolvedPath = Path.GetFullPath(normalized);
        var resolvedBasePath = Path.GetFullPath(_baseStoragePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var resolvedBasePathWithSeparator = $"{resolvedBasePath}{Path.DirectorySeparatorChar}";

        var isWithinBasePath = resolvedPath.Equals(resolvedBasePath, StringComparison.OrdinalIgnoreCase) ||
                               resolvedPath.StartsWith(resolvedBasePathWithSeparator, StringComparison.OrdinalIgnoreCase);

        if (!isWithinBasePath)
        {
            throw new InvalidOperationException($"Path traversal attempt detected: {fullPath}");
        }
    }

    private static string SanitizeFileName(string fileName)
    {
        var sanitized = string.Join("_", fileName.Split(InvalidFileNameChars, StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return "artifact.csv";
        }

        return sanitized.Length > 180 ? sanitized[..180] : sanitized;
    }
}
