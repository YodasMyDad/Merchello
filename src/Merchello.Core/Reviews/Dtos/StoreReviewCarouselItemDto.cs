namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Single review card shown in the store-wide reviews carousel widget.
/// </summary>
public class StoreReviewCarouselItemDto
{
    public Guid Id { get; set; }

    public Guid ProductRootId { get; set; }

    public string ProductName { get; set; } = string.Empty;

    public string? ProductUrl { get; set; }

    public string? ProductImageUrl { get; set; }

    public string AuthorName { get; set; } = string.Empty;

    public string? ReviewerLocation { get; set; }

    public int Rating { get; set; }

    public string? Title { get; set; }

    public string Body { get; set; } = string.Empty;

    public bool IsVerifiedBuyer { get; set; }

    public List<ReviewPhotoDto> Photos { get; set; } = [];

    public DateTime DateReviewedUtc { get; set; }
}
