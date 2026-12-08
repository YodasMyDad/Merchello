namespace Merchello.Core.DraftOrders.Dtos;

public class ConvertDraftOrderDto
{
    public bool MarkAsPaid { get; set; }
    public string? PaymentProviderAlias { get; set; }
}
