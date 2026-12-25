using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;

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

        return BasketInvoiceAmountComparer.FeeAndDiscountMatch(pricedBasket, invoice) ? null : PricingMismatchMessage;
    }

    /// <summary>
    /// The unpaid invoice of the basket, unless it is not what this browser is about to pay. Another browser that has the
    /// same basket or quote open can have made it, for its own address.
    /// </summary>
    internal static Invoice? ForThisBuyer(Invoice? invoice, Basket basket, CheckoutSession session)
    {
        if (invoice == null)
        {
            return null;
        }

        var isForThisBuyer = QuotedBasket.IsQuote(basket)
            ? ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket, session) == null &&
              QuoteBuyer.AreSame(invoice.BillingAddress, session.BillingAddress) &&
              QuoteBuyer.AreSame(invoice.ShippingAddress, session.ShippingAddress)
            : IsEntered(session.BillingAddress, invoice.BillingAddress) &&
              (IsEntered(session.ShippingAddress, invoice.ShippingAddress) || IsPickupAtSameLocation(invoice, session));
        return isForThisBuyer ? invoice : null;

        // An expired session has no address, and a digital order needs no delivery address
        static bool IsEntered(Address entered, Address used) => !QuoteBuyer.HasContent(entered) || QuoteBuyer.AreSame(entered, used);
    }

    /// <summary>
    /// The delivery address of a pickup order is the shop's, which the invoice and the session do not write the same way.
    /// </summary>
    private static bool IsPickupAtSameLocation(Invoice invoice, CheckoutSession session)
    {
        var selected = session.SelectedShippingOptions.Values.Distinct().ToList();
        return selected.Count == 1 &&
               SelectionKeyExtensions.TryParseLocalPickup(selected[0], out var warehouseId) &&
               invoice.Orders is { Count: > 0 } orders &&
               orders.All(o => o.FulfillmentType == ShipmentType.LocalPickup && o.ShippingServiceCode == warehouseId.ToString("N"));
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

        if (QuotedBasket.IsQuote(currentBasket))
        {
            // The prices of a quote never change, but its tax follows the destination
            return QuoteTax.HasTaxOf(currentBasket, invoice) ? null : AddressOrTotalsChangedMessage;
        }

        // If the basket was modified/recalculated after this invoice was created, require the same amounts
        // (allowing only currency rounding) so stale invoices cannot be charged.
        if (currentBasket.DateUpdated > invoice.DateCreated &&
            currentBasket.LineItems.Count > 0 &&
            (currentBasket.SubTotal > 0m || currentBasket.Total > 0m) &&
            !BasketInvoiceAmountComparer.AmountsMatch(currentBasket, invoice))
        {
            return AddressOrTotalsChangedMessage;
        }

        return null;
    }
}
