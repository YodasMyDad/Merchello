namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Order line item snapshot stored on a review invitation for multi-item review submission.
/// </summary>
public class ReviewInvitationProductItem
{
    public Guid ProductRootId { get; set; }

    public Guid? ProductId { get; set; }

    public string ProductName { get; set; } = string.Empty;

    public string? VariantSummary { get; set; }

    public string? Sku { get; set; }

    public string? ProductUrl { get; set; }

    public string? ImageUrl { get; set; }

    public bool IsReviewed { get; set; }
}
