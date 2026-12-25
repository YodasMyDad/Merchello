using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardListItemDto
{
    public Guid Id { get; set; }

    /// <summary>
    /// The full code. Only present in the answer to the request that issued the card. Afterwards it takes the permission
    /// <c>Merchello.GiftCards.ViewCodes</c> and the <c>reveal-code</c> endpoint.
    /// </summary>
    public string? Code { get; set; }

    /// <summary>
    /// The code as staff may see it, such as <c>GC-****-1234</c>. A short code is hidden completely.
    /// </summary>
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
