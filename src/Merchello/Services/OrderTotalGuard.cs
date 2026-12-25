using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Models;

namespace Merchello.Services;

/// <summary>
/// Never charges another total than the page showed. The order can cost more or less than the basket did, for example when
/// the shop raised its delivery price or an exchange rate moved while the page was open. The payment is then refused with
/// the total of the order, before a gateway hears of it, and paying again with that total goes through.
/// </summary>
/// <remarks>
/// A page that does not send its total, such as a custom checkout from before this existed, is not checked. Quotes have
/// <see cref="QuoteTotalGuard"/>, and express wallets, which show a total of their own, <see cref="WalletTotalGuard"/>.
/// </remarks>
internal static class OrderTotalGuard
{
    /// <summary>
    /// Compares the order with the page.
    /// </summary>
    /// <param name="invoice">The order that is about to be paid.</param>
    /// <param name="basket">The basket it was made from.</param>
    /// <param name="totalShown">The order total on the page, before gift cards, or null when the page did not send it.</param>
    /// <param name="currencyShown">The currency of <paramref name="totalShown"/>.</param>
    /// <param name="currencyService">Formats the total.</param>
    /// <returns>The new total as text when the shopper must see it first, or null.</returns>
    internal static string? GetNewTotal(
        Invoice invoice,
        Basket basket,
        decimal? totalShown,
        string? currencyShown,
        ICurrencyService? currencyService)
    {
        if (totalShown is not { } shown || QuotedBasket.IsQuote(basket))
        {
            return null;
        }

        var isSameCurrency = string.IsNullOrWhiteSpace(currencyShown) ||
                             string.Equals(currencyShown.Trim(), invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase);
        return isSameCurrency && shown == invoice.Total
            ? null
            : currencyService?.FormatWithSymbol(
                invoice.Total, invoice.CurrencySymbol ?? string.Empty, currencyService.GetDecimalPlaces(invoice.CurrencyCode)) ?? $"{invoice.Total:0.00}";
    }

    /// <summary>
    /// After a refusal, brings the basket up to date, so the page also shows what changed, such as the delivery price. Call
    /// this without holding a lock on the basket.
    /// </summary>
    internal static async Task RefreshBasketAsync(
        CheckoutApiResult result,
        ICheckoutService checkoutService,
        ICheckoutSessionService? checkoutSessionService,
        CancellationToken cancellationToken)
    {
        var isRefused = result.Payload is
            PaymentSessionResultDto { OrderTotal: not null } or
            ProcessPaymentResultDto { OrderTotal: not null } or
            CreateWidgetOrderResultDto { OrderTotal: not null };
        if (!isRefused ||
            checkoutSessionService == null ||
            await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) is not { } basket)
        {
            return;
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        if (session.SelectedShippingOptions.Count > 0 && !string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase))
        {
            await checkoutService.SaveShippingSelectionsAsync(
                new SaveShippingSelectionsParameters
                {
                    Basket = basket,
                    Session = session,
                    Selections = new Dictionary<Guid, string>(session.SelectedShippingOptions)
                },
                cancellationToken);
            return;
        }

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = session.ShippingAddress.CountryCode ?? basket.ShippingAddress.CountryCode,
                RegionCode = session.ShippingAddress.CountyState?.RegionCode ?? basket.ShippingAddress.CountyState?.RegionCode
            },
            cancellationToken);
        basket.DateUpdated = DateTime.UtcNow;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
    }
}
