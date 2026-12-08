using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class FulfilmentSubmittedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid OrderId { get; init; }
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public string ProviderKey { get; init; } = string.Empty;
    public string? ProviderName { get; init; }
    public string? ProviderReference { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public DateTime SubmittedAtUtc { get; init; }
}
