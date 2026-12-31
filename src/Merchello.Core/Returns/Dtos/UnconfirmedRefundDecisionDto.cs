using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// What staff decided about a refund of the return that got no clear answer from the gateway.
/// </summary>
public class UnconfirmedRefundDecisionDto
{
    public int Number { get; set; }
    public UnconfirmedRefundAction Action { get; set; }
}
