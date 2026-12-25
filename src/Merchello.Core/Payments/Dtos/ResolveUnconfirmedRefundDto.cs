using Merchello.Core.Returns.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// What staff decided about a refund that got no clear answer from the payment gateway.
/// </summary>
public class ResolveUnconfirmedRefundDto
{
    public UnconfirmedRefundAction Action { get; set; }
}
