using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Services;

/// <summary>
/// Never charges the buyer of a quote another total than checkout showed them. The total can change without them: a
/// second browser has the same quote open, a tax rate changed in the shop, or the page was open during an upgrade. When
/// nobody knows what the buyer saw, for example because their session ended, they are told the total first.
/// </summary>
internal static class QuoteTotalGuard
{
    internal const string MessageKey = "checkout.totalChangedPayAgain";

    /// <summary>
    /// Compares what the buyer is about to pay with the last total this browser was shown.
    /// </summary>
    /// <param name="basket">The basket, calculated for this payment.</param>
    /// <param name="session">The checkout session of this browser.</param>
    /// <param name="checkoutSessionService">Remembers the total that a refusal names.</param>
    /// <param name="currencyService">Formats the total.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="isWallet">
    /// An express wallet shows a total of its own, for the address in the wallet. It can also show the total of the page,
    /// with the fee of the payment method picked there, so it may cost less.
    /// </param>
    /// <param name="totalOnPage">
    /// The total on the page, when the page sends it. Only then is it certain what the buyer saw: another tab of the same
    /// browser can show a newer total.
    /// </param>
    /// <returns>The reason to refuse, which names the new total so that paying again agrees to it, or null.</returns>
    internal static async Task<string?> GetChangeAsync(
        Basket basket,
        CheckoutSession? session,
        ICheckoutSessionService? checkoutSessionService,
        ICurrencyService? currencyService,
        CancellationToken cancellationToken,
        bool isWallet = false,
        decimal? totalOnPage = null)
    {
        if (QuotedBasket.GetTerms(basket) is not { Payable: { } payable } quote || checkoutSessionService == null)
        {
            return null;
        }

        // A page of version 2.14.2 can have sent a step since, which saved the new total, but it still shows the old one
        var isPageKnown = session?.IsQuotePageShown == true || quote.TotalBeforeUpgrade is not { } before || before == payable.Total;
        var isShownByWallet = isWallet &&
                              payable.Total <= session?.QuoteTotalInWallet &&
                              session.QuoteWalletDestination == GetDestination(payable) &&
                              ArrivedAfter(session.QuoteWalletReadFromUtc);
        var isShownByPage = !isWallet && totalOnPage is { } sent
            ? payable.Total == sent
            : isPageKnown &&
              (isWallet ? payable.Total <= session?.QuoteTotalShown : payable.Total == session?.QuoteTotalShown) &&
              ArrivedAfter(session.QuoteTotalReadFromUtc);
        if (isShownByWallet || isShownByPage)
        {
            return null;
        }

        await checkoutSessionService.SaveQuoteTotalRefusedAsync(
            basket.Id, payable.Total, isWallet ? GetDestination(payable) : null, cancellationToken);
        return CreateMessage(FormatTotal(basket, currencyService));

        // The second request of a double click was on its way before the buyer could read the refusal of the first
        bool ArrivedAfter(DateTime? readFromUtc) =>
            readFromUtc == null || checkoutSessionService.PaymentArrivedAtUtc is not { } arrived || arrived >= readFromUtc;
    }

    internal static string CreateMessage(string? formattedTotal) =>
        $"Your order total is now {formattedTotal}. You haven't been charged. Please check it, then press Pay again.";

    /// <summary>
    /// Remembers the total that this browser's express wallet gets.
    /// </summary>
    /// <param name="basket">The basket, calculated for the address in the wallet.</param>
    /// <param name="basketId">The basket of the session. A wallet gets the amounts of a copy.</param>
    /// <param name="checkoutSessionService">Remembers it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static Task SaveInWalletAsync(
        Basket basket,
        Guid basketId,
        ICheckoutSessionService checkoutSessionService,
        CancellationToken cancellationToken) =>
        QuotedBasket.GetTerms(basket)?.Payable is { } payable
            ? checkoutSessionService.SaveQuoteTotalInWalletAsync(basketId, payable.Total, GetDestination(payable), cancellationToken)
            : Task.CompletedTask;

    internal static string? FormatTotal(Basket basket, ICurrencyService? currencyService) =>
        QuotedBasket.GetTerms(basket) is { Payable: { } payable } quote
            ? currencyService?.FormatWithSymbol(
                payable.Total, basket.CurrencySymbol ?? string.Empty, currencyService.GetDecimalPlaces(quote.CurrencyCode)) ?? $"{payable.Total:0.00}"
            : null;

    private static string GetDestination(QuoteAmounts payable) =>
        $"{payable.CountryCode}|{payable.RegionCode}".ToUpperInvariant();
}
