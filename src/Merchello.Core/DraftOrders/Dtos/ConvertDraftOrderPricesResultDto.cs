namespace Merchello.Core.DraftOrders.Dtos;

/// <summary>
/// Prices in the currency of a draft order, in the order they were sent.
/// </summary>
public class ConvertDraftOrderPricesResultDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public List<decimal> Prices { get; set; } = [];
}
