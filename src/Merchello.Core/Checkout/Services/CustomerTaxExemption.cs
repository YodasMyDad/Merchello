using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Decides whether a basket's buyer is tax exempt. The answer is never stored on the basket and never comes from the
/// browser: a merchant's draft order decides first, then the customer record of the signed-in member who owns the basket.
/// </summary>
internal static class CustomerTaxExemption
{
    /// <summary>
    /// Returns whether the buyer is exempt, and their exemption number when the customer record holds one.
    /// Call it outside any EFCoreScope.
    /// </summary>
    public static async Task<(bool IsTaxExempt, string? TaxExemptionNumber)> ResolveAsync(
        Basket basket,
        ICustomerService? customerService,
        IMerchelloStoreSettingsService? storeSettingsService,
        CancellationToken cancellationToken)
    {
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
            bool.TryParse(rawExempt, out var parsedExempt))
        {
            return (parsedExempt, null);
        }

        if (customerService == null || !basket.CustomerId.HasValue || basket.CustomerId.Value == Guid.Empty)
        {
            return (false, null);
        }

        // Enforce GuestCheckoutPolicy.GuestOnly consistently with InvoiceService: physical baskets
        // under GuestOnly never apply ambient Umbraco member TaxExempt status.
        if (storeSettingsService != null && !QuotedBasket.IsQuote(basket))
        {
            var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (runtimeSettings.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly &&
                !HasDigitalOrSubscriptionLineItems(basket))
            {
                return (false, null);
            }
        }

        var customer = await customerService.GetByIdAsync(basket.CustomerId.Value, cancellationToken);
        if (customer == null || !customer.TaxExempt || !customer.MemberKey.HasValue)
        {
            return (false, null);
        }

        return (true, string.IsNullOrWhiteSpace(customer.TaxExemptionNumber)
            ? null
            : customer.TaxExemptionNumber.Trim());
    }

    private static bool HasDigitalOrSubscriptionLineItems(Basket basket) =>
        basket.LineItems.Any(li =>
            IsBooleanExtendedFlag(li, Constants.ExtendedDataKeys.IsSubscription) ||
            li.IncludesDownload());

    private static bool IsBooleanExtendedFlag(LineItem lineItem, string key)
    {
        if (!lineItem.ExtendedData.TryGetValue(key, out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }
}
