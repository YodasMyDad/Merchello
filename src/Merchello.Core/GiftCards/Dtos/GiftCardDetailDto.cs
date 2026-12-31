namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardDetailDto : GiftCardListItemDto
{
    public Guid? PurchasedByCustomerId { get; set; }
    public Guid? IssuedToCustomerId { get; set; }
    public string? PersonalMessage { get; set; }
    public Guid? SourceInvoiceId { get; set; }
    public Guid? SourceLineItemId { get; set; }

    /// <summary>
    /// The number printed on a physical card. Masked when it is the code itself.
    /// </summary>
    public string? PhysicalCardNumber { get; set; }

    public DateTime DateUpdated { get; set; }
    public string? GeneratedPin { get; set; }
    public List<GiftCardTransactionDto> Transactions { get; set; } = [];
}
