using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Services;
using Microsoft.Extensions.Logging;

namespace Merchello.Services;

/// <summary>
/// A wallet took money for an order that could not be made, and it cannot be given back. Staff must be able to see that, and
/// the shopper must not be asked to pay again.
/// </summary>
public partial class CheckoutExpressPaymentService
{
    // The service lives for one request, and a request makes one payment
    private bool _keepsMoney;

    /// <summary>
    /// Replaces "please try again" when the shopper may have paid already.
    /// </summary>
    private CheckoutApiResult WarnWhenMoneyIsKept(CheckoutApiResult result) =>
        _keepsMoney && result.Payload is ExpressCheckoutResponseDto { Success: false, ErrorCode: not "PAYMENT_UNCONFIRMED" } answer
            ? UnconfirmedPaymentResults.CreateExpress(answer.InvoiceId)
            : result;

    /// <summary>
    /// Makes the order wait and leaves a note for staff. Without an order, one is made from the basket for it.
    /// </summary>
    private async Task KeepForStaffAsync(string providerAlias, string transactionId, Guid? basketId, Guid? invoiceId)
    {
        _keepsMoney = true;
        try
        {
            if (invoiceId is null && basketId is { } id)
            {
                invoiceId = (await invoiceService.GetUnpaidInvoiceForBasketAsync(id, CancellationToken.None))?.Id ??
                            await CreateOrderForStaffAsync(id);
            }

            if (invoiceId is { } orderId && (paymentService as PaymentService)?.Attempts is { } attempts)
            {
                await attempts.SettleUnfinishedAsync(orderId, providerAlias, transactionId, isGivenBack: false);
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not leave a note about {ProviderAlias} payment {TransactionId}.", providerAlias, transactionId);
        }

        logger.LogError(
            "CRITICAL: {ProviderAlias} took payment {TransactionId} for basket {BasketId}, and there is no order to note it on. Give the money back in {ProviderAlias}.",
            providerAlias,
            transactionId,
            basketId,
            providerAlias);
    }

    private async Task EndGivenBackAsync(string providerAlias, string transactionId, Guid? invoiceId)
    {
        if (invoiceId is { } id && (paymentService as PaymentService)?.Attempts is { } attempts)
        {
            await attempts.SettleUnfinishedAsync(id, providerAlias, transactionId, isGivenBack: true);
        }
    }

    private async Task<Guid?> CreateOrderForStaffAsync(Guid basketId)
    {
        var basket = await checkoutService.GetBasketByIdAsync(new() { BasketId = basketId }, CancellationToken.None);
        if (basket == null)
        {
            return null;
        }

        var session = await checkoutSessionService.GetSessionAsync(basketId, CancellationToken.None);
        if (!string.IsNullOrWhiteSpace(session.ShippingAddress.CountryCode))
        {
            // An order is refused while the basket is priced for another country. This one only has to show the money to staff.
            basket.ShippingAddress = session.ShippingAddress;
        }

        return (await invoiceService.CreateOrderFromBasketAsync(basket, session, source: null, CancellationToken.None, suppressNotifications: true))
            .ResultObject?.Id;
    }
}
