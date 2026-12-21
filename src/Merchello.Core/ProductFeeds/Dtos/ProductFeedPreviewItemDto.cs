namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedPreviewItemDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string FeedId { get; set; } = string.Empty;
}
