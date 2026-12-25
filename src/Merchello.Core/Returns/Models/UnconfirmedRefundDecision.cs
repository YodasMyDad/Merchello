namespace Merchello.Core.Returns.Models;

/// <summary>
/// What staff decided about one unconfirmed refund of a return.
/// </summary>
/// <param name="Number">The number of the refund, as shown on the return.</param>
/// <param name="Action">What to do with it.</param>
public sealed record UnconfirmedRefundDecision(int Number, UnconfirmedRefundAction Action);
