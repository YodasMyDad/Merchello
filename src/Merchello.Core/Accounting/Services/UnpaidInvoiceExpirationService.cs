using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Cancels stale unpaid pre-payment checkout ghost invoices and releases their reserved stock.
/// </summary>
public class UnpaidInvoiceExpirationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInventoryService inventoryService,
    IOrderStatusHandler statusHandler,
    ILogger<UnpaidInvoiceExpirationService> logger,
    IStoreContext? storeContext = null) : IUnpaidInvoiceExpirationService
{
    private const int BatchSize = 100;
    private const string NotificationsPublishedKey = "NotificationsPublished";
    private const string ExpirationReason = "Expired unpaid checkout invoice";

    /// <inheritdoc />
    public async Task<int> ExpireUnpaidCheckoutInvoicesAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken = default)
    {
        if (maxAge <= TimeSpan.Zero)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        var cutoffUtc = now - maxAge;

        var stockReleases = new List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)>();
        var expiredCount = 0;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            expiredCount = await scope.ExecuteWithContextAsync(async db =>
            {
                var cancelledCount = 0;
                DateTime? lastSeenDateCreated = null;
                Guid? lastSeenId = null;

                // Keyset pagination ensures >BatchSize unpaid confirmed/offline invoices (e.g., NotificationsPublished)
                // never starve newer stale pre-payment ghost invoices.
                while (cancelledCount < BatchSize)
                {
                    var query = db.Invoices
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Payments)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .AsSplitQuery()
                        .Where(i => i.BasketId != null &&
                                    !i.IsDeleted &&
                                    !i.IsCancelled &&
                                    i.DateCreated < cutoffUtc &&
                                    (i.PurchaseOrder == null || i.PurchaseOrder == "") &&
                                    !i.Payments!.Any());

                    if (lastSeenDateCreated.HasValue && lastSeenId.HasValue)
                    {
                        var cursorDate = lastSeenDateCreated.Value;
                        var cursorId = lastSeenId.Value;
                        query = query.Where(i =>
                            i.DateCreated > cursorDate ||
                            (i.DateCreated == cursorDate && i.Id.CompareTo(cursorId) > 0));
                    }

                    var candidates = await query
                        .OrderBy(i => i.DateCreated)
                        .ThenBy(i => i.Id)
                        .Take(BatchSize)
                        .ToListAsync(cancellationToken);

                    if (candidates.Count == 0)
                    {
                        break;
                    }

                    var lastCandidate = candidates[^1];
                    lastSeenDateCreated = lastCandidate.DateCreated;
                    lastSeenId = lastCandidate.Id;

                    foreach (var invoice in candidates)
                    {
                        if (cancelledCount >= BatchSize)
                        {
                            break;
                        }

                        // Defense in depth: never touch confirmed invoices whose deferred notifications were already published
                        // (e.g. Purchase Orders or accepted offline/redirect orders).
                        if (invoice.ExtendedData.ContainsKey(NotificationsPublishedKey))
                        {
                            continue;
                        }

                        // Defense in depth: double check payments collection and PO number in memory
                        if (invoice.Payments is { Count: > 0 } || !string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
                        {
                            continue;
                        }

                        var activeOrders = (invoice.Orders ?? [])
                            .Where(o => o.Status != OrderStatus.Cancelled)
                            .ToList();

                        if (activeOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
                        {
                            logger.LogWarning(
                                "Skipping expiration for unpaid invoice {InvoiceId}: contains shipped/partially shipped/completed orders.",
                                invoice.Id);
                            continue;
                        }

                        var canCancelAll = true;
                        foreach (var order in activeOrders)
                        {
                            if (!await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken))
                            {
                                logger.LogWarning(
                                    "Skipping expiration for unpaid invoice {InvoiceId}: order {OrderId} cannot transition to Cancelled.",
                                    invoice.Id,
                                    order.Id);
                                canCancelAll = false;
                                break;
                            }
                        }

                        if (!canCancelAll)
                        {
                            continue;
                        }

                        foreach (var order in activeOrders)
                        {
                            foreach (var lineItem in (order.LineItems ?? []).Where(li => li.ProductId.HasValue && li.Quantity > 0 && !IsDigitalLineItem(li)))
                            {
                                stockReleases.Add((invoice.Id, order.Id, lineItem.Id, lineItem.ProductId!.Value, order.WarehouseId, lineItem.Quantity));
                            }

                            var oldStatus = order.Status;
                            await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                            order.Status = OrderStatus.Cancelled;
                            order.CancellationReason = ExpirationReason;
                            order.DateUpdated = now;
                            await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                        }

                        invoice.IsCancelled = true;
                        invoice.DateCancelled = now;
                        invoice.CancellationReason = ExpirationReason;
                        invoice.CancelledBy = "System";
                        invoice.DateUpdated = now;
                        invoice.Notes.Add(new InvoiceNote
                        {
                            DateCreated = now,
                            Author = "System",
                            VisibleToCustomer = false,
                            Description = $"Automatically cancelled unpaid checkout invoice after {Math.Round(maxAge.TotalHours, 1):0.#} hour(s) without payment."
                        });

                        await db.DiscountCouponCodes
                            .Where(c => c.RedeemedInvoiceId == invoice.Id && c.RedemptionCount > 0)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount - 1)
                                .SetProperty(c => c.RedeemedInvoiceId, (Guid?)null), cancellationToken);

                        cancelledCount++;
                    }

                    if (candidates.Count < BatchSize)
                    {
                        break;
                    }
                }

                if (cancelledCount > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return cancelledCount;
            });

            scope.Complete();
        }

        // Release reserved stock OUTSIDE the DB scope so InventoryService retries and notifications
        // run on clean, independent EFCoreScopes after expiration is durably committed.
        foreach (var release in stockReleases)
        {
            var releaseResult = await inventoryService.ReleaseReservationAsync(
                release.ProductId,
                release.WarehouseId,
                release.Quantity,
                cancellationToken);

            if (!releaseResult.ResultObject)
            {
                logger.LogWarning(
                    "Failed to release reservation while expiring unpaid invoice {InvoiceId}, order {OrderId}, line item {LineItemId}.",
                    release.InvoiceId,
                    release.OrderId,
                    release.LineItemId);
            }
        }

        if (expiredCount > 0)
        {
            logger.LogInformation(
                "Expired {Count} stale unpaid checkout invoice(s) older than {MaxAgeHours:0.#} hour(s) and released reserved inventory.",
                expiredCount,
                maxAge.TotalHours);
        }

        return expiredCount;
    }

    private static bool IsDigitalLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue("IsDigital", out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }
}
