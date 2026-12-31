using System.Globalization;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Discounts.Services;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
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
    IGiftCardService? giftCardService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null) : IUnpaidInvoiceExpirationService
{
    private const int BatchSize = 100;
    private const string ExpirationReason = "Expired unpaid checkout invoice";

    /// <summary>
    /// Extended retention window for invoices with an active pending asynchronous payment
    /// (e.g., SEPA Direct Debit, ACH, bank transfer) before expiration is allowed.
    /// </summary>
    internal static readonly TimeSpan PendingAsyncPaymentMaxAge = TimeSpan.FromDays(14);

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

        var expiredCount = 0;

        // Phase 2: Process each invoice under its shared re-entrant per-invoice payment lock so concurrent
        // payment commits cannot race with cancellation. Always VOID gift-card Payment rows & cancel the
        // invoice atomically FIRST, and ONLY credit gift card balances AFTER commit succeeds.
        foreach (var candidateId in candidateIds)
        {
            // Populated only once this invoice's cancellation is durably committed.
            var committedStockReleases = new List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)>();

            var committedOrderChanges = new List<(Order Order, OrderStatus Before)>();

            async Task ExpireCandidateAsync()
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
                    return;
                }

                if (hasUnparseableGiftCard)
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid invoice {InvoiceId}: contains a gift card payment whose GiftCardId could not be parsed.",
                        candidateId);
                    return;
                }

                if (activeGiftCards.Count > 0 && giftCardService == null)
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid split-tender invoice {InvoiceId}: IGiftCardService is unavailable to reverse gift card balance.",
                        candidateId);
                    return;
                }

                var snapshotActiveOrders = (snapshot.Orders ?? [])
                    .Where(o => o.Status != OrderStatus.Cancelled)
                    .ToList();

                if (snapshotActiveOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
                {
                    logger.LogWarning(
                        "Skipping expiration for unpaid invoice {InvoiceId}: contains shipped/partially shipped/completed orders.",
                        candidateId);
                    return;
                }

                foreach (var order in snapshotActiveOrders)
                {
                    if (!await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken))
                    {
                        logger.LogWarning(
                            "Skipping expiration for unpaid invoice {InvoiceId}: order {OrderId} cannot transition to Cancelled.",
                            candidateId,
                            order.Id);
                        return;
                    }
                }

                // Step 2a: Atomically re-verify eligibility (including !HasSettledNonGiftCardPayment), void any
                // active gift card Payment rows, cancel orders/invoice, and release bulk coupon redemptions FIRST.
                var invoiceStockReleases = new List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)>();
                var voidedGiftCards = new List<(Guid PaymentId, Guid GiftCardId, decimal UnrefundedAmount, string TxRef)>();
                var orderChanges = new List<(Order Order, OrderStatus Before)>();
                var cancelledThisInvoice = false;

                await TransientDatabaseRetry.ExecuteAsync(
                    CancelAsync, logger, $"Expiring unpaid invoice {candidateId}", cancellationToken, retriesSqliteLocks: false);

                async Task CancelAsync()
                {
                    // A deadlock has undone everything that the try before it did
                    invoiceStockReleases.Clear();
                    voidedGiftCards.Clear();
                    orderChanges.Clear();
                    cancelledThisInvoice = false;
                    using var writeScope = efCoreScopeProvider.CreateScope();
                    cancelledThisInvoice = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        // A payment that another server is saving is seen below, or waits and then reopens the invoice
                        await OrderRowLock.AcquireInvoiceAsync(db, candidateId, cancellationToken);
                        var invoice = await db.Invoices
                            .Include(i => i.Payments)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == candidateId, cancellationToken);

                        if (invoice == null ||
                            !IsEligibleForExpiration(invoice, now, out var trackedActiveGiftCards, out var trackedHasUnparseableGiftCard))
                        {
                            return false;
                        }

                        if (trackedHasUnparseableGiftCard || (trackedActiveGiftCards.Count > 0 && giftCardService == null))
                        {
                            return false;
                        }

                        var activeOrders = (invoice.Orders ?? [])
                            .Where(o => o.Status != OrderStatus.Cancelled)
                            .ToList();

                        if (activeOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
                        {
                            return false;
                        }

                        foreach (var gcEntry in trackedActiveGiftCards)
                        {
                            var gcPayment = gcEntry.Payment;
                            gcPayment.AuthorizedAmount ??= gcPayment.Amount;
                            gcPayment.CaptureStatus = PaymentCaptureStatus.Voided;
                            gcPayment.PaymentSuccess = false;
                            const string voidNote = "Voided: Automatic reversal on expired unpaid checkout invoice";
                            var combined = string.IsNullOrWhiteSpace(gcPayment.Description)
                                ? voidNote
                                : $"{gcPayment.Description} | {voidNote}";
                            gcPayment.Description = combined.Length > 1000 ? combined[..1000] : combined;

                            var txRef = !string.IsNullOrWhiteSpace(gcPayment.IdempotencyKey)
                                ? gcPayment.IdempotencyKey
                                : $"gc-cancel-{gcPayment.Id:N}";
                            voidedGiftCards.Add((gcPayment.Id, gcEntry.GiftCardId, gcEntry.UnrefundedAmount, txRef));
                        }

                        foreach (var order in activeOrders)
                        {
                            foreach (var item in await InvoiceService.CollectOrderStockReleasesAsync(db, order, cancellationToken))
                            {
                                invoiceStockReleases.Add((invoice.Id, order.Id, item.LineItemId, item.ProductId, item.WarehouseId, item.Quantity));
                            }

                            var oldStatus = order.Status;
                            await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                            OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                            order.CancellationReason = ExpirationReason;
                            order.DateUpdated = now;
                            await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                            orderChanges.Add((order, oldStatus));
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
                            Description = voidedGiftCards.Count > 0
                                ? $"Automatically cancelled abandoned split-tender checkout invoice after {Math.Round(maxAge.TotalHours, 1):0.#} hour(s) without primary payment. The amount paid with a gift card goes back to that card."
                                : $"Automatically cancelled unpaid checkout invoice after {Math.Round(maxAge.TotalHours, 1):0.#} hour(s) without payment."
                        });

                        await DiscountService.ReleaseBulkCouponCodesForInvoicesAsync(db, [invoice.Id], cancellationToken);

                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    if (cancelledThisInvoice)
                    {
                        writeScope.Complete();
                    }
                }

                if (!cancelledThisInvoice)
                {
                    return;
                }

                expiredCount++;
                committedStockReleases.AddRange(invoiceStockReleases);
                committedOrderChanges.AddRange(orderChanges);

                // Step 2b: ONLY AFTER the invoice cancellation and payment row voids are durably committed,
                // credit the voided gift card balances back (outside any open EF Core scope, using CancellationToken.None
                // and deterministic idempotency keys matching CheckoutGiftCardHelper).
                if (voidedGiftCards.Count > 0 && giftCardService != null)
                {
                    foreach (var gcEntry in voidedGiftCards)
                    {
                        try
                        {
                            var refundResult = await giftCardService.RefundToGiftCardAsync(
                                new RefundToGiftCardParameters
                                {
                                    GiftCardId = gcEntry.GiftCardId,
                                    Amount = gcEntry.UnrefundedAmount,
                                    InvoiceId = candidateId,
                                    PaymentId = gcEntry.PaymentId,
                                    Description = "Automatic reversal on expired unpaid checkout invoice",
                                    TransactionReference = GiftCardService.ReversalReferencePrefix + gcEntry.TxRef,
                                    PerformedBy = "System",
                                    IsReversal = true
                                },
                                CancellationToken.None);

                            if (!refundResult.Success)
                            {
                                logger.LogCritical(
                                    "CRITICAL: Invoice {InvoiceId} was cancelled and payment {PaymentId} voided, but restoring gift card {GiftCardId} ({Amount}, ref {TxRef}) failed: {Error}",
                                    candidateId,
                                    gcEntry.PaymentId,
                                    gcEntry.GiftCardId,
                                    gcEntry.UnrefundedAmount,
                                    gcEntry.TxRef,
                                    refundResult.Messages.FirstOrDefault()?.Message);
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogCritical(
                                ex,
                                "CRITICAL: Invoice {InvoiceId} was cancelled and payment {PaymentId} voided, but restoring gift card {GiftCardId} ({Amount}, ref {TxRef}) threw an exception.",
                                candidateId,
                                gcEntry.PaymentId,
                                gcEntry.GiftCardId,
                                gcEntry.UnrefundedAmount,
                                gcEntry.TxRef);
                        }
                    }
                }
            }

            try
            {
                await InvoicePaymentLocks.ExecuteLockedAsync(candidateId, ExpireCandidateAsync, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One failing invoice (e.g. a transient SQLite lock) must not abort the batch: anything it did not
                // commit is still an eligible candidate on the next run. Cancellation of the job itself still
                // propagates and stops the loop.
                logger.LogError(
                    ex,
                    "Failed to expire unpaid checkout invoice {InvoiceId}; it will be retried on the next run.",
                    candidateId);
            }
            finally
            {
                // Phase 3: Release this invoice's reserved stock OUTSIDE the DB scope and lock, as soon as its
                // cancellation is durably committed. A cancelled invoice is no longer a candidate on later runs,
                // so its releases must never wait on (or be discarded by a failure of) the invoices that follow.
                await ReleaseCommittedStockReservationsAsync(committedStockReleases);
                await OrderStatusChangePublisher.PublishAllAsync(
                    notificationPublisher, committedOrderChanges, OrderStatusChangeSource.Expiry, logger);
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

    /// <summary>
    /// Releases the reservations of an invoice whose cancellation is already committed. Never observes the
    /// job token and isolates each item so InventoryService retries and notifications run on clean,
    /// independent EFCoreScopes and one failing item cannot strand the rest.
    /// </summary>
    private async Task ReleaseCommittedStockReservationsAsync(
        List<(Guid InvoiceId, Guid OrderId, Guid LineItemId, Guid ProductId, Guid WarehouseId, int Quantity)> stockReleases)
    {
        foreach (var release in stockReleases)
        {
            try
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
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error releasing reservation while expiring unpaid invoice {InvoiceId}, order {OrderId}, line item {LineItemId}.",
                    release.InvoiceId,
                    release.OrderId,
                    release.LineItemId);
            }
        }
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

    /// <summary>
    /// Whether <paramref name="invoice"/> carries a pending asynchronous/redirect payment marker that is still inside
    /// the pending-payment window (older markers are stale and no longer protect the invoice).
    /// </summary>
    internal static bool IsWithinPendingAsyncPaymentWindow(Invoice invoice, DateTime nowUtc)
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
}
