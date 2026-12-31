using Merchello.Core.Returns.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// What staff decided about a refund that got no clear answer from the payment gateway.
/// </summary>
public class ResolveUnconfirmedRefundParameters
{
    public required Guid PaymentId { get; init; }

    /// <summary>
    /// The refund, as named by the refund preview.
    /// </summary>
    public required Guid RefundId { get; init; }

    public required UnconfirmedRefundAction Action { get; init; }

    /// <summary>
    /// The user whose refund limit applies, when the refund is sent again or recorded.
    /// </summary>
    public IUser? AuthorizingUser { get; init; }
}
