using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// Searches gift cards. It is sent in the body, because the search can be a whole code and URLs end up in logs.
/// </summary>
public class GiftCardQueryDto
{
    public GiftCardStatus? Status { get; set; }
    public GiftCardType? CardType { get; set; }
    public string? Search { get; set; }
    public string? BatchNumber { get; set; }
    public Guid? CustomerId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}
