namespace Merchello.Core.Returns.Models;

/// <summary>
/// How far the refund of a return has come.
/// </summary>
/// <param name="PlannedAmount">The whole refund, once some of it was sent. Otherwise null.</param>
/// <param name="RefundedAmount">What was refunded and recorded.</param>
/// <param name="HasUnconfirmedRefund">Whether a refund was sent without a clear answer.</param>
public sealed record ReturnRefundProgress(decimal? PlannedAmount, decimal RefundedAmount, bool HasUnconfirmedRefund);
