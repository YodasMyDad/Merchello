namespace Merchello.Automate.Actions.Orders;

public sealed class CreateDraftOrderPaymentLinkActionOutput
{
    public Guid DraftOrderId { get; init; }
    public string DraftNumber { get; init; } = string.Empty;
    public string PaymentLinkUrl { get; init; } = string.Empty;
    public DateTime? ExpiresAtUtc { get; init; }
}
