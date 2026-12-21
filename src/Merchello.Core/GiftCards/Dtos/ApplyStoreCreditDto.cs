namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// Optional request body for 1-click Store Credit application at checkout.
/// Leave <see cref="Amount"/> null to apply the maximum available balance up to remaining order due.
/// </summary>
public class ApplyStoreCreditDto
{
    public decimal? Amount { get; set; }
}
