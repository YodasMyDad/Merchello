using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Authorization.Services.Parameters;

/// <summary>
/// Parameters for evaluating a refund request against a backoffice user's effective refund cap.
/// </summary>
public class AuthorizeRefundParameters
{
    public required IUser User { get; set; }

    public required Guid PaymentId { get; set; }

    /// <summary>
    /// Optional explicit refund amount in the payment's presentment currency.
    /// When <see langword="null"/>, defaults to the payment's full remaining refundable balance.
    /// </summary>
    public decimal? RequestedAmount { get; set; }

    /// <summary>
    /// The refund that is asked for, by its idempotency key. When it was sent before without a clear answer, it is not
    /// counted twice.
    /// </summary>
    internal string? ExceptRefundKey { get; init; }
}
