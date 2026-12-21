using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Display-safe summary of a gift card or store credit associated with a customer (masked code only, never PIN).
/// </summary>
public class CustomerGiftCardItemDto
{
    public Guid Id { get; set; }
    public string MaskedCode { get; set; } = string.Empty;
    public GiftCardType CardType { get; set; }
    public string CardTypeLabel { get; set; } = string.Empty;
    public decimal InitialBalance { get; set; }
    public decimal CurrentBalance { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public GiftCardStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public bool IsReloadable { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public DateTime DateCreated { get; set; }
    public string Relationship { get; set; } = string.Empty;
}
