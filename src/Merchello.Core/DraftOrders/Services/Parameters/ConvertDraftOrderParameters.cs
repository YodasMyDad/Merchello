namespace Merchello.Core.DraftOrders.Services.Parameters;

public class ConvertDraftOrderParameters
{
    public Guid DraftOrderId { get; set; }
    public bool MarkAsPaid { get; set; }
    public string? PaymentProviderAlias { get; set; }
    public string? PerformedBy { get; set; }
}
