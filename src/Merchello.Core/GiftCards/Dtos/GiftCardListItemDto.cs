using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardListItemDto
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string MaskedCode { get; set; } = string.Empty;
    public GiftCardType CardType { get; set; }
    public decimal InitialBalance { get; set; }
    public decimal CurrentBalance { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public GiftCardStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public bool IsReloadable { get; set; }
    public bool HasPin { get; set; }
    public string? RecipientEmail { get; set; }
    public string? RecipientName { get; set; }
    public string? BatchNumber { get; set; }
    public DateTime? ActivationDate { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public DateTime DateCreated { get; set; }
}
