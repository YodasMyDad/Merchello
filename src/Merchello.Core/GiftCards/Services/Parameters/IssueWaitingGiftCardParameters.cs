namespace Merchello.Core.GiftCards.Services.Parameters;

/// <summary>
/// Says which bought gift card staff want to issue.
/// </summary>
public class IssueWaitingGiftCardParameters
{
    public required Guid InvoiceId { get; init; }
    public required Guid LineItemId { get; init; }
    public required int IssuanceIndex { get; init; }

    /// <summary>Who issues it.</summary>
    public required string PerformedBy { get; init; }
}
