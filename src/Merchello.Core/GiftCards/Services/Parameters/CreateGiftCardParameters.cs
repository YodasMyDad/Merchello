using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

public class CreateGiftCardParameters
{
    /// <summary>
    /// Optional ID for the new card. If a card with this ID exists, it is returned with a warning and nothing is issued,
    /// so a caller that has to try again cannot issue a second one.
    /// </summary>
    public Guid? RequestedId { get; init; }

    public decimal InitialBalance { get; set; }
    public string? CurrencyCode { get; set; }
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public bool IsReloadable { get; set; }
    public bool ActivateImmediately { get; set; } = true;
    public bool GeneratePin { get; set; }
    public string? CustomCode { get; set; }
    public string? CodePrefix { get; set; } = "GC-";
    public string? Pin { get; set; }
    public Guid? PurchasedByCustomerId { get; set; }
    public Guid? IssuedToCustomerId { get; set; }
    public string? RecipientEmail { get; set; }
    public string? RecipientName { get; set; }
    public string? PersonalMessage { get; set; }
    public Guid? SourceInvoiceId { get; set; }
    public Guid? SourceLineItemId { get; set; }
    public int? IssuanceIndex { get; set; }
    public Guid? ReturnId { get; set; }
    public DateTime? ActivationDate { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public string? PhysicalCardNumber { get; set; }
    public string? BatchNumber { get; set; }
    public string? PerformedBy { get; set; }
    public Dictionary<string, object>? ExtendedData { get; set; }

    /// <summary>
    /// For a card bought on <see cref="SourceInvoiceId"/>: asked in the write scope, with the invoice locked, right
    /// before the card is saved. The answer false issues nothing. The result then has a warning and no card.
    /// </summary>
    internal Func<MerchelloDbContext, CancellationToken, Task<bool>>? IsStillWanted { get; init; }
}
