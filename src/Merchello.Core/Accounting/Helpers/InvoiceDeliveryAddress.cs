using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The delivery address of an unpaid invoice when the shopper changed something at checkout.
/// </summary>
internal static class InvoiceDeliveryAddress
{
    /// <summary>
    /// What the shopper entered. An order to collect keeps the name and address of the shop, which the checkout session does
    /// not have in full, and only takes over how to reach the shopper.
    /// </summary>
    /// <param name="invoice">The invoice with its orders.</param>
    /// <param name="entered">The delivery address of the checkout session.</param>
    internal static Address For(Invoice invoice, Address entered)
    {
        if (invoice.Orders is not { Count: > 0 } orders || orders.Any(o => o.FulfillmentType != ShipmentType.LocalPickup))
        {
            return entered;
        }

        var address = QuoteBuyer.Copy(invoice.ShippingAddress);
        address.Name = Pick(entered.Name, address.Name);
        address.Email = Pick(entered.Email, address.Email);
        address.Phone = Pick(entered.Phone, address.Phone);
        return address;

        static string? Pick(string? entered, string? current) => string.IsNullOrWhiteSpace(entered) ? current : entered;
    }
}
