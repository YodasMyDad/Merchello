using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Helpers;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Reviews.Services;

public partial class ReviewPhotoService(
    IHostEnvironment hostEnvironment,
    ILogger<ReviewPhotoService> logger) : IReviewPhotoService
{
    private const int HardMaxSizeMb = 20;

    private static readonly Dictionary<string, string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^[a-f0-9]{32}\.(jpg|jpeg|png|webp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ValidTokenRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    private string StorageRoot => Path.GetFullPath(Path.Combine(hostEnvironment.ContentRootPath, "App_Data", "Merchello", "ReviewPhotos"));

    public async Task<CrudResult<ReviewPhotoUploadResultDto>> UploadPhotoAsync(
        UploadReviewPhotoParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReviewPhotoUploadResultDto>();

        if (parameters.Content == null)
        {
            result.AddErrorMessage("Photo file content is required.");
            return result;
        }

        var maxMb = Math.Clamp(parameters.MaxSizeMb, 1, HardMaxSizeMb);
        var maxBytes = (long)maxMb * 1024 * 1024;

        if (parameters.Length <= 0)
        {
            result.AddErrorMessage("Photo file is empty.");
            return result;
        }

        if (parameters.Length > maxBytes)
        {
            result.AddErrorMessage($"Photo exceeds the maximum allowed size of {maxMb} MB.");
            return result;
        }

        var ext = Path.GetExtension(parameters.FileName ?? string.Empty).ToLowerInvariant();
        if (!AllowedExtensions.TryGetValue(ext, out var expectedContentType))
        {
            result.AddErrorMessage("Only JPG, PNG, and WebP images are allowed.");
            return result;
        }

        var bytes = await ReadBoundedAsync(parameters.Content, maxBytes, cancellationToken);
        if (bytes == null)
        {
            result.AddErrorMessage($"Photo exceeds the maximum allowed size of {maxMb} MB.");
            return result;
        }

        if (bytes.Length == 0)
        {
            result.AddErrorMessage("Photo file is empty.");
            return result;
        }

        if (!MatchesImageMagicBytes(bytes, ext) || PhotoMetadata.Remove(bytes, ext) is not { } photo)
        {
            result.AddErrorMessage("Uploaded file content does not match a valid JPG, PNG, or WebP image.");
            return result;
        }

        var normalizedExt = ext == ".jpeg" ? ".jpg" : ext;
        var token = $"{Guid.NewGuid():N}{normalizedExt}";
        var root = StorageRoot;
        Directory.CreateDirectory(root);

        var filePath = ResolveSafePath(token);
        if (filePath == null)
        {
            result.AddErrorMessage("Invalid photo storage path.");
            return result;
        }

        await File.WriteAllBytesAsync(filePath, photo, cancellationToken);

        result.ResultObject = new ReviewPhotoUploadResultDto
        {
            Token = token,
            Url = GetPublicUrl(token),
            FileName = Path.GetFileName(parameters.FileName ?? token),
            ContentType = expectedContentType,
            SizeBytes = photo.LongLength
        };

        return result;
    }

    public async Task<(byte[] Content, string ContentType, string FileName)?> ReadPhotoAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var filePath = ResolveSafePath(token);
        if (filePath == null || !File.Exists(filePath))
        {
            return null;
        }

        var ext = Path.GetExtension(token).ToLowerInvariant();
        if (!AllowedExtensions.TryGetValue(ext, out var contentType))
        {
            return null;
        }

        var stored = await File.ReadAllBytesAsync(filePath, cancellationToken);
        if (PhotoMetadata.Remove(stored, ext) is not { } photo)
        {
            return null;
        }

        if (!stored.AsSpan().SequenceEqual(photo))
        {
            await ReplaceStoredPhotoAsync(filePath, photo);
        }

        return (photo, contentType, token);
    }

    /// <summary>
    /// Takes the hidden data out of a photo that an earlier version stored as it came. The photo keeps its date, by which
    /// photos without a review are cleaned up. One that was deleted in the meantime does not come back.
    /// </summary>
    private async Task ReplaceStoredPhotoAsync(string filePath, byte[] photo)
    {
        var temporaryPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, photo, CancellationToken.None);
            File.SetLastWriteTimeUtc(temporaryPath, File.GetLastWriteTimeUtc(filePath));
            File.Replace(temporaryPath, filePath, destinationBackupFileName: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is shown without the hidden data in any case, and tried again the next time.
            logger.LogDebug(ex, "The hidden data of review photo '{Token}' could not be removed from the stored file.", Path.GetFileName(filePath));
            TryDeleteFile(temporaryPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The clean-up of photos without a review removes it later.
        }
    }

    public bool IsValidToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) && ValidTokenRegex().IsMatch(token.Trim());

    public bool PhotoExists(string token)
    {
        var filePath = ResolveSafePath(token);
        return filePath != null && File.Exists(filePath);
    }

    public void DeletePhoto(string token)
    {
        try
        {
            var filePath = ResolveSafePath(token);
            if (filePath != null && File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete review photo '{Token}'.", token);
        }
    }

    public string GetPublicUrl(string token) =>
        $"/api/merchello/storefront/reviews/photos/{Uri.EscapeDataString(token.Trim())}";

    public List<ReviewPhotoDescriptor> ParsePhotosJson(string? photosJson)
    {
        if (string.IsNullOrWhiteSpace(photosJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ReviewPhotoDescriptor>>(photosJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public string? SerializePhotos(IReadOnlyList<ReviewPhotoDescriptor>? photos)
    {
        if (photos == null || photos.Count == 0)
        {
            return null;
        }

        return JsonSerializer.Serialize(photos, JsonOptions);
    }

    public Task<bool> HasCandidateOrphanPhotosAsync(TimeSpan minAge, CancellationToken ct = default)
    {
        var root = StorageRoot;
        if (!Directory.Exists(root))
        {
            return Task.FromResult(false);
        }

        var cutoffUtc = DateTime.UtcNow - minAge;
        foreach (var filePath in Directory.EnumerateFiles(root))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(filePath).LastWriteTimeUtc <= cutoffUtc)
                {
                    return Task.FromResult(true);
                }
            }
            catch (IOException)
            {
                // Ignore transient file access issues and continue scanning
            }
        }

        return Task.FromResult(false);
    }

    public Task<int> CleanupOrphanedPhotosAsync(
        TimeSpan minAge,
        IReadOnlySet<string> referencedTokens,
        CancellationToken ct = default)
    {
        var root = StorageRoot;
        if (!Directory.Exists(root))
        {
            return Task.FromResult(0);
        }

        var cutoffUtc = DateTime.UtcNow - minAge;
        var deleted = 0;
        foreach (var filePath in Directory.EnumerateFiles(root))
        {
            ct.ThrowIfCancellationRequested();
            var token = Path.GetFileName(filePath);
            if (referencedTokens.Contains(token))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.LastWriteTimeUtc <= cutoffUtc)
                {
                    info.Delete();
                    deleted++;
                }
            }
            catch (IOException ex)
            {
                logger.LogDebug(ex, "Skipping locked orphan review photo '{Token}'; will retry next cycle.", token);
            }
        }

        return Task.FromResult(deleted);
    }

    public static string SanitizePlainText(string? input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var stripped = HtmlTagRegex().Replace(input, string.Empty);
        var normalized = stripped.Replace("\r\n", "\n").Replace("\r", "\n").Trim();

        // Remove ASCII control characters except newline and tab
        var cleanedChars = normalized
            .Where(c => !char.IsControl(c) || c == '\n' || c == '\t')
            .ToArray();
        var cleaned = new string(cleanedChars).Trim();

        return cleaned.Length > maxLength ? cleaned[..maxLength].Trim() : cleaned;
    }

    private string? ResolveSafePath(string? token)
    {
        if (!IsValidToken(token))
        {
            return null;
        }

        var root = StorageRoot;
        var candidate = Path.GetFullPath(Path.Combine(root, token!.Trim()));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
            ? candidate
            : null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static bool MatchesImageMagicBytes(byte[] bytes, string ext)
    {
        if (bytes.Length < 12)
        {
            return false;
        }

        return ext switch
        {
            ".jpg" or ".jpeg" => bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            ".png" => bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                      && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
            ".webp" => bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                       && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
            _ => false
        };
    }
}
