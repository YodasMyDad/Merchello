namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Public storefront payload for creating a product review.
/// </summary>
public class CreateProductReviewDto
{
    public Guid ProductRootId { get; set; }

    public Guid? ProductId { get; set; }

    public string AuthorName { get; set; } = string.Empty;

    public string? AuthorEmail { get; set; }

    public string? ReviewerLocation { get; set; }

    public string? VariantSummary { get; set; }

    public int Rating { get; set; }

    public string? Title { get; set; }

    public string Body { get; set; } = string.Empty;

    public List<string>? PhotoTokens { get; set; }

    public string? InvitationToken { get; set; }

    /// <summary>
    /// Honeypot spam field — must remain empty on genuine human submissions.
    /// </summary>
    public string? Website { get; set; }
}
