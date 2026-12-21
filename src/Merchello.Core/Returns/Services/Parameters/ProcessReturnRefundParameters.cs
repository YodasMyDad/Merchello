using Merchello.Core.Returns.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Returns.Services.Parameters;

public class ProcessReturnRefundParameters
{
    public required Guid ReturnId { get; init; }
    public Guid? PaymentId { get; init; }
    public decimal? RestockingFee { get; init; }
    public decimal? OverrideRefundAmount { get; init; }
    public bool IsManualRefund { get; init; }
    public string? Reason { get; init; }
    public ReturnType? ReturnTypeOverride { get; init; }
    public Guid? GiftCardId { get; init; }
    public Guid? ExchangeInvoiceId { get; init; }
    public string? StaffNotes { get; init; }
    public IUser? AuthorizingUser { get; init; }
    public string? PerformedBy { get; init; }
}
