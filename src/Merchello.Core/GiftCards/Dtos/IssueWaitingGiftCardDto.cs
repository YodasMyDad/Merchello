namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// Says which bought gift card to issue.
/// </summary>
public class IssueWaitingGiftCardDto
{
    public Guid LineItemId { get; set; }
    public int IssuanceIndex { get; set; }
}
