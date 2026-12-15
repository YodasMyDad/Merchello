namespace Merchello.Core.Reviews.Services.Parameters;

public class SubmitReviewParameters
{
    public Guid ProductRootId { get; init; }

    public Guid? ProductId { get; init; }

    public Guid? AuthenticatedCustomerId { get; init; }

    public string? AuthenticatedCustomerEmail { get; init; }

    public string AuthorName { get; init; } = string.Empty;

    public string? AuthorEmail { get; init; }

    public string? ReviewerLocation { get; init; }

    public string? VariantSummary { get; init; }

    public int Rating { get; init; }

    public string? Title { get; init; }

    public string Body { get; init; } = string.Empty;

    public IReadOnlyList<string>? PhotoTokens { get; init; }

    public string? InvitationToken { get; init; }

    public string? WebsiteHoneypot { get; init; }
}
