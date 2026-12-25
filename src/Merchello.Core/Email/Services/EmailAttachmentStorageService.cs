using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Service for managing email attachment temp file storage.
/// Stores attachments as files in App_Data/Email_Attachments/{deliveryId}/.
/// </summary>
public class EmailAttachmentStorageService(
    IHostEnvironment hostEnvironment,
    IOptions<EmailSettings> emailSettings,
    ILogger<EmailAttachmentStorageService> logger) : IEmailAttachmentStorageService
{
    private readonly string _baseStoragePath = hostEnvironment.MapPath(emailSettings.Value.AttachmentStoragePath);

    // Consistent across platforms — include '/' and '\\' explicitly because Path.GetInvalidFileNameChars() varies by OS
    private static readonly char[] InvalidFileNameChars =
        [.. Path.GetInvalidFileNameChars(), '/', '\\', '<', '>', ':', '"', '|', '?', '*'];

    public async Task<StoredAttachmentReference> SaveAttachmentAsync(
        Guid deliveryId,
        EmailAttachmentResult result,
        CancellationToken ct = default)
    {
        var deliveryFolder = GetDeliveryFolderPath(deliveryId);
        ValidatePathSecurity(deliveryFolder, _baseStoragePath);
        Directory.CreateDirectory(deliveryFolder);

        // Two attachments of one email can have the same name; the stored file must not replace the other one.
        var sanitizedFileName = SanitizeFileName(result.FileName);
        for (var copy = 2; File.Exists(Path.Combine(deliveryFolder, sanitizedFileName)); copy++)
        {
            sanitizedFileName = $"{copy}-{SanitizeFileName(result.FileName)}";
        }

        var filePath = Path.Combine(deliveryFolder, sanitizedFileName);

        // Security: Ensure file path stays strictly within this delivery's folder
        ValidatePathSecurity(filePath, deliveryFolder);

        await File.WriteAllBytesAsync(filePath, result.Content, ct);

        var storagePath = $"{deliveryId}/{sanitizedFileName}";

        logger.LogDebug(
            "Saved attachment {FileName} ({Size} bytes) for delivery {DeliveryId}",
            result.FileName, result.Content.Length, deliveryId);

        return new StoredAttachmentReference
        {
            StoragePath = storagePath,
            FileName = result.FileName,
            ContentType = result.ContentType,
            FileSizeBytes = result.Content.Length,
            CreatedUtc = DateTime.UtcNow
        };
    }

    public async Task<byte[]?> LoadAttachmentAsync(string storagePath, CancellationToken ct = default)
    {
        var fullPath = GetFullPath(storagePath);

        // Security: Ensure path stays strictly within storage folder
        ValidatePathSecurity(fullPath, _baseStoragePath);

        if (!File.Exists(fullPath))
        {
            logger.LogWarning("Attachment file not found: {StoragePath}", storagePath);
            return null;
        }

        return await File.ReadAllBytesAsync(fullPath, ct);
    }

    public bool DeleteDeliveryAttachments(Guid deliveryId)
    {
        var deliveryFolder = GetDeliveryFolderPath(deliveryId);
        ValidatePathSecurity(deliveryFolder, _baseStoragePath);

        if (Directory.Exists(deliveryFolder))
        {
            try
            {
                Directory.Delete(deliveryFolder, recursive: true);
                logger.LogDebug("Deleted attachment folder for delivery {DeliveryId}", deliveryId);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete attachment folder for delivery {DeliveryId}", deliveryId);
            }
        }

        return false;
    }

    public bool FileExists(string storagePath)
    {
        try
        {
            var fullPath = GetFullPath(storagePath);
            ValidatePathSecurity(fullPath, _baseStoragePath);
            return File.Exists(fullPath);
        }
        catch
        {
            return false;
        }
    }

    public IEnumerable<string> GetExpiredDeliveryFolders(int retentionHours)
    {
        if (!Directory.Exists(_baseStoragePath))
            yield break;

        var cutoff = DateTime.UtcNow.AddHours(-retentionHours);

        foreach (var folder in Directory.GetDirectories(_baseStoragePath))
        {
            var folderInfo = new DirectoryInfo(folder);

            // Check if folder creation time is older than retention period
            if (folderInfo.CreationTimeUtc < cutoff)
            {
                yield return folderInfo.Name;
            }
        }
    }

    private string GetDeliveryFolderPath(Guid deliveryId)
    {
        return Path.Combine(_baseStoragePath, deliveryId.ToString());
    }

    private string GetFullPath(string storagePath)
    {
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            throw new InvalidOperationException("Attachment storage path cannot be empty.");
        }

        // Normalize both slash types to platform separator
        var normalized = storagePath.Replace('/', Path.DirectorySeparatorChar)
                                    .Replace('\\', Path.DirectorySeparatorChar);
        return Path.Combine(_baseStoragePath, normalized);
    }

    private static void ValidatePathSecurity(string fullPath, string expectedContainerPath)
    {
        // Normalize backslashes before resolving (backslash is not a separator on Linux)
        var normalized = fullPath.Replace('\\', Path.DirectorySeparatorChar);
        var resolvedPath = Path.GetFullPath(normalized);
        var resolvedContainer = Path.GetFullPath(expectedContainerPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var resolvedContainerWithSeparator = $"{resolvedContainer}{Path.DirectorySeparatorChar}";

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        // Require strict containment inside container (never equal to container itself)
        var isStrictlyWithin = resolvedPath.StartsWith(resolvedContainerWithSeparator, comparison) &&
                               resolvedPath.Length > resolvedContainerWithSeparator.Length;
        if (!isStrictlyWithin)
        {
            throw new InvalidOperationException($"Path traversal attempt detected: {fullPath}");
        }
    }

    private static string SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return "attachment";

        var sanitized = string.Join("_", fileName.Split(InvalidFileNameChars, StringSplitOptions.RemoveEmptyEntries)).Trim();

        // Reject dot-only / navigation names ("." or "..")
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or ".." || sanitized.All(c => c == '.'))
            sanitized = "attachment";

        // Limit length
        if (sanitized.Length > 200)
            sanitized = sanitized[..200];

        return sanitized;
    }
}
