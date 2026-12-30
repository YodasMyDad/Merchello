using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Says whose order, basket or other record an email or webhook is about.
/// </summary>
internal static class OutboundDeliveryOwners
{
    private const int ChunkSize = 500;

    /// <summary>
    /// The deliveries that are about a record of another customer. One about a record without an owner is not among them.
    /// </summary>
    public static async Task<HashSet<Guid>> FindOfOtherCustomersAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<Guid> deliveryIds,
        CancellationToken ct)
    {
        HashSet<Guid> ofOthers = [];
        foreach (var chunk in deliveryIds.Chunk(ChunkSize))
        {
            var chunkIds = chunk.ToList();
            var deliveries = await db.OutboundDeliveries.AsNoTracking()
                .Where(d => chunkIds.Contains(d.Id) && d.EntityId.HasValue)
                .Select(d => new { d.Id, d.EntityType, EntityId = d.EntityId!.Value })
                .ToListAsync(ct);
            foreach (var group in deliveries.GroupBy(d => d.EntityType))
            {
                var recordIds = group.Select(d => d.EntityId).Distinct().ToList();
                if (FindRecordsOfOthers(db, group.Key, customerId, recordIds) is not { } query)
                {
                    continue;
                }

                var records = (await query.ToListAsync(ct)).ToHashSet();
                ofOthers.UnionWith(group.Where(d => records.Contains(d.EntityId)).Select(d => d.Id));
            }
        }

        return ofOthers;
    }

    private static IQueryable<Guid>? FindRecordsOfOthers(MerchelloDbContext db, string? entityType, Guid customerId, List<Guid> ids)
    {
        var invoices = db.Invoices.Where(i => i.CustomerId != customerId);
        return entityType switch
        {
            "Customer" => db.Customers.Where(c => ids.Contains(c.Id) && c.Id != customerId).Select(c => c.Id),
            "Invoice" => invoices.Where(i => ids.Contains(i.Id)).Select(i => i.Id),
            "Order" => db.Orders.Where(o => ids.Contains(o.Id) && invoices.Any(i => i.Id == o.InvoiceId)).Select(o => o.Id),
            "Shipment" => db.Shipments
                .Where(s => ids.Contains(s.Id) && db.Orders.Any(o => o.Id == s.OrderId && invoices.Any(i => i.Id == o.InvoiceId)))
                .Select(s => s.Id),
            // Older messages about a payment hold the ID of the invoice
            "Payment" => db.Payments.Where(p => ids.Contains(p.Id) && invoices.Any(i => i.Id == p.InvoiceId)).Select(p => p.Id)
                .Concat(invoices.Where(i => ids.Contains(i.Id)).Select(i => i.Id)),
            "Return" => db.Returns.Where(r => ids.Contains(r.Id) && r.CustomerId != customerId).Select(r => r.Id),
            "Subscription" => db.Subscriptions.Where(s => ids.Contains(s.Id) && s.CustomerId != customerId).Select(s => s.Id),
            "AbandonedCheckout" => db.AbandonedCheckouts.Where(a => ids.Contains(a.Id) && a.CustomerId != null && a.CustomerId != customerId).Select(a => a.Id),
            "Basket" => db.Baskets.Where(b => ids.Contains(b.Id) && b.CustomerId != null && b.CustomerId != customerId).Select(b => b.Id),
            "DraftOrder" => db.DraftOrders.Where(d => ids.Contains(d.Id) && d.CustomerId != null && d.CustomerId != customerId).Select(d => d.Id),
            "GiftCard" => db.GiftCards.Where(g => ids.Contains(g.Id) && g.IssuedToCustomerId != null && g.IssuedToCustomerId != customerId).Select(g => g.Id),
            "ReviewInvitation" => db.ReviewInvitations.Where(i => ids.Contains(i.Id) && i.CustomerId != null && i.CustomerId != customerId).Select(i => i.Id),
            "BackInStockSubscription" => db.BackInStockSubscriptions
                .Where(b => ids.Contains(b.Id) && b.CustomerId != null && b.CustomerId != customerId).Select(b => b.Id),
            "ProductReview" => db.ProductReviews.Where(r => ids.Contains(r.Id) && r.CustomerId != null && r.CustomerId != customerId).Select(r => r.Id),
            _ => null
        };
    }
}
