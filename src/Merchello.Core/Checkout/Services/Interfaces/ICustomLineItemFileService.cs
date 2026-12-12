using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Secure server-side storage for customer personalization file uploads (<see cref="Products.Models.OptionInputType.FileUpload"/>) (P5.3).
/// Enforces allowlisted extensions, strict byte limits, magic-byte MIME verification, and non-executable opaque storage outside wwwroot.
/// </summary>
public interface ICustomLineItemFileService
{
    Task<CustomFileUploadResult> SaveUploadAsync(
        Stream fileStream,
        string originalFileName,
        IReadOnlyList<string>? allowedExtensions = null,
        long? maxFileSizeBytes = null,
        CancellationToken ct = default);

    Task<(byte[] Content, string ContentType, string FileName)?> ReadUploadAsync(
        string opaqueToken,
        CancellationToken ct = default);

    /// <summary>
    /// Validates whether a string is a structurally valid opaque upload token.
    /// </summary>
    bool IsValidToken(string? opaqueToken) => false;

    /// <summary>
    /// Returns the stored byte size of an uploaded file token, or null if not found.
    /// </summary>
    Task<long?> GetUploadSizeBytesAsync(string opaqueToken, CancellationToken ct = default) =>
        Task.FromResult<long?>(null);

    /// <summary>
    /// Permanently deletes an uploaded file identified by its opaque token (used by GDPR erasure and orphan cleanup).
    /// </summary>
    Task<bool> DeleteUploadAsync(string opaqueToken, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Returns <see langword="true"/> if at least one uploaded file on disk is older than <paramref name="minAge"/>
    /// and is therefore a candidate for orphan cleanup. Allows background cleanup jobs to skip database scans
    /// completely when there are no eligible files on disk.
    /// </summary>
    Task<bool> HasCandidateOrphanFilesAsync(TimeSpan minAge, CancellationToken ct = default) =>
        Task.FromResult(true);

    /// <summary>
    /// Deletes unreferenced uploaded files older than <paramref name="minAge"/>.
    /// </summary>
    Task<int> CleanupOrphanedUploadsAsync(
        TimeSpan minAge,
        IReadOnlySet<string> referencedTokens,
        CancellationToken ct = default) =>
        Task.FromResult(0);
}
