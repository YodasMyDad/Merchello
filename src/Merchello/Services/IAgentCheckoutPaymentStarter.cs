using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

/// <summary>
/// The moment a buyer starts to pay the checkout of an agent in their browser. Until then the page only shows it.
/// </summary>
public interface IAgentCheckoutPaymentStarter
{
    /// <summary>
    /// Keeps the checkout for this buyer, so the agent cannot pay it too, and links them when they are signed in. Does
    /// nothing for a shopper's own basket.
    /// </summary>
    Task<StartCheckoutPaymentResultDto> StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Call it before the current basket is charged. When somebody is signed in who is not the customer of the agent's
    /// checkout yet, they become it here. Refuses when that changes what they must pay, or when the agent is paying.
    /// </summary>
    /// <returns>Null when the payment can continue.</returns>
    Task<StartCheckoutPaymentResultDto?> RefuseAsync(CancellationToken cancellationToken = default);
}
