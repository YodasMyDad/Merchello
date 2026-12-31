using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// Who a subscription is for. An order belongs to a customer record when the database takes its email address for the
/// record's, which can be somebody else's address (<see cref="OrderPlacedWithoutAccount"/>). Emails about the subscription
/// and the payment provider then get the address and the name on the order that started it.
/// </summary>
internal static class SubscriptionBuyer
{
    private static readonly CustomerFactory CustomerFactory = new();

    /// <summary>
    /// The customer record, or the buyer when the order may not be the record's. The buyer is not a saved customer.
    /// </summary>
    public static Customer? Resolve(
        Guid customerId,
        Customer? record,
        Address? billingAddress,
        IReadOnlyDictionary<string, object>? orderData) =>
        record is { IsAnonymized: true } || !OrderPlacedWithoutAccount.IsForBuyerOnOrder(orderData, billingAddress?.Email)
            ? record
            : CustomerFactory.CreateBuyerOnOrder(customerId, billingAddress);

    /// <summary>
    /// The subscription as notifications should see it. This is a copy when the buyer is not the customer record: the
    /// loaded subscription, which goes back to staff and may still be tracked, keeps its customer.
    /// </summary>
    public static async Task<Subscription> ForNotificationAsync(MerchelloDbContext db, Subscription subscription, CancellationToken ct)
    {
        var firstOrder = await (
            from si in db.SubscriptionInvoices.AsNoTracking()
            join i in db.Invoices.AsNoTracking() on si.InvoiceId equals i.Id
            where si.SubscriptionId == subscription.Id
            orderby si.DateCreated
            select new { i.BillingAddress, i.ExtendedData })
            .FirstOrDefaultAsync(ct);

        var buyer = Resolve(subscription.CustomerId, subscription.Customer, firstOrder?.BillingAddress, firstOrder?.ExtendedData);
        if (ReferenceEquals(buyer, subscription.Customer))
        {
            return subscription;
        }

        var copy = (Subscription)db.Entry(subscription).CurrentValues.ToObject();
        copy.Customer = buyer;
        copy.Product = subscription.Product;
        copy.SellingPlan = subscription.SellingPlan;
        copy.SubscriptionInvoices = subscription.SubscriptionInvoices;
        return copy;
    }
}
