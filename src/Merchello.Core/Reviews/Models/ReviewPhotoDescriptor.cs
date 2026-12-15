namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Descriptor for a verified photo attached to a product review.
/// </summary>
public class ReviewPhotoDescriptor
{
    public string Id { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string? StorageToken { get; set; }

    public Guid? MediaKey { get; set; }

    public string? FileName { get; set; }

    public string? ContentType { get; set; }

    public long? SizeBytes { get; set; }

    public string? AltText { get; set; }
}
