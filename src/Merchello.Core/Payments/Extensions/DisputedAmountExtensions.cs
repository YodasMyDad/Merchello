using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Payments.Extensions;

/// <summary>
/// What a disputed amount is worth. It can be a part of the payment, and a gateway can report it in the currency of the
/// payment, of its payout or of the store.
/// </summary>
public static class DisputedAmountExtensions
{
    /// <summary>
    /// The disputed amount in the currency of the invoice, not rounded.
    /// </summary>
    /// <returns><c>null</c> when nothing on the payment or invoice gives a rate for the currency.</returns>
    public static decimal? ConvertDisputedAmount(this Payment payment, decimal amount, string? currencyCode, Invoice? invoice)
    {
        var paymentCurrency = string.IsNullOrWhiteSpace(invoice?.CurrencyCode) ? payment.CurrencyCode : invoice.CurrencyCode;
        if (string.IsNullOrWhiteSpace(currencyCode) || IsSameCurrency(currencyCode, paymentCurrency))
        {
            return amount;
        }

        if (IsSameCurrency(currencyCode, payment.SettlementCurrencyCode) && payment.SettlementAmount is > 0m)
        {
            return payment.Amount * (amount / payment.SettlementAmount.Value);
        }

        return IsSameCurrency(currencyCode, invoice?.StoreCurrencyCode) && invoice?.PricingExchangeRate is > 0m
            ? amount / invoice.PricingExchangeRate.Value
            : null;
    }

    /// <summary>
    /// The disputed amount in the currency of the store, at the rate of the payment. It is the whole payment when no amount
    /// was reported, or one in a currency without a known rate.
    /// </summary>
    public static decimal GetDisputedAmountInStoreCurrency(
        this Payment payment,
        decimal? amount,
        string? currencyCode,
        Invoice? invoice,
        ICurrencyService currencyService)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice?.StoreCurrencyCode) ? payment.CurrencyCode : invoice.StoreCurrencyCode;
        if (amount.HasValue && IsSameCurrency(currencyCode, storeCurrency))
        {
            return currencyService.Round(amount.Value, storeCurrency);
        }

        var disputed = amount.HasValue ? payment.ConvertDisputedAmount(amount.Value, currencyCode, invoice) : null;
        return payment.AmountInStoreCurrency is not { } paid
            ? disputed ?? payment.Amount
            : disputed is { } part && payment.Amount != 0m
                ? currencyService.Round(paid * part / payment.Amount, storeCurrency)
                : paid;
    }

    private static bool IsSameCurrency(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
