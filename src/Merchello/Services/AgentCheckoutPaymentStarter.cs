using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;

namespace Merchello.Services;

/// <inheritdoc />
public class AgentCheckoutPaymentStarter(
    ICheckoutService checkoutService,
    IInvoiceService invoiceService,
    IProtocolSessionStore protocolSessionStore) : IAgentCheckoutPaymentStarter
{
    private const string TotalChangedMessage =
        "The total of this order has changed for you. You haven't been charged. Please check it, then pay again.";

    public async Task<StartCheckoutPaymentResultDto> StartAsync(CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (!AgentBasket.IsAgentBasket(basket) || checkoutService is not IAgentCheckoutBuyerService buyers)
        {
            return new StartCheckoutPaymentResultDto { Success = true };
        }

        // Claim first: the agent must not be charging the old total while it changes
        var (_, isRefused) = await PaymentClaims.ClaimForBuyerAsync(
            protocolSessionStore,
            invoiceService,
            basket!.Id,
            cancellationToken);
        if (isRefused)
        {
            return new StartCheckoutPaymentResultDto
            {
                ErrorMessage = LatePaymentHandler.PaymentInFlightMessage,
                ErrorMessageKey = "checkout.paymentInFlight"
            };
        }

        var change = await buyers.LinkBuyerAsync(basket.Id, cancellationToken);
        return new StartCheckoutPaymentResultDto { Success = true, IsTotalChanged = change.IsTotalChanged };
    }

    public async Task<StartCheckoutPaymentResultDto?> RefuseAsync(CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (!AgentBasket.IsAgentBasket(basket) ||
            checkoutService is not IAgentCheckoutBuyerService buyers ||
            await buyers.IsLinkedToBuyerAsync(basket!, cancellationToken))
        {
            return null;
        }

        var started = await StartAsync(cancellationToken);
        if (started.Success && !started.IsTotalChanged)
        {
            return null;
        }

        started.Success = false;
        started.ErrorMessage ??= TotalChangedMessage;
        return started;
    }
}
