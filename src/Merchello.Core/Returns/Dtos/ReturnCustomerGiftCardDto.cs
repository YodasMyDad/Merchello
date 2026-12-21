using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// Summary of an existing reloadable customer gift card / store credit account available as a return settlement target.
/// </summary>
public class ReturnCustomerGiftCardDto
{
    public Guid Id { get; set; }
    public string MaskedCode { get; set; } = string.Empty;
    public decimal CurrentBalance { get; set; }
    public string FormattedBalance { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public GiftCardStatus Status { get; set; }
    public GiftCardType CardType { get; set; }
    public bool IsReloadable { get; set; }
}
