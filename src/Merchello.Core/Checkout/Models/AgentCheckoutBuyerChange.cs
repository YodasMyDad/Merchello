namespace Merchello.Core.Checkout.Models;

/// <summary>
/// What became of an agent's basket when its customer was set.
/// </summary>
/// <param name="Basket">The basket as it is now, or null when it does not exist.</param>
/// <param name="IsChanged">Whether it got another customer.</param>
/// <param name="IsTotalChanged">Whether the buyer has to pay another amount now.</param>
public sealed record AgentCheckoutBuyerChange(Basket? Basket, bool IsChanged, bool IsTotalChanged);
