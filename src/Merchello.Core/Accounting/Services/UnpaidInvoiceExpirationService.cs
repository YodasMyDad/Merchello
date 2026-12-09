using System.Globalization;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Cancels stale unpaid pre-payment checkout ghost invoices (including abandoned split-tender
/// gift-card-only sessions) and releases their reserved stock and gift card balances.
/// </summary>
public class UnpaidInvoiceExpirationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInventoryService inventoryService,
    IOrderStatusHandler statusHandler,
    ILogger<UnpaidInvoiceExpirationService> logger,
    IStoreContext? storeContext = null,
    IGiftCardService? giftCardService = null) : IUnpaidInvoiceExpirationService
{
    private const int BatchSize = 100;
    private const string ExpirationReason = "Expired unpaid checkout invoice";

    /// <summary>
    /// Extended retention window for invoices with an active pending asynchronous payment
    /// (e.g., SEPA Direct Debit, ACH, bank transfer) before expiration is allowed.
    /// </summary>
    private static readonly TimeSpan PendingAsyncPaymentMaxAge = TimeSpan.FromDays(14);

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

        // Phase 1: Collect candidate invoice IDs in a short read-only scope using keyset pagination
        // so protected invoices (e.g., POs, NotificationsPublished, pending async payments) never
        // starve newer stale pre-payment ghost invoices.
        var candidateIds = new List<Guid>();
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                DateTime? lastSeenDateCreated = null;
                Guid? lastSeenId = null;

                while (candidateIds.Count < BatchSize)
                {
                    var query = db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Payments)
                        .AsSplitQuery()
                        .Where(i => i.BasketId != null &&
                                    !i.IsDeleted &&
                                    !i.IsCancelled &&
                                    i.DateCreated < cutoffUtc &&
                                    (i.PurchaseOrder == null || i.PurchaseOrder == "") &&
                                    !i.Payments!.Any(p =>
                                        p.PaymentSuccess &&
                                        p.PaymentType == PaymentType.Payment &&
                                        (p.PaymentProviderAlias == null ||
                                         p.PaymentProviderAlias != Constants.PaymentProviders.Aliases.GiftCard)));

                    if (lastSeenDateCreated.HasValue && lastSeenId.HasValue)
                    {
                        var cursorDate = lastSeenDateCreated.Value;
                        var cursorId = lastSeenId.Value;
                        query = query.Where(i =>
                            i.DateCreated > cursorDate ||
                            (i.DateCreated == cursorDate && i.Id.CompareTo(cursorId) > 0));
                    }

                    var page = await query
                        .OrderBy(i => i.DateCreated)
                        .ThenBy(i => i.Id)
                        .Take(BatchSize)
                        .ToListAsync(cancellationToken);

                    if (page.Count == 0)
                    {
                        break;
                    }

                    var lastCandidate = page[^1];
                    lastSeenDateCreated = lastCandidate.DateCreated;
                    lastSeenId = lastCandidate.Id;

                    foreach (var invoice in page)
                    {
                        if (candidateIds.Count >= BatchSize)
                        {
                            break;
                        }

                        if (!IsEligibleForExpiration(invoice, now, out var activeGiftCards, out var hasUnparseableGiftCard))
                        {
                            continue;
                        }

                        if (hasUnparseableGiftCard || (activeGiftCards.Count > 0 && giftCardService == null))
                        {
                            continue;
                        }

                        candidateIds.Add(invoice.Id);
                    }

                    if (page.Count < BatchSize)
                    {
                        break;
                    }
                }

                return true;
            });
            readScope.Complete();
        }

        if (candidateIds.Count == 0)
        {
            return 0;
        }

        var stockReleases = new List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)>();
        var expiredCount = 0;

        // Phase 2: Process each invoice under its per-invoice payment lock so concurrent payment commits
        // cannot race with cancellation. Re-verify all eligibility invariants fresh inside the lock.
        foreach (var candidateId in candidateIds)
        {
            var invoiceLock = InvoicePaymentLocks.GetLock(candidateId);
            await invoiceLock.WaitAsync(cancellationToken);
            try
            {
                Invoice? snapshot;
                using (var verifyScope = efCoreScopeProvider.CreateScope())
                {
                    snapshot = await verifyScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == candidateId, cancellationToken));
                    verifyScope.Complete();
                }

                if (snapshot == null ||
                    !IsEligibleForExpiration(snapshot, now, out var activeGiftCards, out var hasUnparseableGiftCard))
                {
                    continue;
                }

                if (hasUnparseableGiftCard)
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid invoice {InvoiceId}: contains a gift card payment whose GiftCardId could not be parsed.",
                        candidateId);
                    continue;
                }

                if (activeGiftCards.Count > 0 && giftCardService == null)
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid split-tender invoice {InvoiceId}: IGiftCardService is unavailable to reverse gift card balance.",
                        candidateId);
                    continue;
                }

                var snapshotActiveOrders = (snapshot.Orders ?? [])
                    .Where(o => o.Status != OrderStatus.Cancelled)
                    .ToList();

                if (snapshotActiveOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid invoice {InvoiceId}: contains shipped/partially shipped/completed orders.",
                        candidateId);
                    continue;
                }

                var canCancelAll = true;
                foreach (var order in snapshotActiveOrders)
                {
                    if (!await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken))
                    {
                        logger.LogWarning(
                            "Skipping expiration for unpaid invoice {InvoiceId}: order {OrderId} cannot transition to Cancelled.",
                            candidateId,
                            order.Id);
                        canCancelAll = false;
                        break;
                    }
                }

                if (!canCancelAll)
                {
                    continue;
                }

                // Reverse any abandoned split-tender gift card redemptions OUTSIDE any open EF Core scope
                // (while still holding the per-invoice payment lock) using the same deterministic idempotency
                // reference format as CheckoutGiftCardHelper so cancel + expiry can never double-credit.
                var reversedGiftCardPaymentIds = new HashSet<Guid>();
                var giftCardCompensationFailed = false;
                if (activeGiftCards.Count > 0 && giftCardService != null)
                {
                    foreach (var gcEntry in activeGiftCards)
                    {
                        var txRef = !string.IsNullOrWhiteSpace(gcEntry.Payment.IdempotencyKey)
                            ? gcEntry.Payment.IdempotencyKey
                            : $"gc-cancel-{gcEntry.Payment.Id:N}";
                        try
                        {
                            var refundResult = await giftCardService.RefundToGiftCardAsync(
                                new RefundToGiftCardParameters
                                {
                                    GiftCardId = gcEntry.GiftCardId,
                                    Amount = gcEntry.UnrefundedAmount,
                                    InvoiceId = candidateId,
                                    PaymentId = gcEntry.Payment.Id,
                                    Description = "Automatic reversal on expired unpaid checkout invoice",
                                    TransactionReference = $"gc-comp-{txRef}",
                                    PerformedBy = "System"
                                },
                                CancellationToken.None);

                            if (!refundResult.Success)
                            {
                                logger.LogError(
                                    "Failed to restore gift card {GiftCardId} ({Amount}) while expiring abandoned split-tender invoice {InvoiceId}: {Error}. Skipping invoice cancellation.",
                                    gcEntry.GiftCardId,
                                    gcEntry.UnrefundedAmount,
                                    candidateId,
                                    refundResult.Messages.FirstOrDefault()?.Message);
                                giftCardCompensationFailed = true;
                                break;
                            }

                            reversedGiftCardPaymentIds.Add(gcEntry.Payment.Id);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(
                                ex,
                                "Exception restoring gift card {GiftCardId} ({Amount}) while expiring abandoned split-tender invoice {InvoiceId}. Skipping invoice cancellation.",
                                gcEntry.GiftCardId,
                                gcEntry.UnrefundedAmount,
                                candidateId);
                            giftCardCompensationFailed = true;
                            break;
                        }
                    }
                }

                if (giftCardCompensationFailed)
                {
                    continue;
                }

                // Commit the invoice/order cancellation and voided gift card rows in a short write scope.
                // Once gift card funds have been restored, do not abort the matching invoice state update.
                var writeCt = reversedGiftCardPaymentIds.Count > 0 ? CancellationToken.None : cancellationToken;
                var invoiceStockReleases = new List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)>();
                var cancelledThisInvoice = false;

                using (var writeScope = efCoreScopeProvider.CreateScope())
                {
                    cancelledThisInvoice = await writeScope.ExecuteWithContextAsync(async db =>
                    {
                        var invoice = await db.Invoices
                            .Include(i => i.Payments)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == candidateId, writeCt);

                        if (invoice == null ||
                            invoice.IsDeleted ||
                            invoice.IsCancelled ||
                            !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
                            invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished) ||
                            IsWithinPendingAsyncPaymentWindow(invoice, now) ||
                            HasSettledNonGiftCardPayment(invoice.Payments))
                        {
                            return false;
                        }

                        if (reversedGiftCardPaymentIds.Count > 0 && invoice.Payments != null)
                        {
                            foreach (var gcPayment in invoice.Payments.Where(p => reversedGiftCardPaymentIds.Contains(p.Id)))
                            {
                                gcPayment.AuthorizedAmount ??= gcPayment.Amount;
                                gcPayment.CaptureStatus = PaymentCaptureStatus.Voided;
                                gcPayment.PaymentSuccess = false;
                                const string voidNote = "Voided: Automatic reversal on expired unpaid checkout invoice";
                                var combined = string.IsNullOrWhiteSpace(gcPayment.Description)
                                    ? voidNote
                                    : $"{gcPayment.Description} | {voidNote}";
                                gcPayment.Description = combined.Length > 1000 ? combined[..1000] : combined;
                            }
                        }

                        var activeOrders = (invoice.Orders ?? [])
                            .Where(o => o.Status != OrderStatus.Cancelled)
                            .ToList();

                        if (activeOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
                        {
                            return false;
                        }

                        foreach (var order in activeOrders)
                        {
                            foreach (var lineItem in (order.LineItems ?? []).Where(li => li.ProductId.HasValue && li.Quantity > 0 && !IsDigitalLineItem(li)))
                            {
                                invoiceStockReleases.Add((invoice.Id, order.Id, lineItem.Id, lineItem.ProductId!.Value, order.WarehouseId, lineItem.Quantity));
                            }

                            var oldStatus = order.Status;
                            await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, writeCt);
                            order.Status = OrderStatus.Cancelled;
                            order.CancellationReason = ExpirationReason;
                            order.DateUpdated = now;
                            await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, writeCt);
                        }

                        invoice.IsCancelled = true;
                        invoice.DateCancelled = now;
                        invoice.CancellationReason = ExpirationReason;
                        invoice.CancelledBy = "System";
                        invoice.DateUpdated = now;
                        invoice.ExtendedData[Constants.ExtendedDataKeys.CancelledByExpirationJob] = true;
                        invoice.Notes.Add(new InvoiceNote
                        {
                            DateCreated = now,
                            Author = "System",
                            VisibleToCustomer = false,
                            Description = reversedGiftCardPaymentIds.Count > 0
                                ? $"Automatically cancelled abandoned split-tender checkout invoice after {Math.Round(maxAge.TotalHours, 1):0.#} hour(s) without primary payment and restored gift card balance."
                                : $"Automatically cancelled unpaid checkout invoice after {Math.Round(maxAge.TotalHours, 1):0.#} hour(s) without payment."
                        });

                        await db.DiscountCouponCodes
                            .Where(c => c.RedeemedInvoiceId == invoice.Id && c.RedemptionCount > 0)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount - 1)
                                .SetProperty(c => c.RedeemedInvoiceId, (Guid?)null), writeCt);

                        await db.SaveChangesAsync(writeCt);
                        return true;
                    });
                    writeScope.Complete();
                }

                if (cancelledThisInvoice)
                {
                    expiredCount++;
                    stockReleases.AddRange(invoiceStockReleases);
                }
            }
            finally
            {
                invoiceLock.Release();
            }
        }

        // Phase 3: Release reserved stock OUTSIDE the DB scope and lock so InventoryService retries
        // and notifications run on clean, independent EFCoreScopes after expiration is durably committed.
        foreach (var release in stockReleases)
        {
            var releaseResult = await inventoryService.ReleaseReservationAsync(
                release.ProductId,
                release.WarehouseId,
                release.Quantity,
                CancellationToken.None);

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

    private static bool IsEligibleForExpiration(
        Invoice invoice,
        DateTime nowUtc,
        out List<(Payment Payment, decimal UnrefundedAmount, Guid GiftCardId)> activeGiftCardPayments,
        out bool hasUnparseableGiftCard)
    {
        activeGiftCardPayments = [];
        hasUnparseableGiftCard = false;

        if (invoice.IsDeleted || invoice.IsCancelled || !string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
        {
            return false;
        }

        // Never touch confirmed invoices whose deferred notifications were already published
        // (e.g., Purchase Orders or accepted offline/redirect/gift-card orders).
        if (invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished))
        {
            return false;
        }

        // Protect invoices with a pending asynchronous payment (SEPA/ACH/bank transfer) within the extended TTL.
        if (IsWithinPendingAsyncPaymentWindow(invoice, nowUtc))
        {
            return false;
        }

        if (HasSettledNonGiftCardPayment(invoice.Payments))
        {
            return false;
        }

        if (invoice.Payments is { Count: > 0 })
        {
            var paymentsList = invoice.Payments.ToList();
            foreach (var payment in paymentsList.Where(p =>
                p.PaymentType == PaymentType.Payment &&
                p.PaymentSuccess &&
                p.CaptureStatus == PaymentCaptureStatus.Captured &&
                string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase)))
            {
                var refundedForPayment = paymentsList
                    .Where(r => r.ParentPaymentId == payment.Id &&
                                r.PaymentSuccess &&
                                r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                    .Sum(r => Math.Abs(r.Amount));
                var unrefunded = Math.Max(0m, payment.Amount - refundedForPayment);
                if (unrefunded <= 0m)
                {
                    continue;
                }

                // TransactionId format: gc:{giftCardId:N}:{txId:N}
                var parts = (payment.TransactionId ?? string.Empty).Split(':');
                if (parts.Length < 2 || !Guid.TryParse(parts[1], out var giftCardId))
                {
                    hasUnparseableGiftCard = true;
                    continue;
                }

                activeGiftCardPayments.Add((payment, unrefunded, giftCardId));
            }

            // Never expire an invoice that was fully covered by gift cards
            var netGiftCardPaid = activeGiftCardPayments.Sum(x => x.UnrefundedAmount);
            if (invoice.Total > 0m && netGiftCardPaid >= invoice.Total)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSettledNonGiftCardPayment(ICollection<Payment>? payments) =>
        payments != null && payments.Any(p =>
            p.PaymentSuccess &&
            p.PaymentType == PaymentType.Payment &&
            !string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase));

    private static bool IsWithinPendingAsyncPaymentWindow(Invoice invoice, DateTime nowUtc)
    {
        if (!invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc, out var rawValue))
        {
            return false;
        }

        var unwrapped = rawValue.UnwrapJsonElement();
        DateTime initiatedUtc;
        if (unwrapped is DateTime dt)
        {
            initiatedUtc = dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : dt.ToUniversalTime();
        }
        else if (unwrapped is string s &&
                 DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            initiatedUtc = parsed;
        }
        else
        {
            initiatedUtc = invoice.DateUpdated;
        }

        return nowUtc - initiatedUtc < PendingAsyncPaymentMaxAge;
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
