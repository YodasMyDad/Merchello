namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// Summary of an authenticated member's available reloadable Store Credit (<c>GiftCardType.StoreCredit</c>)
/// eligible for 1-click application at checkout in the active display currency. Never exposes raw codes.
/// </summary>
public class AvailableStoreCreditDto
{
    public decimal TotalBalance { get; set; }
    public string FormattedTotalBalance { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public int CardCount { get; set; }
    public decimal AppliedAmount { get; set; }
    public string FormattedAppliedAmount { get; set; } = string.Empty;
    public decimal RemainingAvailableBalance { get; set; }
    public string FormattedRemainingAvailableBalance { get; set; } = string.Empty;
    public bool IsApplied { get; set; }
    public bool CanApply { get; set; }
    public string? UnavailableReason { get; set; }
}
