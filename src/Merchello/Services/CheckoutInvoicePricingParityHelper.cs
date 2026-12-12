using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Services;

/// <summary>
/// Shared pricing-parity guard for basket invoices that carry no record of the checkout payment provider/method
/// they were priced for (legacy invoices, or a stamp that failed to persist). Such an invoice may only be paid
/// when its payment fee and discount match the current basket as priced for the submitted payment method.
/// </summary>
internal static class CheckoutInvoicePricingParityHelper
{
    internal const string PricingMismatchMessage =
        "This invoice was priced for a different payment method or basket total. Please re-submit your payment selection.";

    /// <summary>
    /// True when the invoice belongs to <paramref name="basket"/> and has no recorded checkout payment provider.
    /// </summary>
    internal static bool IsUnstampedBasketInvoice(Invoice invoice, Basket? basket) =>
        basket != null &&
        invoice.BasketId == basket.Id &&
        invoice.ExtendedData?.ContainsKey(Core.Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias) != true;

    /// <summary>
    /// Compares an unstamped basket invoice with the basket already priced for the submitted payment method.
    /// Returns an error message on a payment fee or discount mismatch, otherwise <c>null</c>.
    /// </summary>
    internal static string? ValidateUnstampedInvoicePricing(Invoice invoice, Basket pricedBasket)
    {
        if (!IsUnstampedBasketInvoice(invoice, pricedBasket))
        {
            return null;
        }

        var invoiceFeeInStore = invoice.PaymentFeeInStoreCurrency ?? 0m;
        var basketFeeInStore = pricedBasket.PaymentFee ?? 0m;
        var invoiceDiscountInStore = invoice.DiscountInStoreCurrency ?? 0m;
        return Math.Abs(invoiceFeeInStore - basketFeeInStore) > 0.01m ||
               Math.Abs(invoiceDiscountInStore - pricedBasket.Discount) > 0.02m
            ? PricingMismatchMessage
            : null;
    }
}
