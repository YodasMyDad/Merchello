namespace Merchello.Core.Payments.Providers.WorldPay.Models;

/// <summary>
/// Where WorldPay changes a payment.
/// </summary>
/// <param name="LinkData">The value that stands for the payment in WorldPay's addresses, not encoded.</param>
/// <param name="IsCardPayments">Whether it belongs to the Card Payments API instead of the Payments API.</param>
internal sealed record WorldPayPaymentAddress(string LinkData, bool IsCardPayments);
