using System.Text.RegularExpressions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Microsoft.Extensions.Hosting;

namespace Merchello.Core.Checkout.Services;

public partial class CustomLineItemFileService(
    IHostEnvironment hostEnvironment) : ICustomLineItemFileService
{
    private const long DefaultMaxBytes = 5 * 1024 * 1024; // 5 MB
    private const long HardMaxBytes = 25 * 1024 * 1024;   // 25 MB absolute ceiling

    private static readonly Dictionary<string, string> SafeExtensionToMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain"
    };

    [GeneratedRegex(@"^[a-f0-9]{32}\.(png|jpg|jpeg|webp|pdf|txt)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ValidTokenRegex();

    private string StorageRoot =>
        Path.Combine(hostEnvironment.ContentRootPath, "App_Data", "Merchello", "CustomUploads");

    public async Task<CustomFileUploadResult> SaveUploadAsync(
        Stream fileStream,
        string originalFileName,
        IReadOnlyList<string>? allowedExtensions = null,
        long? maxFileSizeBytes = null,
        CancellationToken ct = default)
    {
        if (fileStream == null || string.IsNullOrWhiteSpace(originalFileName))
        {
            return CustomFileUploadResult.Failed("File and filename are required.");
        }

        var safeName = Path.GetFileName(originalFileName.Trim());
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext) || !SafeExtensionToMime.TryGetValue(ext, out var expectedMime))
        {
            return CustomFileUploadResult.Failed($"File extension '{ext}' is not permitted.");
        }

        if (allowedExtensions is { Count: > 0 })
        {
            var normalizedAllow = allowedExtensions
                .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!normalizedAllow.Contains(ext))
            {
                return CustomFileUploadResult.Failed($"File extension '{ext}' is not allowed for this product option.");
            }
        }

        var limit = Math.Min(maxFileSizeBytes is > 0 ? maxFileSizeBytes.Value : DefaultMaxBytes, HardMaxBytes);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long totalRead = 0;
        int read;
        while ((read = await fileStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            totalRead += read;
            if (totalRead > limit)
            {
                return CustomFileUploadResult.Failed($"File exceeds maximum allowed size of {limit} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        if (totalRead == 0)
        {
            return CustomFileUploadResult.Failed("Uploaded file is empty.");
        }

        var bytes = ms.ToArray();
        if (!MatchesMagicBytes(ext, bytes))
        {
            return CustomFileUploadResult.Failed($"File contents do not match the declared '{ext}' file format.");
        }

        Directory.CreateDirectory(StorageRoot);
        var opaqueToken = $"{Guid.NewGuid():N}{ext}";
        var fullPath = Path.Combine(StorageRoot, opaqueToken);
        await File.WriteAllBytesAsync(fullPath, bytes, ct);

        return CustomFileUploadResult.Succeeded(opaqueToken, safeName, expectedMime, totalRead);
    }

    public bool IsValidToken(string? opaqueToken) =>
        !string.IsNullOrWhiteSpace(opaqueToken) && ValidTokenRegex().IsMatch(opaqueToken.Trim());

    public async Task<(byte[] Content, string ContentType, string FileName)?> ReadUploadAsync(
        string opaqueToken,
        CancellationToken ct = default)
    {
        var normalizedPath = TryResolveExistingPath(opaqueToken);
        if (normalizedPath == null)
        {
            return null;
        }

        var ext = Path.GetExtension(opaqueToken).ToLowerInvariant();
        var mime = SafeExtensionToMime.GetValueOrDefault(ext, "application/octet-stream");
        var bytes = await File.ReadAllBytesAsync(normalizedPath, ct);
        return (bytes, mime, opaqueToken.Trim());
    }

    public Task<long?> GetUploadSizeBytesAsync(string opaqueToken, CancellationToken ct = default)
    {
        var normalizedPath = TryResolveExistingPath(opaqueToken);
        if (normalizedPath == null)
        {
            return Task.FromResult<long?>(null);
        }

        return Task.FromResult<long?>(new FileInfo(normalizedPath).Length);
    }

    public Task<bool> DeleteUploadAsync(string opaqueToken, CancellationToken ct = default)
    {
        var normalizedPath = TryResolveExistingPath(opaqueToken);
        if (normalizedPath == null)
        {
            return Task.FromResult(false);
        }

        try
        {
            File.Delete(normalizedPath);
            return Task.FromResult(true);
        }
        catch (IOException)
        {
            return Task.FromResult(false);
        }
    }

    public Task<int> CleanupOrphanedUploadsAsync(
        TimeSpan minAge,
        IReadOnlySet<string> referencedTokens,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(StorageRoot))
        {
            return Task.FromResult(0);
        }

        var cutoffUtc = DateTime.UtcNow - minAge;
        var deleted = 0;
        foreach (var filePath in Directory.EnumerateFiles(StorageRoot))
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
            catch (IOException)
            {
                // Ignore transient file lock; next sweep will retry
            }
        }

        return Task.FromResult(deleted);
    }

    public Task<bool> HasCandidateOrphanFilesAsync(TimeSpan minAge, CancellationToken ct = default)
    {
        if (!Directory.Exists(StorageRoot))
        {
            return Task.FromResult(false);
        }

        var cutoffUtc = DateTime.UtcNow - minAge;
        foreach (var filePath in Directory.EnumerateFiles(StorageRoot))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(filePath).LastWriteTimeUtc < cutoffUtc)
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

    private string? TryResolveExistingPath(string? opaqueToken)
    {
        if (!IsValidToken(opaqueToken))
        {
            return null;
        }

        var token = opaqueToken!.Trim();
        var normalizedRoot = Path.GetFullPath(StorageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var normalizedPath = Path.GetFullPath(Path.Combine(StorageRoot, token));
        if (!normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(normalizedPath))
        {
            return null;
        }

        return normalizedPath;
    }

    private static bool MatchesMagicBytes(string ext, byte[] bytes)
    {
        return ext switch
        {
            ".png" => bytes.Length >= 8 &&
                      bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                      bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
            ".jpg" or ".jpeg" => bytes.Length >= 3 &&
                                 bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            ".webp" => bytes.Length >= 12 &&
                       bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
                       bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
            ".pdf" => bytes.Length >= 5 &&
                      bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F' && bytes[4] == (byte)'-',
            ".txt" => !bytes.Contains((byte)0x00), // Reject binary payloads masquerading as .txt
            _ => false
        };
    }
}
