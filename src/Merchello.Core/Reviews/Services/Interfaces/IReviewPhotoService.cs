using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Reviews.Services.Interfaces;

/// <summary>
/// Handles secure storage, magic-byte validation, retrieval, and cleanup of customer review photos.
/// </summary>
public interface IReviewPhotoService
{
    Task<CrudResult<ReviewPhotoUploadResultDto>> UploadPhotoAsync(
        UploadReviewPhotoParameters parameters,
        CancellationToken cancellationToken = default);

    Task<(byte[] Content, string ContentType, string FileName)?> ReadPhotoAsync(
        string token,
        CancellationToken cancellationToken = default);

    bool IsValidToken(string? token);

    bool PhotoExists(string token);

    void DeletePhoto(string token);

    string GetPublicUrl(string token);

    List<ReviewPhotoDescriptor> ParsePhotosJson(string? photosJson);

    string? SerializePhotos(IReadOnlyList<ReviewPhotoDescriptor>? photos);

    /// <summary>
    /// Fast-path check for whether any uploaded review photo files on disk exceed <paramref name="minAge"/>.
    /// </summary>
    Task<bool> HasCandidateOrphanPhotosAsync(TimeSpan minAge, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Deletes uploaded review photo files older than <paramref name="minAge"/> that are not present in <paramref name="referencedTokens"/>.
    /// </summary>
    Task<int> CleanupOrphanedPhotosAsync(
        TimeSpan minAge,
        IReadOnlySet<string> referencedTokens,
        CancellationToken ct = default) =>
        Task.FromResult(0);
}
