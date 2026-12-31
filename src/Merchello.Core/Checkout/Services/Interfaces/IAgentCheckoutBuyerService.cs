using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Whose order the checkout of an agent becomes. Reading such a checkout changes nothing: a signed-in buyer is linked when
/// they start to pay in their browser, and is taken off again when the agent goes on with it.
/// </summary>
public interface IAgentCheckoutBuyerService
{
    /// <summary>
    /// Whether the basket already belongs to whoever is signed in now, or to nobody when no one is.
    /// </summary>
    Task<bool> IsLinkedToBuyerAsync(Basket basket, CancellationToken cancellationToken = default);

    /// <summary>
    /// Links whoever is signed in now, with their prices, tax and discounts. Does nothing for a shopper's own basket.
    /// </summary>
    Task<AgentCheckoutBuyerChange> LinkBuyerAsync(Guid basketId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the linked customer off, with their prices, tax and discounts. Does nothing once somebody pays the session: the
    /// basket in the answer then still has its customer.
    /// </summary>
    Task<AgentCheckoutBuyerChange> UnlinkBuyerAsync(Guid basketId, CancellationToken cancellationToken = default);
}
