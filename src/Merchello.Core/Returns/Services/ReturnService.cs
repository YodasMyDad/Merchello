using System.Collections.Concurrent;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Returns.Services;

public class ReturnService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ReturnFactory returnFactory,
    PaymentFactory paymentFactory,
    IPaymentService paymentService,
    IGiftCardService giftCardService,
    IInventoryService inventoryService,
    ICurrencyService currencyService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<ReturnService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IRefundAuthorizationService? refundAuthorizationService = null) : IReturnService
{
    private static readonly ConcurrentDictionary<Guid, RefCountedSemaphore> ReturnLocks = new();
    private static readonly object ReturnLockGate = new();

    private static readonly (string Name, string Description, bool RequiresComment, int SortOrder)[] DefaultReasons =
    [
        ("Wrong size or fit", "Item did not fit as expected.", false, 10),
        ("Item damaged in transit", "Item arrived damaged or with damaged packaging.", false, 20),
        ("Defective or faulty", "Item is defective, broken, or not functioning properly.", false, 30),
        ("Wrong item received", "Received a different product or variant than ordered.", false, 40),
        ("Item not as described", "Item differed materially from the product description or photos.", false, 50),
        ("Changed mind / no longer needed", "Customer no longer wants or needs the item.", false, 60),
        ("Other", "Another return reason specified in the customer comments.", true, 70)
    ];

    public string GenerateRmaNumber() => returnFactory.GenerateRmaNumber();

    public async Task<CrudResult<Return>> CreateReturnRequestAsync(
        CreateReturnRequestParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        if (parameters.LineItems == null || parameters.LineItems.Count == 0)
        {
            result.AddErrorMessage("At least one line item must be selected for a return.");
            return result;
        }

        if (parameters.LineItems.Any(li => li.QuantityRequested <= 0))
        {
            result.AddErrorMessage("Return quantity must be greater than zero for every selected item.");
            return result;
        }

        var duplicateLineIds = parameters.LineItems
            .GroupBy(li => li.OriginalLineItemId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateLineIds.Count > 0)
        {
            result.AddErrorMessage("Each order line item may only appear once in a return request.");
            return result;
        }

        Invoice? invoice;
        List<Return> existingReturns;
        Dictionary<Guid, ReturnReason> reasonsById;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (invoice, existingReturns, reasonsById) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var inv = await db.Invoices
                    .AsNoTracking()
                    .AsSplitQuery()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Payments!)
                        .ThenInclude(p => p.Refunds)
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);

                if (inv == null)
                {
                    return ((Invoice?)null, new List<Return>(), new Dictionary<Guid, ReturnReason>());
                }

                var rets = await db.Returns
                    .AsNoTracking()
                    .Include(r => r.LineItems)
                    .Where(r => r.InvoiceId == inv.Id)
                    .ToListAsync(cancellationToken);

                var requestedReasonIds = parameters.LineItems.Select(li => li.ReturnReasonId).Distinct().ToList();
                var reasons = await db.ReturnReasons
                    .AsNoTracking()
                    .Where(r => requestedReasonIds.Contains(r.Id))
                    .ToDictionaryAsync(r => r.Id, cancellationToken);

                return (inv, rets, reasons);
            });
            readScope.Complete();
        }

        if (invoice == null)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        if (parameters.CustomerId.HasValue && invoice.CustomerId != parameters.CustomerId.Value)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        var eligibility = EvaluateEligibility(invoice, existingReturns);
        if (!eligibility.IsEligible)
        {
            result.AddErrorMessage(eligibility.IneligibleReason ?? "This order is not eligible for a return.");
            return result;
        }

        if (parameters.OrderId.HasValue &&
            !(invoice.Orders?.Any(o => o.Id == parameters.OrderId.Value) ?? false))
        {
            result.AddErrorMessage("The specified order does not belong to this invoice.");
            return result;
        }

        var eligibilityByLineId = eligibility.LineItems.ToDictionary(li => li.LineItemId);

        // Validate every requested item against eligibility & return reason requirements
        foreach (var item in parameters.LineItems)
        {
            if (!eligibilityByLineId.TryGetValue(item.OriginalLineItemId, out var eligibleItem))
            {
                result.AddErrorMessage($"Line item '{item.OriginalLineItemId}' is not a returnable item on this order.");
                return result;
            }

            if (!eligibleItem.IsEligible || item.QuantityRequested > eligibleItem.QuantityReturnable)
            {
                result.AddErrorMessage(
                    $"Requested return quantity ({item.QuantityRequested}) for '{eligibleItem.Name}' exceeds the returnable quantity ({eligibleItem.QuantityReturnable}).");
                return result;
            }

            if (!reasonsById.TryGetValue(item.ReturnReasonId, out var reason))
            {
                result.AddErrorMessage("Selected return reason was not found.");
                return result;
            }

            if (!reason.IsActive)
            {
                result.AddErrorMessage($"Return reason '{reason.Name}' is no longer active.");
                return result;
            }

            if (reason.RequiresCustomerComment && string.IsNullOrWhiteSpace(item.CustomerComments))
            {
                result.AddErrorMessage($"Return reason '{reason.Name}' requires customer comments.");
                return result;
            }
        }

        var autoApprove = !parameters.IsCustomerSelfService && parameters.AutoApprove;
        var initialStatus = autoApprove ? ReturnStatus.Approved : ReturnStatus.Requested;
        var resolvedStoreId = invoice.StoreId ?? storeContext?.GetStampStoreId();
        var distinctOrderIds = parameters.LineItems
            .Select(li => eligibilityByLineId[li.OriginalLineItemId].OrderId)
            .Where(id => id.HasValue)
            .Distinct()
            .ToList();
        var resolvedOrderId = parameters.OrderId ?? (distinctOrderIds.Count == 1 ? distinctOrderIds[0] : null);

        var returnEntity = returnFactory.CreateReturn(
            invoiceId: invoice.Id,
            customerId: invoice.CustomerId,
            orderId: resolvedOrderId,
            storeId: resolvedStoreId,
            rmaNumber: returnFactory.GenerateRmaNumber(),
            returnType: parameters.ReturnType,
            currencyCode: invoice.CurrencyCode,
            customerNotes: parameters.CustomerNotes,
            staffNotes: parameters.IsCustomerSelfService ? null : parameters.StaffNotes,
            initialStatus: initialStatus,
            approvedBy: autoApprove ? (parameters.ApprovedBy ?? "Backoffice") : null);

        decimal totalRefund = 0m;
        var createdItems = new List<ReturnLineItem>(parameters.LineItems.Count);
        foreach (var item in parameters.LineItems)
        {
            var eligibleItem = eligibilityByLineId[item.OriginalLineItemId];
            var lineRefund = currencyService.Round(
                eligibleItem.EffectiveRefundableUnitAmount * item.QuantityRequested,
                invoice.CurrencyCode);
            totalRefund += lineRefund;

            createdItems.Add(returnFactory.CreateReturnLineItem(
                returnId: returnEntity.Id,
                originalLineItemId: eligibleItem.LineItemId,
                productId: eligibleItem.ProductId,
                warehouseId: eligibleItem.WarehouseId,
                sku: eligibleItem.Sku,
                name: eligibleItem.Name,
                quantityRequested: item.QuantityRequested,
                unitPrice: eligibleItem.EffectiveRefundableUnitAmount,
                refundAmount: lineRefund,
                returnReasonId: item.ReturnReasonId,
                customerComments: item.CustomerComments));
        }

        returnEntity.LineItems = createdItems;
        returnEntity.RefundAmount = currencyService.Round(totalRefund, invoice.CurrencyCode);
        returnEntity.RefundAmountInStoreCurrency = paymentFactory.CalculateAmountInStoreCurrency(
            returnEntity.RefundAmount,
            invoice.CurrencyCode,
            invoice.StoreCurrencyCode,
            invoice.PricingExchangeRate);

        // Attach navigation snapshot for pre-save cancelable notification handlers
        returnEntity.Invoice = invoice;
        var requestingNotification = new ReturnRequestingNotification(returnEntity);
        if (await notificationPublisher.PublishCancelableAsync(requestingNotification, cancellationToken))
        {
            result.AddErrorMessage(requestingNotification.CancelReason ?? "Return request was cancelled.");
            return result;
        }

        // Clear detached nav before EF insert so EF does not attempt to re-insert Invoice
        returnEntity.Invoice = null;

        var saved = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
                var persisted = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Re-verify returnable quantities inside the write transaction to guard concurrent requests
                    var currentReturns = await db.Returns
                        .AsNoTracking()
                        .Include(r => r.LineItems)
                        .Where(r => r.InvoiceId == invoice.Id &&
                                    r.Status != ReturnStatus.Rejected &&
                                    r.Status != ReturnStatus.Cancelled)
                        .ToListAsync(cancellationToken);

                    var returnedQtyByLine = currentReturns
                        .SelectMany(r => (r.LineItems ?? []).Select(li => new
                        {
                            li.OriginalLineItemId,
                            EffectiveQty = r.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed
                                ? li.QuantityReceived
                                : li.QuantityRequested
                        }))
                        .GroupBy(x => x.OriginalLineItemId)
                        .ToDictionary(g => g.Key, g => g.Sum(x => x.EffectiveQty));

                    foreach (var lineItem in createdItems)
                    {
                        var eligibleItem = eligibilityByLineId[lineItem.OriginalLineItemId];
                        var alreadyReturned = returnedQtyByLine.GetValueOrDefault(lineItem.OriginalLineItemId);
                        var remaining = Math.Max(0, eligibleItem.QuantityOrdered - alreadyReturned);
                        if (lineItem.QuantityRequested > remaining)
                        {
                            result.AddErrorMessage(
                                $"Requested return quantity ({lineItem.QuantityRequested}) for '{eligibleItem.Name}' exceeds the returnable quantity ({remaining}).");
                            return false;
                        }
                    }

                    db.Returns.Add(returnEntity);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (persisted)
                {
                    writeScope.Complete();
                    saved = true;
                }

                break;
            }
            catch (DbUpdateException ex) when (attempt < 4 && !HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
            {
                logger.LogWarning(ex, "RMA number collision for {RmaNumber}; regenerating (attempt {Attempt}).", returnEntity.RmaNumber, attempt + 1);
                returnEntity.RmaNumber = returnFactory.GenerateRmaNumber();
            }
        }

        if (!saved)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Unable to create return request due to a unique RMA number conflict. Please try again.");
            }

            return result;
        }

        var hydrated = await LoadHydratedReturnAsync(returnEntity.Id, CancellationToken.None) ?? returnEntity;
        await PublishReturnNotificationsAsync(hydrated.StoreId, async ct =>
        {
            await notificationPublisher.PublishAsync(new ReturnRequestedNotification(hydrated), ct);
            if (autoApprove)
            {
                await notificationPublisher.PublishAsync(new ReturnApprovedNotification(hydrated), ct);
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(hydrated, ReturnStatus.Requested, ReturnStatus.Approved, "Auto-approved"),
                    ct);
            }
        });

        result.ResultObject = hydrated;
        return result;
    }

    public async Task<CrudResult<Return>> ApproveReturnAsync(
        ApproveReturnParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        Return? updated = null;
        ReturnStatus oldStatus = ReturnStatus.Requested;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Requested or ReturnStatus.Pending))
            {
                result.AddErrorMessage($"Cannot approve a return in {existing.Status.GetStatusLabel()} status.");
                return result;
            }

            oldStatus = existing.Status;

            var approvingNotification = new ReturnApprovingNotification(existing);
            if (await notificationPublisher.PublishCancelableAsync(approvingNotification, cancellationToken))
            {
                result.AddErrorMessage(approvingNotification.CancelReason ?? "Return approval was cancelled.");
                return result;
            }

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Approved);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                return result;
            }

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, cancellationToken);
                    if (tracked == null)
                    {
                        result.AddErrorMessage("Return not found.");
                        return false;
                    }

                    if (tracked.Status is not (ReturnStatus.Requested or ReturnStatus.Pending))
                    {
                        result.AddErrorMessage($"Cannot approve a return in {tracked.Status.GetStatusLabel()} status.");
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    tracked.Status = ReturnStatus.Approved;
                    tracked.DateApproved = now;
                    tracked.ApprovedBy = TrimToMax(parameters.ApprovedBy, 255) ?? "Backoffice";
                    if (parameters.ReturnType.HasValue)
                    {
                        tracked.ReturnType = parameters.ReturnType.Value;
                    }

                    if (!string.IsNullOrWhiteSpace(parameters.Carrier))
                    {
                        tracked.Carrier = TrimToMax(parameters.Carrier, 200);
                    }

                    if (!string.IsNullOrWhiteSpace(parameters.TrackingNumber))
                    {
                        tracked.TrackingNumber = TrimToMax(parameters.TrackingNumber, 200);
                    }

                    if (parameters.StaffNotes != null)
                    {
                        tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    }

                    tracked.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(new ReturnApprovedNotification(updated), ct);
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.Approved),
                    ct);
            });
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> RejectReturnAsync(
        RejectReturnParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        if (string.IsNullOrWhiteSpace(parameters.RejectionReason))
        {
            result.AddErrorMessage("Rejection reason is required.");
            return result;
        }

        var normalizedReason = TrimToMax(parameters.RejectionReason, 1000)!;
        Return? updated = null;
        ReturnStatus oldStatus = ReturnStatus.Requested;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Requested or ReturnStatus.Pending))
            {
                result.AddErrorMessage($"Cannot reject a return in {existing.Status.GetStatusLabel()} status.");
                return result;
            }

            oldStatus = existing.Status;

            var rejectingNotification = new ReturnRejectingNotification(existing, normalizedReason);
            if (await notificationPublisher.PublishCancelableAsync(rejectingNotification, cancellationToken))
            {
                result.AddErrorMessage(rejectingNotification.CancelReason ?? "Return rejection was cancelled.");
                return result;
            }

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Rejected, normalizedReason);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                return result;
            }

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, cancellationToken);
                    if (tracked == null)
                    {
                        result.AddErrorMessage("Return not found.");
                        return false;
                    }

                    if (tracked.Status is not (ReturnStatus.Requested or ReturnStatus.Pending))
                    {
                        result.AddErrorMessage($"Cannot reject a return in {tracked.Status.GetStatusLabel()} status.");
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    tracked.Status = ReturnStatus.Rejected;
                    tracked.RejectionReason = normalizedReason;
                    tracked.DateRejected = now;
                    if (parameters.StaffNotes != null)
                    {
                        tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    }

                    tracked.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(new ReturnRejectedNotification(updated, normalizedReason), ct);
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.Rejected, normalizedReason),
                    ct);
            });
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> MarkReturnInTransitAsync(
        MarkReturnInTransitParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        if (string.IsNullOrWhiteSpace(parameters.Carrier) && string.IsNullOrWhiteSpace(parameters.TrackingNumber))
        {
            result.AddErrorMessage("Carrier or tracking number is required to mark a return in transit.");
            return result;
        }

        Return? updated = null;
        ReturnStatus oldStatus = ReturnStatus.Approved;
        var transitionedStatus = false;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Approved or ReturnStatus.InTransit))
            {
                result.AddErrorMessage($"Cannot mark a return in transit from {existing.Status.GetStatusLabel()} status.");
                return result;
            }

            oldStatus = existing.Status;
            transitionedStatus = oldStatus != ReturnStatus.InTransit;

            if (transitionedStatus)
            {
                var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.InTransit);
                if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
                {
                    result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                    return result;
                }
            }

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, cancellationToken);
                    if (tracked == null)
                    {
                        result.AddErrorMessage("Return not found.");
                        return false;
                    }

                    if (tracked.Status is not (ReturnStatus.Approved or ReturnStatus.InTransit))
                    {
                        result.AddErrorMessage($"Cannot mark a return in transit from {tracked.Status.GetStatusLabel()} status.");
                        return false;
                    }

                    tracked.Status = ReturnStatus.InTransit;
                    if (!string.IsNullOrWhiteSpace(parameters.Carrier))
                    {
                        tracked.Carrier = TrimToMax(parameters.Carrier, 200);
                    }

                    if (!string.IsNullOrWhiteSpace(parameters.TrackingNumber))
                    {
                        tracked.TrackingNumber = TrimToMax(parameters.TrackingNumber, 200);
                    }

                    if (!parameters.IsCustomerSelfService && parameters.StaffNotes != null)
                    {
                        tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    }

                    tracked.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null && transitionedStatus)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.InTransit),
                    ct);
            });
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> ReceiveReturnAsync(
        ReceiveReturnParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        if (parameters.LineItems == null || parameters.LineItems.Count == 0)
        {
            result.AddErrorMessage("At least one returned line item inspection entry is required.");
            return result;
        }

        Return? updated = null;
        ReturnStatus oldStatus = ReturnStatus.Approved;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Approved or ReturnStatus.InTransit))
            {
                result.AddErrorMessage($"Cannot receive a return in {existing.Status.GetStatusLabel()} status. Approve the return first.");
                return result;
            }

            var existingItemsById = (existing.LineItems ?? []).ToDictionary(li => li.Id);
            var totalReceived = 0;
            foreach (var entry in parameters.LineItems)
            {
                if (!existingItemsById.TryGetValue(entry.ReturnLineItemId, out var existingItem))
                {
                    result.AddErrorMessage($"Return line item '{entry.ReturnLineItemId}' does not belong to this return.");
                    return result;
                }

                if (entry.QuantityReceived < 0 || entry.QuantityReceived > existingItem.QuantityRequested)
                {
                    result.AddErrorMessage(
                        $"Received quantity ({entry.QuantityReceived}) for '{existingItem.Name ?? existingItem.Sku}' must be between 0 and {existingItem.QuantityRequested}.");
                    return result;
                }

                if (entry.QuantityReceived > 0 && entry.Condition == ReturnLineItemCondition.Unknown)
                {
                    result.AddErrorMessage(
                        $"Condition grade must be selected for received item '{existingItem.Name ?? existingItem.Sku}'.");
                    return result;
                }

                totalReceived += entry.QuantityReceived;
            }

            if (totalReceived <= 0)
            {
                result.AddErrorMessage("At least one item must have a received quantity greater than zero.");
                return result;
            }

            oldStatus = existing.Status;

            var receivingNotification = new ReturnReceivingNotification(existing);
            if (await notificationPublisher.PublishCancelableAsync(receivingNotification, cancellationToken))
            {
                result.AddErrorMessage(receivingNotification.CancelReason ?? "Return receiving was cancelled.");
                return result;
            }

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Received);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                return result;
            }

            var entriesById = parameters.LineItems.ToDictionary(x => x.ReturnLineItemId);

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .Include(r => r.Invoice)
                        .Include(r => r.LineItems)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, cancellationToken);
                    if (tracked == null)
                    {
                        result.AddErrorMessage("Return not found.");
                        return false;
                    }

                    if (tracked.Status is not (ReturnStatus.Approved or ReturnStatus.InTransit))
                    {
                        result.AddErrorMessage($"Cannot receive a return in {tracked.Status.GetStatusLabel()} status.");
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    decimal receivedRefundTotal = 0m;
                    foreach (var li in tracked.LineItems ?? [])
                    {
                        if (entriesById.TryGetValue(li.Id, out var entry))
                        {
                            li.QuantityReceived = entry.QuantityReceived;
                            li.Condition = entry.QuantityReceived > 0 ? entry.Condition : ReturnLineItemCondition.Unknown;
                            li.ShouldRestock = entry.QuantityReceived > 0 && entry.ShouldRestock && entry.Condition.IsResellable();
                        }

                        li.RefundAmount = currencyService.Round(li.UnitPrice * li.QuantityReceived, tracked.CurrencyCode);
                        receivedRefundTotal += li.RefundAmount;
                    }

                    tracked.Status = ReturnStatus.Received;
                    tracked.DateReceived = now;
                    tracked.RefundAmount = currencyService.Round(
                        Math.Max(0m, receivedRefundTotal - tracked.RestockingFee),
                        tracked.CurrencyCode);
                    tracked.RefundAmountInStoreCurrency = tracked.Invoice != null
                        ? paymentFactory.CalculateAmountInStoreCurrency(
                            tracked.RefundAmount,
                            tracked.CurrencyCode,
                            tracked.Invoice.StoreCurrencyCode,
                            tracked.Invoice.PricingExchangeRate)
                        : tracked.RefundAmount;

                    if (parameters.StaffNotes != null)
                    {
                        tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    }

                    tracked.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(new ReturnReceivedNotification(updated), ct);
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.Received),
                    ct);
            });

            if (parameters.AutoRestock)
            {
                var hasEligibleRestock = (updated.LineItems ?? []).Any(li =>
                    li.ShouldRestock &&
                    li.Condition.IsResellable() &&
                    li.ProductId.HasValue &&
                    li.QuantityReceived > li.QuantityRestocked);
                if (hasEligibleRestock)
                {
                    var restockResult = await RestockItemsAsync(
                        new RestockReturnItemsParameters
                        {
                            ReturnId = updated.Id,
                            PerformedBy = parameters.ReceivedBy
                        },
                        cancellationToken);
                    if (restockResult.Success && restockResult.ResultObject != null)
                    {
                        updated = restockResult.ResultObject;
                    }
                    else
                    {
                        foreach (var msg in restockResult.Messages)
                        {
                            result.AddWarningMessage($"Return received, but auto-restock warning: {msg.Message}");
                        }
                    }
                }
            }
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> RestockItemsAsync(
        RestockReturnItemsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed))
            {
                result.AddErrorMessage($"Items can only be restocked after a return has been received (current status: {existing.Status.GetStatusLabel()}).");
                return result;
            }

            var existingItemsById = (existing.LineItems ?? []).ToDictionary(li => li.Id);
            var fallbackWarehouseId = existing.Order?.WarehouseId
                ?? existing.Invoice?.Orders?.FirstOrDefault()?.WarehouseId;

            var plannedRestocks = new List<(ReturnLineItem Item, int Quantity, Guid WarehouseId)>();

            if (parameters.LineItems is { Count: > 0 })
            {
                foreach (var req in parameters.LineItems)
                {
                    if (req.QuantityToRestock <= 0)
                    {
                        continue;
                    }

                    if (!existingItemsById.TryGetValue(req.ReturnLineItemId, out var li))
                    {
                        result.AddErrorMessage($"Return line item '{req.ReturnLineItemId}' does not belong to this return.");
                        return result;
                    }

                    if (!li.ShouldRestock)
                    {
                        result.AddErrorMessage($"Item '{li.Name ?? li.Sku}' is not marked for restocking.");
                        return result;
                    }

                    if (!li.Condition.IsResellable())
                    {
                        result.AddErrorMessage($"Item '{li.Name ?? li.Sku}' has condition '{li.Condition.GetConditionLabel()}' and cannot be restocked.");
                        return result;
                    }

                    var remainingToRestock = li.QuantityReceived - li.QuantityRestocked;
                    if (req.QuantityToRestock > remainingToRestock)
                    {
                        result.AddErrorMessage(
                            $"Cannot restock {req.QuantityToRestock} of '{li.Name ?? li.Sku}'; only {remainingToRestock} received unit(s) remain un-restocked.");
                        return result;
                    }

                    if (!li.ProductId.HasValue)
                    {
                        result.AddErrorMessage($"Item '{li.Name ?? li.Sku}' is not linked to a catalog product and cannot be restocked.");
                        return result;
                    }

                    var warehouseId = req.WarehouseId ?? li.WarehouseId ?? fallbackWarehouseId;
                    if (!warehouseId.HasValue || warehouseId.Value == Guid.Empty)
                    {
                        result.AddErrorMessage($"No warehouse is associated with '{li.Name ?? li.Sku}' for restocking.");
                        return result;
                    }

                    plannedRestocks.Add((li, req.QuantityToRestock, warehouseId.Value));
                }
            }
            else
            {
                foreach (var li in existing.LineItems ?? [])
                {
                    var remaining = li.QuantityReceived - li.QuantityRestocked;
                    if (remaining <= 0 || !li.ShouldRestock || !li.Condition.IsResellable() || !li.ProductId.HasValue)
                    {
                        continue;
                    }

                    var warehouseId = li.WarehouseId ?? fallbackWarehouseId;
                    if (!warehouseId.HasValue || warehouseId.Value == Guid.Empty)
                    {
                        continue;
                    }

                    plannedRestocks.Add((li, remaining, warehouseId.Value));
                }
            }

            if (plannedRestocks.Count == 0)
            {
                result.AddErrorMessage("No eligible received items are available to restock.");
                return result;
            }

            // Execute inventory reversals OUTSIDE DB scope (IInventoryService manages its own locks & scopes)
            var restockedByLineId = new Dictionary<Guid, int>();
            foreach (var (item, qty, warehouseId) in plannedRestocks)
            {
                var stockRes = await inventoryService.ReverseAllocationAsync(
                    item.ProductId!.Value,
                    warehouseId,
                    qty,
                    cancellationToken);

                if (!stockRes.Success)
                {
                    var errMsg = stockRes.Messages.FirstOrDefault()?.Message ?? "Failed to reverse inventory allocation.";
                    result.AddErrorMessage($"Failed to restock '{item.Name ?? item.Sku}': {errMsg}");
                    break;
                }

                restockedByLineId[item.Id] = restockedByLineId.GetValueOrDefault(item.Id) + qty;
            }

            if (restockedByLineId.Count > 0)
            {
                // Persist restocked quantities with CancellationToken.None because inventory has already been incremented
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .Include(r => r.LineItems)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, CancellationToken.None);
                    if (tracked != null)
                    {
                        foreach (var li in tracked.LineItems ?? [])
                        {
                            if (restockedByLineId.TryGetValue(li.Id, out var added))
                            {
                                li.QuantityRestocked = Math.Min(li.QuantityReceived, li.QuantityRestocked + added);
                            }
                        }

                        tracked.DateUpdated = DateTime.UtcNow;
                        await db.SaveChangesAsync(CancellationToken.None);
                    }

                    return true;
                });
                writeScope.Complete();
            }

            if (!result.Success)
            {
                return result;
            }

            result.ResultObject = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
            return result;
        }
    }

    public async Task<CrudResult<Return>> ProcessRefundAsync(
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        Return? updated = null;
        Payment? createdRefundPayment = null;
        GiftCard? creditedGiftCard = null;
        ReturnStatus oldStatus = ReturnStatus.Received;
        decimal settledAmount = 0m;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is not (ReturnStatus.Received or ReturnStatus.Processing))
            {
                result.AddErrorMessage(
                    $"Cannot settle a return in {existing.Status.GetStatusLabel()} status. The return must be received before processing a refund, store credit, or exchange.");
                return result;
            }

            if (existing.RefundPaymentId.HasValue || existing.GiftCardId.HasValue)
            {
                result.AddErrorMessage("A refund or store credit has already been settled for this return.");
                return result;
            }

            var invoice = existing.Invoice;
            if (invoice == null)
            {
                result.AddErrorMessage("Associated invoice was not found.");
                return result;
            }

            var effectiveReturnType = parameters.ReturnTypeOverride ?? existing.ReturnType;
            var currencyCode = existing.CurrencyCode;
            var itemsRefundTotal = currencyService.Round(
                (existing.LineItems ?? []).Sum(li => li.RefundAmount),
                currencyCode);

            var restockingFee = currencyService.Round(
                parameters.RestockingFee ?? existing.RestockingFee,
                currencyCode);
            if (restockingFee < 0m)
            {
                result.AddErrorMessage("Restocking fee cannot be negative.");
                return result;
            }

            if (restockingFee > itemsRefundTotal)
            {
                result.AddErrorMessage("Restocking fee cannot exceed the returned items total.");
                return result;
            }

            decimal targetRefundAmount;
            if (parameters.OverrideRefundAmount.HasValue)
            {
                targetRefundAmount = currencyService.Round(parameters.OverrideRefundAmount.Value, currencyCode);
            }
            else if (effectiveReturnType == ReturnType.Exchange && !parameters.PaymentId.HasValue && !parameters.GiftCardId.HasValue)
            {
                // Even-value exchanges default to zero monetary refund unless an explicit difference amount or settlement target is supplied.
                targetRefundAmount = 0m;
            }
            else
            {
                targetRefundAmount = currencyService.Round(Math.Max(0m, itemsRefundTotal - restockingFee), currencyCode);
            }

            if (effectiveReturnType is ReturnType.Refund or ReturnType.StoreCredit && targetRefundAmount <= 0m)
            {
                result.AddErrorMessage("Refund amount must be greater than zero.");
                return result;
            }

            if (effectiveReturnType == ReturnType.Exchange && targetRefundAmount < 0m)
            {
                result.AddErrorMessage("Refund amount cannot be negative.");
                return result;
            }

            // Validate exchange invoice link if supplied
            if (parameters.ExchangeInvoiceId.HasValue)
            {
                bool exchangeExists;
                using (var checkScope = efCoreScopeProvider.CreateScope())
                {
                    exchangeExists = await checkScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .AnyAsync(i => i.Id == parameters.ExchangeInvoiceId.Value && !i.IsDeleted, cancellationToken));
                    checkScope.Complete();
                }

                if (!exchangeExists)
                {
                    result.AddErrorMessage("Linked exchange invoice was not found.");
                    return result;
                }
            }

            oldStatus = existing.Status;

            var refundingNotification = new ReturnRefundingNotification(existing, targetRefundAmount);
            if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
            {
                result.AddErrorMessage(refundingNotification.CancelReason ?? "Return settlement was cancelled.");
                return result;
            }

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Completed);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                return result;
            }

            var refundReason = !string.IsNullOrWhiteSpace(parameters.Reason)
                ? parameters.Reason.Trim()
                : $"Return {existing.RmaNumber}";

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                existing.StoreId ?? invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var entityStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var requiresPaymentRefund = effectiveReturnType == ReturnType.Refund ||
                (effectiveReturnType == ReturnType.Exchange && targetRefundAmount > 0m && !parameters.GiftCardId.HasValue);
            var requiresStoreCredit = effectiveReturnType == ReturnType.StoreCredit ||
                (effectiveReturnType == ReturnType.Exchange && targetRefundAmount > 0m && parameters.GiftCardId.HasValue);

            if (requiresPaymentRefund)
            {
                var targetPayment = ResolveRefundablePayment(invoice.Payments ?? [], parameters.PaymentId, currencyCode);
                if (targetPayment == null)
                {
                    result.AddErrorMessage(parameters.PaymentId.HasValue
                        ? "The specified payment was not found or cannot be refunded for this invoice."
                        : "No refundable captured payment was found for this invoice.");
                    return result;
                }

                // Validate ceiling via IPaymentService.PreviewRefundAsync (single source of truth)
                var previewRes = await paymentService.PreviewRefundAsync(
                    new PreviewRefundParameters
                    {
                        PaymentId = targetPayment.Id,
                        Amount = targetRefundAmount
                    },
                    cancellationToken);

                if (!previewRes.Success || previewRes.ResultObject == null)
                {
                    result.AddErrorMessage(previewRes.Messages.FirstOrDefault()?.Message ?? "Unable to preview refund for the selected payment.");
                    return result;
                }

                var preview = previewRes.ResultObject;
                if (targetRefundAmount > preview.RefundableAmount)
                {
                    result.AddErrorMessage(
                        $"Return refund amount ({currencyService.FormatAmount(targetRefundAmount, currencyCode)}) exceeds the payment's remaining refundable amount ({currencyService.FormatAmount(preview.RefundableAmount, currencyCode)}).");
                    return result;
                }

                var idempotencyKey = $"return-refund-{existing.Id:N}";
                var useManualRefund = parameters.IsManualRefund ||
                    string.IsNullOrWhiteSpace(targetPayment.PaymentProviderAlias) ||
                    string.Equals(targetPayment.PaymentProviderAlias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) ||
                    !preview.SupportsRefund;

                CrudResult<Payment> paymentRefundRes;
                if (useManualRefund)
                {
                    paymentRefundRes = await paymentService.RecordManualRefundAsync(
                        new RecordManualRefundParameters
                        {
                            PaymentId = targetPayment.Id,
                            Amount = targetRefundAmount,
                            Reason = refundReason,
                            IdempotencyKey = idempotencyKey,
                            AuthorizingUser = parameters.AuthorizingUser
                        },
                        cancellationToken);
                }
                else
                {
                    paymentRefundRes = await paymentService.ProcessRefundAsync(
                        new ProcessRefundParameters
                        {
                            PaymentId = targetPayment.Id,
                            Amount = targetRefundAmount,
                            Reason = refundReason,
                            IdempotencyKey = idempotencyKey,
                            AuthorizingUser = parameters.AuthorizingUser
                        },
                        cancellationToken);
                }

                if (!paymentRefundRes.Success || paymentRefundRes.ResultObject == null)
                {
                    foreach (var msg in paymentRefundRes.Messages)
                    {
                        result.AddErrorMessage(msg.Message ?? "Refund processing failed.");
                    }

                    if (result.Success)
                    {
                        result.AddErrorMessage("Refund processing failed.");
                    }

                    return result;
                }

                createdRefundPayment = paymentRefundRes.ResultObject;
                settledAmount = Math.Abs(createdRefundPayment.Amount);
            }
            else if (requiresStoreCredit)
            {
                // Enforce refund cap when authorizing user is supplied so store credit cannot bypass caps
                if (parameters.AuthorizingUser != null && refundAuthorizationService != null)
                {
                    var referencePayment = ResolveRefundablePayment(invoice.Payments ?? [], parameters.PaymentId, currencyCode)
                        ?? (invoice.Payments ?? []).FirstOrDefault(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess);
                    if (referencePayment != null)
                    {
                        var authDecision = await refundAuthorizationService.AuthorizeRefundAsync(
                            new AuthorizeRefundParameters
                            {
                                User = parameters.AuthorizingUser,
                                PaymentId = referencePayment.Id,
                                RequestedAmount = targetRefundAmount
                            },
                            cancellationToken);

                        if (!authDecision.IsAllowed)
                        {
                            result.AddErrorMessage(
                                authDecision.DenialReason ?? "You are not authorized to issue store credit of this amount.");
                            return result;
                        }
                    }
                }

                var txRef = $"return-credit-{existing.Id:N}";
                Guid? existingCardId = parameters.GiftCardId;

                if (existingCardId.HasValue)
                {
                    var cardCheck = await giftCardService.GetGiftCardAsync(existingCardId.Value, cancellationToken);
                    if (cardCheck == null)
                    {
                        result.AddErrorMessage("Specified gift card / store credit account was not found.");
                        return result;
                    }

                    if (!string.Equals(cardCheck.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        result.AddErrorMessage($"Gift card currency ({cardCheck.CurrencyCode}) does not match return currency ({currencyCode}).");
                        return result;
                    }
                }
                else
                {
                    // Reuse an existing active reloadable StoreCredit card for this customer & currency if present
                    var customerCards = await giftCardService.GetGiftCardsForCustomerAsync(
                        existing.CustomerId,
                        invoice.BillingAddress.Email,
                        cancellationToken);
                    var existingCreditCard = customerCards.FirstOrDefault(c =>
                        c.CardType == GiftCardType.StoreCredit &&
                        c.IsReloadable &&
                        c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted &&
                        string.Equals(c.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase) &&
                        (!c.ExpirationDate.HasValue || c.ExpirationDate.Value > DateTime.UtcNow));
                    existingCardId = existingCreditCard?.Id;
                }

                if (existingCardId.HasValue)
                {
                    var creditRes = await giftCardService.RefundToGiftCardAsync(
                        new RefundToGiftCardParameters
                        {
                            GiftCardId = existingCardId.Value,
                            Amount = targetRefundAmount,
                            InvoiceId = existing.InvoiceId,
                            ReturnId = existing.Id,
                            Description = $"Store credit for return {existing.RmaNumber}",
                            TransactionReference = txRef,
                            PerformedBy = parameters.PerformedBy ?? "Backoffice"
                        },
                        cancellationToken);

                    if (!creditRes.Success || creditRes.ResultObject == null)
                    {
                        result.AddErrorMessage(creditRes.Messages.FirstOrDefault()?.Message ?? "Failed to credit store credit account.");
                        return result;
                    }

                    creditedGiftCard = creditRes.ResultObject;
                }
                else
                {
                    var createCardRes = await giftCardService.CreateGiftCardAsync(
                        new CreateGiftCardParameters
                        {
                            InitialBalance = targetRefundAmount,
                            CurrencyCode = currencyCode,
                            CardType = GiftCardType.StoreCredit,
                            IsReloadable = true,
                            ActivateImmediately = true,
                            CodePrefix = "SC-",
                            IssuedToCustomerId = existing.CustomerId,
                            RecipientEmail = invoice.BillingAddress.Email,
                            RecipientName = invoice.BillingAddress.Name,
                            PersonalMessage = $"Store credit for return {existing.RmaNumber}",
                            SourceInvoiceId = existing.InvoiceId,
                            ReturnId = existing.Id,
                            PerformedBy = parameters.PerformedBy ?? "Backoffice"
                        },
                        cancellationToken);

                    if (!createCardRes.Success || createCardRes.ResultObject == null)
                    {
                        result.AddErrorMessage(createCardRes.Messages.FirstOrDefault()?.Message ?? "Failed to issue store credit.");
                        return result;
                    }

                    creditedGiftCard = createCardRes.ResultObject;
                }

                settledAmount = targetRefundAmount;
            }
            else
            {
                // Exchange with zero monetary difference
                settledAmount = 0m;
            }

            // Persist settled return state using CancellationToken.None (money/credit already issued)
            var storeCurrencyEquivalent = createdRefundPayment?.AmountInStoreCurrency.HasValue == true
                ? Math.Abs(createdRefundPayment.AmountInStoreCurrency.Value)
                : paymentFactory.CalculateAmountInStoreCurrency(
                    settledAmount,
                    currencyCode,
                    invoice.StoreCurrencyCode,
                    invoice.PricingExchangeRate);

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, CancellationToken.None);
                    if (tracked == null)
                    {
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    tracked.ReturnType = effectiveReturnType;
                    tracked.RestockingFee = restockingFee;
                    tracked.RefundAmount = settledAmount;
                    tracked.RefundAmountInStoreCurrency = storeCurrencyEquivalent;
                    tracked.RefundPaymentId = createdRefundPayment?.Id;
                    tracked.GiftCardId = creditedGiftCard?.Id;
                    if (parameters.ExchangeInvoiceId.HasValue)
                    {
                        tracked.ExchangeInvoiceId = parameters.ExchangeInvoiceId.Value;
                    }

                    if (parameters.StaffNotes != null)
                    {
                        tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    }

                    tracked.Status = ReturnStatus.Completed;
                    tracked.DateCompleted = now;
                    tracked.DateUpdated = now;
                    await db.SaveChangesAsync(CancellationToken.None);
                    return true;
                });
                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(
                    new ReturnRefundedNotification(updated, settledAmount, createdRefundPayment, creditedGiftCard),
                    ct);
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.Completed),
                    ct);
            });
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> CancelReturnAsync(
        CancelReturnParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        if (string.IsNullOrWhiteSpace(parameters.Reason))
        {
            result.AddErrorMessage("Cancellation reason is required.");
            return result;
        }

        var normalizedReason = TrimToMax(parameters.Reason, 1000)!;
        Return? updated = null;
        ReturnStatus oldStatus = ReturnStatus.Requested;

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            var existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
            if (existing == null)
            {
                result.AddErrorMessage("Return not found.");
                return result;
            }

            if (existing.Status is ReturnStatus.Completed or ReturnStatus.Rejected or ReturnStatus.Cancelled)
            {
                result.AddErrorMessage($"Cannot cancel a return in {existing.Status.GetStatusLabel()} status.");
                return result;
            }

            if (parameters.IsCustomerSelfService &&
                existing.Status is not (ReturnStatus.Requested or ReturnStatus.Pending or ReturnStatus.Approved))
            {
                result.AddErrorMessage("This return can no longer be cancelled because it is already in transit or received.");
                return result;
            }

            oldStatus = existing.Status;

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Cancelled, normalizedReason);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return cancellation was cancelled.");
                return result;
            }

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .FirstOrDefaultAsync(r => r.Id == parameters.ReturnId, cancellationToken);
                    if (tracked == null)
                    {
                        result.AddErrorMessage("Return not found.");
                        return false;
                    }

                    if (tracked.Status is ReturnStatus.Completed or ReturnStatus.Rejected or ReturnStatus.Cancelled)
                    {
                        result.AddErrorMessage($"Cannot cancel a return in {tracked.Status.GetStatusLabel()} status.");
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    tracked.Status = ReturnStatus.Cancelled;
                    tracked.CancellationReason = normalizedReason;
                    tracked.DateCancelled = now;
                    tracked.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                await notificationPublisher.PublishAsync(
                    new ReturnStatusChangedNotification(updated, oldStatus, ReturnStatus.Cancelled, normalizedReason),
                    ct);
            });
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<Return?> GetReturnAsync(Guid id, CancellationToken cancellationToken = default)
        => await LoadHydratedReturnAsync(id, cancellationToken);

    public async Task<Return?> GetReturnByRmaNumberAsync(string rmaNumber, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rmaNumber))
        {
            return null;
        }

        var normalized = rmaNumber.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var entity = await scope.ExecuteWithContextAsync(async db =>
            await db.Returns
                .AsNoTracking()
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Include(r => r.Invoice!)
                    .ThenInclude(i => i.Payments!)
                        .ThenInclude(p => p.Refunds)
                .Include(r => r.Invoice!)
                    .ThenInclude(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                .Include(r => r.Order)
                .Include(r => r.RefundPayment)
                .Include(r => r.LineItems!)
                    .ThenInclude(li => li.ReturnReason)
                .FirstOrDefaultAsync(r => r.RmaNumber == normalized, cancellationToken));
        scope.Complete();
        return entity;
    }

    public async Task<List<Return>> GetReturnsForInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
            await db.Returns
                .AsNoTracking()
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Include(r => r.Invoice)
                .Include(r => r.LineItems!)
                    .ThenInclude(li => li.ReturnReason)
                .Where(r => r.InvoiceId == invoiceId)
                .OrderByDescending(r => r.DateRequested)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return items;
    }

    public async Task<List<Return>> GetReturnsForCustomerAsync(Guid customerId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
            await db.Returns
                .AsNoTracking()
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Include(r => r.Invoice)
                .Include(r => r.LineItems!)
                    .ThenInclude(li => li.ReturnReason)
                .Where(r => r.CustomerId == customerId)
                .OrderByDescending(r => r.DateRequested)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return items;
    }

    public async Task<PaginatedList<Return>> QueryReturnsAsync(
        ReturnQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 100);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Returns
                .AsNoTracking()
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Include(r => r.Invoice)
                .Include(r => r.LineItems!)
                    .ThenInclude(li => li.ReturnReason)
                .AsQueryable();

            if (parameters.Status.HasValue)
            {
                query = query.Where(r => r.Status == parameters.Status.Value);
            }

            if (parameters.ReturnType.HasValue)
            {
                query = query.Where(r => r.ReturnType == parameters.ReturnType.Value);
            }

            if (parameters.InvoiceId.HasValue)
            {
                query = query.Where(r => r.InvoiceId == parameters.InvoiceId.Value);
            }

            if (parameters.CustomerId.HasValue)
            {
                query = query.Where(r => r.CustomerId == parameters.CustomerId.Value);
            }

            if (parameters.DateFrom.HasValue)
            {
                query = query.Where(r => r.DateRequested >= parameters.DateFrom.Value);
            }

            if (parameters.DateTo.HasValue)
            {
                query = query.Where(r => r.DateRequested <= parameters.DateTo.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim();
                query = query.Where(r =>
                    r.RmaNumber.Contains(term) ||
                    (r.TrackingNumber != null && r.TrackingNumber.Contains(term)) ||
                    (r.Invoice != null &&
                     (r.Invoice.InvoiceNumber.Contains(term) ||
                      (r.Invoice.BillingAddress.Name != null && r.Invoice.BillingAddress.Name.Contains(term)) ||
                      (r.Invoice.BillingAddress.Email != null && r.Invoice.BillingAddress.Email.Contains(term)))));
            }

            var totalCount = await query.CountAsync(cancellationToken);

            var isAsc = string.Equals(parameters.SortDirection, Constants.QueryFilters.SortDirection.Ascending, StringComparison.OrdinalIgnoreCase);
            query = (parameters.SortBy?.ToLowerInvariant()) switch
            {
                "rmanumber" => isAsc ? query.OrderBy(r => r.RmaNumber) : query.OrderByDescending(r => r.RmaNumber),
                "status" => isAsc ? query.OrderBy(r => r.Status).ThenByDescending(r => r.DateRequested) : query.OrderByDescending(r => r.Status).ThenByDescending(r => r.DateRequested),
                _ => isAsc ? query.OrderBy(r => r.DateRequested) : query.OrderByDescending(r => r.DateRequested)
            };

            var items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return new PaginatedList<Return>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    public async Task<List<ReturnReason>> GetReturnReasonsAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var reasons = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ReturnReasons.AsNoTracking().AsQueryable();
            if (activeOnly)
            {
                query = query.Where(r => r.IsActive);
            }

            return await query
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => r.Name)
                .ToListAsync(cancellationToken);
        });
        scope.Complete();
        return reasons;
    }

    public async Task<CrudResult<ReturnReason>> CreateReturnReasonAsync(
        CreateReturnReasonParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReturnReason>();

        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Return reason name is required.");
            return result;
        }

        var normalizedName = parameters.Name.Trim();
        var reason = returnFactory.CreateReturnReason(
            normalizedName,
            parameters.Description,
            parameters.RequiresCustomerComment,
            parameters.IsActive,
            parameters.SortOrder);

        using var scope = efCoreScopeProvider.CreateScope();
        var saved = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var duplicate = await db.ReturnReasons
                .AsNoTracking()
                .AnyAsync(r => r.Name.ToLower() == normalizedName.ToLower(), cancellationToken);
            if (duplicate)
            {
                result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
                return false;
            }

            db.ReturnReasons.Add(reason);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });

        if (!saved)
        {
            return result;
        }

        scope.Complete();
        result.ResultObject = reason;
        return result;
    }

    public async Task<CrudResult<ReturnReason>> UpdateReturnReasonAsync(
        UpdateReturnReasonParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ReturnReason>();

        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Return reason name is required.");
            return result;
        }

        var normalizedName = parameters.Name.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.ReturnReasons.FirstOrDefaultAsync(r => r.Id == parameters.Id, cancellationToken);
            if (tracked == null)
            {
                result.AddErrorMessage("Return reason not found.");
                return null;
            }

            var duplicate = await db.ReturnReasons
                .AsNoTracking()
                .AnyAsync(r => r.Id != parameters.Id && r.Name.ToLower() == normalizedName.ToLower(), cancellationToken);
            if (duplicate)
            {
                result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
                return null;
            }

            tracked.Name = normalizedName.Length <= 200 ? normalizedName : normalizedName[..200];
            tracked.Description = TrimToMax(parameters.Description, 1000);
            tracked.RequiresCustomerComment = parameters.RequiresCustomerComment;
            tracked.IsActive = parameters.IsActive;
            tracked.SortOrder = parameters.SortOrder;
            await db.SaveChangesAsync(cancellationToken);
            return tracked;
        });

        if (updated == null)
        {
            return result;
        }

        scope.Complete();
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<bool>> DeleteReturnReasonAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.ReturnReasons.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
            if (tracked == null)
            {
                result.AddErrorMessage("Return reason not found.");
                return false;
            }

            var isReferenced = await db.ReturnLineItems
                .AsNoTracking()
                .AnyAsync(li => li.ReturnReasonId == id, cancellationToken);
            if (isReferenced)
            {
                result.AddErrorMessage("This return reason is referenced by existing returns and cannot be deleted. Deactivate it instead.");
                return false;
            }

            db.ReturnReasons.Remove(tracked);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });

        if (!deleted)
        {
            return result;
        }

        scope.Complete();
        result.ResultObject = true;
        return result;
    }

    public async Task<bool> CanReturnLineItemAsync(
        Guid invoiceId,
        Guid lineItemId,
        int requestedQuantity,
        CancellationToken cancellationToken = default)
    {
        if (requestedQuantity <= 0)
        {
            return false;
        }

        var eligibility = await GetReturnEligibilityAsync(invoiceId, cancellationToken);
        if (!eligibility.IsEligible)
        {
            return false;
        }

        var item = eligibility.LineItems.FirstOrDefault(li => li.LineItemId == lineItemId);
        return item != null && item.IsEligible && requestedQuantity <= item.QuantityReturnable;
    }

    public async Task<ReturnEligibility> GetReturnEligibilityAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        Invoice? invoice;
        List<Return> existingReturns;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, existingReturns) = await scope.ExecuteWithContextAsync(async db =>
            {
                var inv = await db.Invoices
                    .AsNoTracking()
                    .AsSplitQuery()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Payments!)
                        .ThenInclude(p => p.Refunds)
                    .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

                if (inv == null)
                {
                    return ((Invoice?)null, new List<Return>());
                }

                var rets = await db.Returns
                    .AsNoTracking()
                    .Include(r => r.LineItems)
                    .Where(r => r.InvoiceId == inv.Id)
                    .ToListAsync(cancellationToken);

                return (inv, rets);
            });
            scope.Complete();
        }

        if (invoice == null)
        {
            return new ReturnEligibility
            {
                InvoiceId = invoiceId,
                IsEligible = false,
                IneligibleReason = "Invoice not found."
            };
        }

        return EvaluateEligibility(invoice, existingReturns);
    }

    public async Task EnsureDefaultReturnReasonsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            if (await db.ReturnReasons.AsNoTracking().AnyAsync(cancellationToken))
            {
                return false;
            }

            foreach (var (name, description, requiresComment, sortOrder) in DefaultReasons)
            {
                db.ReturnReasons.Add(returnFactory.CreateReturnReason(
                    name,
                    description,
                    requiresComment,
                    isActive: true,
                    sortOrder: sortOrder));
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private ReturnEligibility EvaluateEligibility(Invoice invoice, List<Return> existingReturns)
    {
        var eligibility = new ReturnEligibility
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            PricesIncludeTax = invoice.PricesIncludeTax,
            LineItems = []
        };

        if (invoice.IsDeleted || invoice.IsCancelled)
        {
            eligibility.IsEligible = false;
            eligibility.IneligibleReason = "Cancelled or deleted orders cannot be returned.";
            return eligibility;
        }

        var payments = invoice.Payments ?? [];
        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        eligibility.RemainingRefundablePaymentAmount = currencyService.Round(
            payments
                .Where(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess && p.CaptureStatus == PaymentCaptureStatus.Captured)
                .Sum(p =>
                {
                    var refunded = p.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m;
                    return Math.Max(0m, p.Amount - refunded);
                }),
            invoice.CurrencyCode);

        if (paymentDetails.Status == InvoicePaymentStatus.ChargedBack)
        {
            eligibility.IsEligible = false;
            eligibility.IneligibleReason = "Orders with a lost chargeback cannot be returned.";
            return eligibility;
        }

        var allLineItems = (invoice.Orders ?? [])
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, LineItem: li)))
            .ToList();

        var discountedTaxableByLineId = LineItemTaxCalculationExtensions
            .BuildDiscountedTaxableLineItems(
                allLineItems.Select(x => x.LineItem),
                currencyService,
                invoice.CurrencyCode,
                invoice.PricesIncludeTax)
            .Where(t => t.LineItemId.HasValue)
            .ToDictionary(t => t.LineItemId!.Value);

        var alreadyReturnedByLineId = existingReturns
            .Where(r => r.Status != ReturnStatus.Rejected && r.Status != ReturnStatus.Cancelled)
            .SelectMany(r => (r.LineItems ?? []).Select(li => new
            {
                li.OriginalLineItemId,
                EffectiveQty = r.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed
                    ? li.QuantityReceived
                    : li.QuantityRequested
            }))
            .GroupBy(x => x.OriginalLineItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.EffectiveQty));

        foreach (var (order, li) in allLineItems)
        {
            if (li.LineItemType is not (LineItemType.Product or LineItemType.Custom or LineItemType.Addon))
            {
                continue;
            }

            var isDigital = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var digVal) &&
                bool.TryParse(digVal.UnwrapJsonElement()?.ToString(), out var parsedDig) &&
                parsedDig;

            var alreadyReturned = alreadyReturnedByLineId.GetValueOrDefault(li.Id);
            var returnableQty = Math.Max(0, li.Quantity - alreadyReturned);

            // Compute exact post-discount effective unit refund value honoring gross vs net+tax pricing
            var discountedUnit = discountedTaxableByLineId.TryGetValue(li.Id, out var taxableLine)
                ? taxableLine.Amount
                : li.Amount;

            var effectiveUnitRefund = invoice.PricesIncludeTax || !li.IsTaxable || li.TaxRate <= 0m
                ? currencyService.Round(discountedUnit, invoice.CurrencyCode)
                : currencyService.Round(discountedUnit * (1m + (li.TaxRate / 100m)), invoice.CurrencyCode);

            var itemEligible = !isDigital && returnableQty > 0 && order.Status != OrderStatus.Cancelled;
            var reason = isDigital
                ? "Digital products are not eligible for physical return."
                : order.Status == OrderStatus.Cancelled
                    ? "Order has been cancelled."
                    : returnableQty <= 0
                        ? "All quantities of this item have already been returned."
                        : null;

            eligibility.LineItems.Add(new ReturnLineItemEligibility
            {
                LineItemId = li.Id,
                OrderId = order.Id,
                ProductId = li.ProductId,
                WarehouseId = order.WarehouseId,
                Sku = li.Sku,
                Name = li.Name ?? li.Sku ?? "Item",
                QuantityOrdered = li.Quantity,
                QuantityAlreadyReturned = alreadyReturned,
                QuantityReturnable = itemEligible ? returnableQty : 0,
                UnitPrice = li.Amount,
                EffectiveRefundableUnitAmount = effectiveUnitRefund,
                IsEligible = itemEligible,
                IneligibleReason = reason
            });
        }

        eligibility.IsEligible = eligibility.LineItems.Any(li => li.IsEligible);
        if (!eligibility.IsEligible && string.IsNullOrEmpty(eligibility.IneligibleReason))
        {
            eligibility.IneligibleReason = eligibility.LineItems.Count == 0
                ? "This order contains no returnable items."
                : "All returnable items on this order have already been returned.";
        }

        return eligibility;
    }

    private Payment? ResolveRefundablePayment(IEnumerable<Payment> payments, Guid? requestedPaymentId, string currencyCode)
    {
        var capturedPayments = payments
            .Where(p => p.PaymentType == PaymentType.Payment &&
                        p.PaymentSuccess &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Select(p =>
            {
                var refunded = currencyService.Round(
                    p.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
                    currencyCode);
                var remaining = currencyService.Round(p.Amount - refunded, currencyCode);
                return (Payment: p, Remaining: remaining);
            })
            .Where(x => x.Remaining > 0m)
            .ToList();

        if (requestedPaymentId.HasValue)
        {
            return capturedPayments.FirstOrDefault(x => x.Payment.Id == requestedPaymentId.Value).Payment;
        }

        return capturedPayments
            .OrderByDescending(x => x.Remaining)
            .Select(x => x.Payment)
            .FirstOrDefault();
    }

    private async Task<Return?> LoadHydratedReturnAsync(Guid id, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var entity = await scope.ExecuteWithContextAsync(async db =>
            await db.Returns
                .AsNoTracking()
                .AsSplitQuery()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Include(r => r.Invoice!)
                    .ThenInclude(i => i.Payments!)
                        .ThenInclude(p => p.Refunds)
                .Include(r => r.Invoice!)
                    .ThenInclude(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                .Include(r => r.Order)
                .Include(r => r.RefundPayment)
                .Include(r => r.LineItems!)
                    .ThenInclude(li => li.ReturnReason)
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken));
        scope.Complete();
        return entity;
    }

    private async Task PublishReturnNotificationsAsync(Guid? entityStoreId, Func<CancellationToken, Task> publishAction)
    {
        try
        {
            var target = await storeContext.ResolveStoreScopeTargetAsync(
                entityStoreId,
                multiStoreService,
                CancellationToken.None);
            using var notifyScope = storeContext.BeginResolvedStoreScope(target);
            await publishAction(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing post-commit return notification. Return mutation remains committed.");
        }
    }

    private static string? TrimToMax(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static async Task<IDisposable> AcquireReturnLockAsync(Guid returnId, CancellationToken ct)
    {
        RefCountedSemaphore entry;
        lock (ReturnLockGate)
        {
            if (!ReturnLocks.TryGetValue(returnId, out entry!))
            {
                entry = new RefCountedSemaphore();
                ReturnLocks[returnId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
        }
        catch
        {
            ReleaseReturnLock(returnId, entry, releaseSemaphore: false);
            throw;
        }

        return new ReturnLockReleaser(returnId, entry);
    }

    private static void ReleaseReturnLock(Guid returnId, RefCountedSemaphore entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        bool shouldDispose;
        lock (ReturnLockGate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                ReturnLocks.TryGetValue(returnId, out var current) &&
                ReferenceEquals(current, entry))
            {
                ReturnLocks.TryRemove(returnId, out _);
                shouldDispose = true;
            }
            else
            {
                shouldDispose = false;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private sealed class RefCountedSemaphore
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class ReturnLockReleaser(Guid returnId, RefCountedSemaphore entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseReturnLock(returnId, entry, releaseSemaphore: true);
            }
        }
    }
}
