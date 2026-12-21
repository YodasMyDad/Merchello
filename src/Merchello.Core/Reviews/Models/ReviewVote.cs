using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Reviews.Models;

/// <summary>
/// Helpful/unhelpful vote cast on a product review, keyed by salted SHA-256 voter hash (no raw IP PII).
/// </summary>
public class ReviewVote
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ReviewId { get; set; }

    public ProductReview? Review { get; set; }

    public string VoterHash { get; set; } = string.Empty;

    public bool IsHelpful { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
