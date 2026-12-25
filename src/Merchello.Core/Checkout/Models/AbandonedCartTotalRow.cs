namespace Merchello.Core.Checkout.Models;

/// <summary>
/// One row between the items and the total of a recovery email, such as the shipping.
/// </summary>
public sealed record AbandonedCartTotalRow(string Label, string FormattedAmount);
