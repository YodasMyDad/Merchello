using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Services;

/// <summary>
/// Shared pricing- and jurisdiction-parity guards for basket-backed checkout invoices.
/// </summary>
internal static class CheckoutInvoicePricingParityHelper
{
    internal const string PricingMismatchMessage =
        "This invoice was priced for a different payment method or basket total. Please re-submit your payment selection.";

    internal const string AddressOrTotalsChangedMessage =
        "Your checkout address or basket totals have changed since this payment session was created. Please refresh and try again.";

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

    /// <summary>
    /// Defense-in-depth parity guard for ANY basket-backed checkout invoice (including invoices stamped
    /// with a payment provider/method). Rejects charging an invoice whose tax/shipping jurisdiction,
    /// billing email, or post-creation recalculated totals have drifted from the active basket/session.
    /// </summary>
    internal static string? ValidateBasketInvoiceJurisdictionAndTotalsParity(
        Invoice invoice,
        Basket? currentBasket,
        CheckoutSession? session = null)
    {
        if (currentBasket == null || invoice.BasketId != currentBasket.Id)
        {
            return null;
        }

        static bool SameIgnoreCase(string? a, string? b) =>
            string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        static Address? PickPopulated(Address? preferred, Address? fallback) =>
            !string.IsNullOrWhiteSpace(preferred?.CountryCode) || !string.IsNullOrWhiteSpace(preferred?.Email)
                ? preferred
                : fallback;

        var effectiveShipping = PickPopulated(session?.ShippingAddress, currentBasket.ShippingAddress);
        if (!string.IsNullOrWhiteSpace(effectiveShipping?.CountryCode))
        {
            if (!SameIgnoreCase(invoice.ShippingAddress?.CountryCode, effectiveShipping.CountryCode) ||
                (!string.IsNullOrWhiteSpace(effectiveShipping.CountyState?.RegionCode) &&
                 !SameIgnoreCase(invoice.ShippingAddress?.CountyState?.RegionCode, effectiveShipping.CountyState.RegionCode)) ||
                (!string.IsNullOrWhiteSpace(effectiveShipping.PostalCode) &&
                 !SameIgnoreCase(invoice.ShippingAddress?.PostalCode, effectiveShipping.PostalCode)))
            {
                return AddressOrTotalsChangedMessage;
            }
        }

        var effectiveBilling = PickPopulated(session?.BillingAddress, currentBasket.BillingAddress);
        if (effectiveBilling != null)
        {
            if (!string.IsNullOrWhiteSpace(effectiveBilling.Email) &&
                !SameIgnoreCase(invoice.BillingAddress?.Email, effectiveBilling.Email))
            {
                return AddressOrTotalsChangedMessage;
            }

            if (!string.IsNullOrWhiteSpace(effectiveBilling.CountryCode) &&
                !SameIgnoreCase(invoice.BillingAddress?.CountryCode, effectiveBilling.CountryCode))
            {
                return AddressOrTotalsChangedMessage;
            }

            if (!string.IsNullOrWhiteSpace(effectiveBilling.CountyState?.RegionCode) &&
                !SameIgnoreCase(invoice.BillingAddress?.CountyState?.RegionCode, effectiveBilling.CountyState.RegionCode))
            {
                return AddressOrTotalsChangedMessage;
            }
        }

        // If the basket was modified/recalculated after this invoice was created, require store-currency
        // tax and total parity (allowing small FX rounding tolerance) so stale invoices cannot be charged.
        var isDraftLocked = currentBasket.GetProtectedExtendedData().ContainsKey(Core.Constants.ExtendedDataKeys.DraftOrderId);
        if (!isDraftLocked &&
            currentBasket.DateUpdated > invoice.DateCreated &&
            currentBasket.LineItems.Count > 0 &&
            (currentBasket.SubTotal > 0m || currentBasket.Total > 0m))
        {
            var invoiceTaxInStore = invoice.TaxInStoreCurrency ?? invoice.Tax;
            var invoiceTotalInStore = invoice.TotalInStoreCurrency ?? invoice.Total;
            if (Math.Abs(invoiceTaxInStore - currentBasket.Tax) > 0.02m ||
                Math.Abs(invoiceTotalInStore - currentBasket.Total) > 0.02m)
            {
                return AddressOrTotalsChangedMessage;
            }
        }

        return null;
    }
}
