namespace Merchello.Core.Reviews.Services.Interfaces;

/// <summary>
/// Looks after the photos of customers that a review import put in the media library. Photos that were uploaded in the shop
/// are files of <see cref="IReviewPhotoService"/>.
/// </summary>
public interface IImportedReviewPhotoService
{
    /// <summary>
    /// Takes the hidden data, such as where a photo was taken, out of the photos that versions before 2.17 imported. Does
    /// nothing once that has been done for all of them.
    /// </summary>
    /// <returns>How many photos were changed.</returns>
    Task<int> RemoveHiddenDataOnceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes these photos from the media library, unless another review still shows them.
    /// </summary>
    /// <returns>The photos that could not be deleted.</returns>
    Task<IReadOnlyCollection<Guid>> DeleteAsync(IReadOnlyCollection<Guid> mediaKeys, CancellationToken cancellationToken = default);
}
