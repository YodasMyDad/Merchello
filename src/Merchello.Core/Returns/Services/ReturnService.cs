using System.Collections.Concurrent;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Returns.Services;

// IInventoryService is no longer used, but this constructor is public
#pragma warning disable CS9113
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
    IRefundAuthorizationService? refundAuthorizationService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IPaymentProviderManager? paymentProviderManager = null,
    IExchangeRateCache? exchangeRateCache = null,
    ITaxService? taxService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : IReturnService
#pragma warning restore CS9113
{
    private static readonly ConcurrentDictionary<Guid, RefCountedSemaphore> ReturnLocks = new();
    private static readonly object ReturnLockGate = new();

    private readonly RefundAttemptLedger _refundLedger = new(efCoreScopeProvider, logger);

    public string GenerateRmaNumber() => returnFactory.GenerateRmaNumber();

    /// <summary>
    /// False when the customer's account may belong to somebody who registered the buyer's address. Store credit then
    /// goes by address only, never to the account.
    /// </summary>
    private async Task<bool> IsBuyersAccountAsync(Invoice? invoice, CancellationToken cancellationToken) =>
        invoice == null || orderVisibilityService == null || !await orderVisibilityService.IsHiddenAsync(invoice, cancellationToken);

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

        Return? hydrated = null;
        var autoApprove = !parameters.IsCustomerSelfService && parameters.AutoApprove;

        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            Invoice? invoice;
            List<Return> existingReturns;

            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                (invoice, existingReturns) = await readScope.ExecuteWithContextAsync(async db =>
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
                        return ((Invoice?)null, new List<Return>());
                    }

                    var rets = await db.Returns
                        .AsNoTracking()
                        .Include(r => r.LineItems)
                        .Where(r => r.InvoiceId == inv.Id)
                        .ToListAsync(cancellationToken);

                    return (inv, rets);
                });
                readScope.Complete();
            }

            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return;
            }

            if (parameters.CustomerId.HasValue && invoice.CustomerId != parameters.CustomerId.Value)
            {
                result.AddErrorMessage("Invoice not found.");
                return;
            }

            var invoiceStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(invoiceStoreScopeTarget);

            var returnsSettings = await ResolveStoreReturnsSettingsAsync(cancellationToken);
            var homeTaxRatesByGroup = await ResolveHomeTaxRatesForTaxExemptGrossInvoiceAsync(invoice, cancellationToken);
            var eligibility = EvaluateEligibility(
                invoice,
                existingReturns,
                returnsSettings,
                parameters.IsCustomerSelfService,
                parameters.AllowUnshippedOverride,
                homeTaxRatesByGroup);

            if (!eligibility.IsEligible)
            {
                result.AddErrorMessage(eligibility.IneligibleReason ?? "This order is not eligible for a return.");
                return;
            }

            if (!Enum.IsDefined(parameters.ReturnType))
            {
                result.AddErrorMessage("Choose how to settle this return: refund, store credit or exchange.");
                return;
            }

            if (parameters.IsCustomerSelfService && !eligibility.AllowedReturnTypes.Contains(parameters.ReturnType))
            {
                result.AddErrorMessage($"Return resolution '{parameters.ReturnType.GetReturnTypeLabel()}' is not enabled for self-service returns.");
                return;
            }

            if (parameters.OrderId.HasValue &&
                !(invoice.Orders?.Any(o => o.Id == parameters.OrderId.Value) ?? false))
            {
                result.AddErrorMessage("The specified order does not belong to this invoice.");
                return;
            }

            Dictionary<Guid, ReturnReason> reasonsById;
            var requestedReasonIds = parameters.LineItems.Select(li => li.ReturnReasonId).Distinct().ToList();
            using (var reasonScope = efCoreScopeProvider.CreateScope())
            {
                reasonsById = await reasonScope.ExecuteWithContextAsync(async db =>
                    await db.ReturnReasons
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .Where(r => requestedReasonIds.Contains(r.Id))
                        .ToDictionaryAsync(r => r.Id, cancellationToken));
                reasonScope.Complete();
            }

            var eligibilityByLineId = eligibility.LineItems.ToDictionary(li => li.LineItemId);

            // Validate every requested item against eligibility & return reason requirements
            foreach (var item in parameters.LineItems)
            {
                if (!eligibilityByLineId.TryGetValue(item.OriginalLineItemId, out var eligibleItem))
                {
                    result.AddErrorMessage($"Line item '{item.OriginalLineItemId}' is not a returnable item on this order.");
                    return;
                }

                if (!eligibleItem.IsEligible || item.QuantityRequested > eligibleItem.QuantityReturnable)
                {
                    result.AddErrorMessage(
                        !eligibleItem.IsEligible && !string.IsNullOrWhiteSpace(eligibleItem.IneligibleReason)
                            ? $"'{eligibleItem.Name}': {eligibleItem.IneligibleReason}"
                            : $"Requested return quantity ({item.QuantityRequested}) for '{eligibleItem.Name}' exceeds the returnable quantity ({eligibleItem.QuantityReturnable}).");
                    return;
                }

                if (!reasonsById.TryGetValue(item.ReturnReasonId, out var reason))
                {
                    result.AddErrorMessage("Selected return reason was not found.");
                    return;
                }

                if (!reason.IsActive)
                {
                    result.AddErrorMessage($"Return reason '{reason.Name}' is no longer active.");
                    return;
                }

                if (reason.RequiresCustomerComment && string.IsNullOrWhiteSpace(item.CustomerComments))
                {
                    result.AddErrorMessage($"Return reason '{reason.Name}' requires customer comments.");
                    return;
                }
            }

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
                var isFinalUnits = (eligibleItem.QuantityAlreadyReturned + item.QuantityRequested) >= eligibleItem.QuantityOrdered;
                var lineRefund = isFinalUnits
                    ? currencyService.Round(
                        Math.Max(0m, eligibleItem.NetLineTotal - eligibleItem.AlreadyReturnedRefundAmount),
                        invoice.CurrencyCode)
                    : currencyService.Round(
                        eligibleItem.NetLineTotal * item.QuantityRequested / Math.Max(1, eligibleItem.QuantityOrdered),
                        invoice.CurrencyCode);
                var unitPrice = item.QuantityRequested > 0
                    ? currencyService.Round(lineRefund / item.QuantityRequested, invoice.CurrencyCode)
                    : eligibleItem.EffectiveRefundableUnitAmount;

                totalRefund += lineRefund;

                createdItems.Add(returnFactory.CreateReturnLineItem(
                    returnId: returnEntity.Id,
                    originalLineItemId: eligibleItem.LineItemId,
                    productId: eligibleItem.ProductId,
                    warehouseId: eligibleItem.WarehouseId,
                    sku: eligibleItem.Sku,
                    name: eligibleItem.Name,
                    quantityRequested: item.QuantityRequested,
                    unitPrice: unitPrice,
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
                return;
            }

            if (autoApprove)
            {
                var approvingNotification = new ReturnApprovingNotification(returnEntity);
                if (await notificationPublisher.PublishCancelableAsync(approvingNotification, cancellationToken))
                {
                    result.AddErrorMessage(approvingNotification.CancelReason ?? "Return auto-approval was cancelled.");
                    return;
                }

                var statusChanging = new ReturnStatusChangingNotification(
                    returnEntity,
                    ReturnStatus.Requested,
                    ReturnStatus.Approved,
                    "Auto-approved");
                if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
                {
                    result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                    return;
                }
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
                catch (DbUpdateException ex) when (attempt < 4 && IsRmaNumberUniqueViolation(ex))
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

                return;
            }

            hydrated = await LoadHydratedReturnAsync(returnEntity.Id, CancellationToken.None) ?? returnEntity;
        }, cancellationToken);

        if (hydrated == null)
        {
            return result;
        }

        await PublishReturnNotificationsAsync(hydrated.StoreId, async ct =>
        {
            await notificationPublisher.PublishAsync(new ReturnRequestedNotification(hydrated, isAutoApproved: autoApprove), ct);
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

            if (parameters.ReturnType is { } returnType && !Enum.IsDefined(returnType))
            {
                result.AddErrorMessage("Choose how to settle this return: refund, store credit or exchange.");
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

            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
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
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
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

            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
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
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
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

            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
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

                    var now = DateTime.UtcNow;
                    tracked.Status = ReturnStatus.InTransit;
                    tracked.DateInTransit ??= now;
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

                    tracked.DateUpdated = now;
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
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

        var duplicateEntries = parameters.LineItems
            .GroupBy(x => x.ReturnLineItemId)
            .Where(g => g.Count() > 1)
            .ToList();
        if (duplicateEntries.Count > 0)
        {
            result.AddErrorMessage("Each return line item may only appear once in the receiving payload.");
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

            var existingItems = existing.LineItems?.ToList() ?? [];
            var existingItemsById = existingItems.ToDictionary(li => li.Id);
            var entriesById = parameters.LineItems.ToDictionary(x => x.ReturnLineItemId);

            if (existingItems.Any(li => !entriesById.ContainsKey(li.Id)))
            {
                result.AddErrorMessage("All return line items must be included when recording receipt (set QuantityReceived to 0 for items not received).");
                return result;
            }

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

                if (!Enum.IsDefined(entry.Condition))
                {
                    result.AddErrorMessage(
                        $"'{entry.Condition}' is not a condition grade. Select one for '{existingItem.Name ?? existingItem.Sku}'.");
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

            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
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

                    var originalLineItemIds = (tracked.LineItems ?? [])
                        .Select(li => li.OriginalLineItemId)
                        .Distinct()
                        .ToList();
                    var originalLineItems = originalLineItemIds.Count > 0
                        ? await db.LineItems
                            .AsNoTracking()
                            .Include(oli => oli.Order)
                            .Where(oli => originalLineItemIds.Contains(oli.Id))
                            .ToListAsync(cancellationToken)
                        : [];
                    var shippedByOriginalLineId = originalLineItems
                        .ToDictionary(oli => oli.Id, oli => IsOrderShipped(oli.Order));

                    var now = DateTime.UtcNow;
                    decimal receivedRefundTotal = 0m;
                    foreach (var li in tracked.LineItems ?? [])
                    {
                        if (entriesById.TryGetValue(li.Id, out var entry))
                        {
                            var isOrderShipped = shippedByOriginalLineId.TryGetValue(li.OriginalLineItemId, out var shipped) && shipped;
                            li.QuantityReceived = entry.QuantityReceived;
                            li.Condition = entry.QuantityReceived > 0 ? entry.Condition : ReturnLineItemCondition.Unknown;
                            li.ShouldRestock = entry.QuantityReceived > 0 && entry.ShouldRestock && entry.Condition.IsResellable() && isOrderShipped;

                            if (entry.QuantityReceived == 0)
                            {
                                li.RefundAmount = 0m;
                            }
                            else if (entry.QuantityReceived < li.QuantityRequested && li.QuantityRequested > 0)
                            {
                                li.RefundAmount = currencyService.Round(
                                    li.RefundAmount * entry.QuantityReceived / li.QuantityRequested,
                                    tracked.CurrencyCode);
                            }
                        }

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
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);

            // Keep auto-restock inside the return lock and use CancellationToken.None so receipt + restock is race-free
            if (updated != null && parameters.AutoRestock)
            {
                var shippedOrderIds = GetShippedLineItemIds(updated.Invoice);
                var hasEligibleRestock = (updated.LineItems ?? []).Any(li =>
                    li.ShouldRestock &&
                    li.Condition.IsResellable() &&
                    li.ProductId.HasValue &&
                    li.QuantityReceived > li.QuantityRestocked &&
                    shippedOrderIds.Contains(li.OriginalLineItemId));
                if (hasEligibleRestock)
                {
                    try
                    {
                        var restockResult = await RestockItemsCoreAsync(
                            new RestockReturnItemsParameters
                            {
                                ReturnId = updated.Id,
                                PerformedBy = parameters.ReceivedBy
                            },
                            skipUnshippedSilently: true,
                            CancellationToken.None);
                        updated = restockResult.ResultObject ?? updated;
                        foreach (var msg in restockResult.Messages)
                        {
                            result.AddWarningMessage($"Return received, but auto-restock warning: {msg.Message}");
                        }
                    }
                    catch (Exception ex)
                    {
                        // The receipt is saved, so its emails and webhooks must still go out
                        logger.LogError(ex, "Return {ReturnId} was received, but its items were not restocked", updated.Id);
                        result.AddWarningMessage("Return received, but its items were not put back into stock. Restock them from the return.");
                    }
                }
            }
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
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<Return>> RestockItemsAsync(
        RestockReturnItemsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            return await RestockItemsCoreAsync(parameters, skipUnshippedSilently: false, cancellationToken);
        }
    }

    private async Task<CrudResult<Return>> RestockItemsCoreAsync(
        RestockReturnItemsParameters parameters,
        bool skipUnshippedSilently,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Return>();

        if (parameters.LineItems is { Count: > 0 })
        {
            var duplicates = parameters.LineItems
                .GroupBy(x => x.ReturnLineItemId)
                .Where(g => g.Count() > 1)
                .ToList();
            if (duplicates.Count > 0)
            {
                result.AddErrorMessage("Each return line item may only appear once in the restock payload.");
                return result;
            }
        }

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
        var shippedLineItemIds = GetShippedLineItemIds(existing.Invoice);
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

                if (!shippedLineItemIds.Contains(li.OriginalLineItemId))
                {
                    result.AddErrorMessage($"Item '{li.Name ?? li.Sku}' cannot be restocked because the original order has not been shipped.");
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

                if (!shippedLineItemIds.Contains(li.OriginalLineItemId))
                {
                    if (!skipUnshippedSilently)
                    {
                        result.AddWarningMessage($"Skipped restocking '{li.Name ?? li.Sku}' because the original order has not been shipped.");
                    }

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

        var skipped = await new ReturnRestocker(efCoreScopeProvider, notificationPublisher, logger)
            .RestockAsync(existing, plannedRestocks, cancellationToken);
        if (skipped == null)
        {
            result.AddErrorMessage("This return was modified concurrently or items were already restocked. Please reload and try again.");
            return result;
        }

        foreach (var item in skipped)
        {
            var message = $"'{item.Name ?? item.Sku}' was not restocked, because the product is no longer kept in this warehouse.";
            if (skipped.Count == plannedRestocks.Count)
            {
                result.AddErrorMessage(message);
            }
            else
            {
                result.AddWarningMessage(message);
            }
        }

        if (!result.Success)
        {
            return result;
        }

        result.ResultObject = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
        return result;
    }

    public Task<CrudResult<Return>> ProcessRefundAsync(
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken = default) =>
        SettleAsync(parameters, preview: null, cancellationToken);

    public async Task<CrudResult<ReturnRefundPreviewDto>> PreviewRefundAsync(
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var preview = new ReturnRefundPreviewDto();
        var settlement = await SettleAsync(parameters, preview, cancellationToken);
        return new CrudResult<ReturnRefundPreviewDto>
        {
            ResultObject = settlement.Success ? preview : null,
            Messages = settlement.Messages
        };
    }

    /// <param name="parameters">What staff asked for.</param>
    /// <param name="preview">When given, it is filled with the refunds that would be made, and nothing is sent or saved.</param>
    /// <param name="cancellationToken">Stops the settlement until the first refund is sent.</param>
    private async Task<CrudResult<Return>> SettleAsync(
        ProcessReturnRefundParameters parameters,
        ReturnRefundPreviewDto? preview,
        CancellationToken cancellationToken)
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

            // Acquire unified per-invoice payment lock in strict ReturnLock -> InvoicePaymentLocks hierarchy
            // so concurrent RMA settlements and direct PaymentService refunds on the same invoice serialize.
            await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
            {
                // Reload invoice payments & completed store-credit returns under the invoice lock
                existing = await LoadHydratedReturnAsync(parameters.ReturnId, cancellationToken);
                if (existing == null || existing.Invoice == null)
                {
                    result.AddErrorMessage("Return not found.");
                    return;
                }

                if (existing.Status is not (ReturnStatus.Received or ReturnStatus.Processing) ||
                    existing.RefundPaymentId.HasValue || existing.GiftCardId.HasValue)
                {
                    result.AddErrorMessage("A refund or store credit has already been settled for this return.");
                    return;
                }

                var expectedReturnStamp = existing.ConcurrencyStamp;
                invoice = existing.Invoice;
                var currencyCode = existing.CurrencyCode;
                if (!Enum.IsDefined(parameters.ReturnTypeOverride ?? existing.ReturnType))
                {
                    result.AddErrorMessage("Choose how to settle this return: refund, store credit or exchange.");
                    return;
                }

                List<Payment> invoicePayments = [.. invoice.Payments ?? []];
                var invoiceReturns = await LoadInvoiceReturnsAsync(invoice.Id, cancellationToken);
                var plan = ReturnRefundPlans.Load(existing, invoicePayments, invoiceReturns.Where(r => r.Id != existing.Id));

                // An earlier attempt may have refunded everything, or issued the store credit, and then stopped before it
                // could finish the return. Finish it now, without sending anything again.
                if (plan is { IsFullyRefunded: true })
                {
                    if (preview != null)
                    {
                        FillPreview(preview, existing, [], []);
                        return;
                    }

                    oldStatus = existing.Status;
                    var refundedType = parameters.ReturnTypeOverride ?? existing.ReturnType;
                    (settledAmount, createdRefundPayment) = await CompleteRefundAsync(
                        existing,
                        plan,
                        refundedType == ReturnType.StoreCredit ? ReturnType.Refund : refundedType,
                        exchangeInvoiceId: null,
                        parameters.StaffNotes);
                    logger.LogInformation("Return {ReturnId} ({RmaNumber}) was already refunded and is now completed", existing.Id, existing.RmaNumber);
                    updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
                    return;
                }

                var recoveredCreditTx = await LoadStoreCreditAsync(existing.Id, cancellationToken);
                if (recoveredCreditTx?.GiftCard != null)
                {
                    if (preview != null)
                    {
                        FillPreview(preview, existing, [], []);
                        return;
                    }

                    oldStatus = existing.Status;
                    creditedGiftCard = recoveredCreditTx.GiftCard;
                    settledAmount = Math.Abs(recoveredCreditTx.Amount);
                    var reconciledType = parameters.ReturnTypeOverride ?? existing.ReturnType;
                    await CompleteReturnAsync(
                        existing.Id,
                        reconciledType == ReturnType.Refund ? ReturnType.StoreCredit : reconciledType,
                        currencyService.Round(Math.Max(0m, parameters.RestockingFee ?? existing.RestockingFee), currencyCode),
                        settledAmount,
                        paymentFactory.CalculateAmountInStoreCurrency(settledAmount, currencyCode, invoice.StoreCurrencyCode, invoice.PricingExchangeRate),
                        refundPaymentId: null,
                        creditedGiftCard.Id,
                        exchangeInvoiceId: null,
                        staffNotes: null,
                        plan: null);
                    logger.LogInformation("Return {ReturnId} ({RmaNumber}) already had its store credit and is now completed", existing.Id, existing.RmaNumber);
                    updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
                    return;
                }

                if (IsActiveSettlementClaim(existing.ConcurrencyStamp, existing.DateUpdated, DateTime.UtcNow))
                {
                    result.AddErrorMessage("A settlement is already in progress for this return. Please wait a moment and reload.");
                    return;
                }

                // A refund that an older version sent and did not finish: neither its payment nor its amount is known
                var hasLeftoverRefund = plan == null && existing.Status == ReturnStatus.Processing;
                HashSet<int> alreadySent = hasLeftoverRefund ? [1] : [.. plan?.Unconfirmed.Select(p => p.Number) ?? []];
                Dictionary<int, UnconfirmedRefundAction> decisions = [];
                foreach (var decision in parameters.UnconfirmedRefunds)
                {
                    if (decision.Action == UnconfirmedRefundAction.TreatAsNotRefunded && ReturnRefundPlans.IsKnownNotMade(existing, decision.Number))
                    {
                        continue;
                    }

                    // The window may be old: a colleague can have answered, or the gateway can have reported the refund
                    if (!alreadySent.Contains(decision.Number) ||
                        !Enum.IsDefined(decision.Action) ||
                        (!decisions.TryAdd(decision.Number, decision.Action) && decisions[decision.Number] != decision.Action))
                    {
                        result.AddErrorMessage(
                            $"The answer about refund {decision.Number} was not used, because that refund is not waiting for this answer. Nothing was refunded. Check the refunds of the return again, and then try again.");
                        return;
                    }
                }

                foreach (var part in plan?.Unconfirmed.ToList() ?? [])
                {
                    if (decisions.GetValueOrDefault(part.Number) == UnconfirmedRefundAction.TreatAsNotRefunded)
                    {
                        if (GetNotMadeRefusal(existing, part.Number, parameters.AuthorizingUser) is { } refusal)
                        {
                            result.AddErrorMessage(refusal);
                            return;
                        }

                        if (preview == null)
                        {
                            logger.LogWarning(
                                "{PerformedBy} stated that refund {Number} of return {ReturnId} was not made at the gateway",
                                parameters.PerformedBy, part.Number, existing.Id);
                        }

                        part.Status = ReturnRefundPartStatus.Failed;
                    }
                }

                // What staff had yet to pay by hand is divided again, because the amount and the payments can be different now
                var isStarted = plan?.IsStarted ?? false;
                plan?.Parts.RemoveAll(p => p.Status == ReturnRefundPartStatus.AwaitingManualPayment);

                var firstNumber = hasLeftoverRefund ? 2 : 1;
                var recordOnly = decisions.Where(d => d.Value == UnconfirmedRefundAction.RecordAsRefunded).Select(d => d.Key).ToHashSet();
                alreadySent.RemoveWhere(number => decisions.GetValueOrDefault(number) == UnconfirmedRefundAction.TreatAsNotRefunded);
                var unconfirmedElsewhere = ReturnRefundPlans.GetUnconfirmedByPayment(invoicePayments, invoiceReturns, invoice, existing.Id);
                var effectiveReturnType = parameters.ReturnTypeOverride ?? existing.ReturnType;
                var itemsRefundTotal = currencyService.Round(
                    (existing.LineItems ?? []).Sum(li => li.RefundAmount),
                    currencyCode);

                var restockingFee = currencyService.Round(
                    parameters.RestockingFee ?? (isStarted ? plan!.RestockingFee : existing.RestockingFee),
                    currencyCode);
                if (restockingFee < 0m)
                {
                    result.AddErrorMessage("Restocking fee cannot be negative.");
                    return;
                }

                if (restockingFee > itemsRefundTotal)
                {
                    result.AddErrorMessage("Restocking fee cannot exceed the returned items total.");
                    return;
                }

                decimal targetRefundAmount;
                if (parameters.OverrideRefundAmount.HasValue)
                {
                    targetRefundAmount = currencyService.Round(parameters.OverrideRefundAmount.Value, currencyCode);
                }
                else if (isStarted && !parameters.RestockingFee.HasValue)
                {
                    targetRefundAmount = plan!.Amount;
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
                    return;
                }

                if (effectiveReturnType == ReturnType.Exchange && targetRefundAmount < 0m)
                {
                    result.AddErrorMessage("Refund amount cannot be negative.");
                    return;
                }

                var requiresPaymentRefund = effectiveReturnType == ReturnType.Refund ||
                    (effectiveReturnType == ReturnType.Exchange && targetRefundAmount > 0m && !parameters.GiftCardId.HasValue);
                var requiresStoreCredit = effectiveReturnType == ReturnType.StoreCredit ||
                    (effectiveReturnType == ReturnType.Exchange && targetRefundAmount > 0m && parameters.GiftCardId.HasValue);

                if (hasLeftoverRefund && alreadySent.Count > 0)
                {
                    if (!requiresPaymentRefund || recordOnly.Count == 0)
                    {
                        result.AddErrorMessage(
                            $"A refund of return {existing.RmaNumber} was started before Merchello was updated, and could be paid twice if it is sent again. Check at the payment gateway whether it was made, and record the answer here: it was refunded (settle the return as a refund of that amount), or it was not.");
                        return;
                    }

                    var (leftover, leftoverError) = await new ReturnPaymentRefunder(paymentService, currencyService, logger).FindLeftoverRefundAsync(
                        targetRefundAmount,
                        existing.DateReceived ?? existing.DateRequested,
                        invoicePayments,
                        ReturnRefundPlans.GetRefundsElsewhere(existing.DateReceived ?? existing.DateRequested, invoicePayments, invoiceReturns),
                        unconfirmedElsewhere,
                        parameters,
                        cancellationToken);
                    if (leftover == null)
                    {
                        result.AddErrorMessage(leftoverError ?? "The refund cannot be recorded.");
                        return;
                    }

                    plan = new ReturnRefundPlan { Amount = targetRefundAmount, Parts = [leftover] };
                }

                var refundedAmount = plan?.Refunded.Sum(p => p.Amount) ?? 0m;
                var committedAmount = plan?.CommittedAmount ?? 0m;
                if (!requiresPaymentRefund && committedAmount > 0m)
                {
                    result.AddErrorMessage(refundedAmount > 0m
                        ? $"{FormatAmount(refundedAmount)} was already refunded for this return, so the rest cannot be settled in another way. Refund the rest, or set the refund amount to {FormatAmount(refundedAmount)} to finish the return."
                        : "A refund of this return got no clear answer from the payment gateway. Check there whether it was made, and record the answer here before you settle the return in another way.");
                    return;
                }

                if (targetRefundAmount < committedAmount)
                {
                    result.AddErrorMessage(
                        $"The refund amount cannot be less than {FormatAmount(committedAmount)}: that much was already refunded for this return, or may have been.");
                    return;
                }

                if (parameters.IsManualRefund &&
                    (plan?.Unconfirmed.Any(p => decisions.GetValueOrDefault(p.Number) == UnconfirmedRefundAction.SendAgain) ?? false))
                {
                    result.AddErrorMessage(
                        "A refund of this return got no clear answer from the payment gateway. Check there whether it was made, and record the answer here before you record a manual refund.");
                    return;
                }

                string FormatAmount(decimal amount) => currencyService.FormatAmount(amount, currencyCode);

                // Verify invoice payment status & remaining unsettled ceiling across cash refunds, chargebacks, and store credit returns
                if (requiresPaymentRefund || requiresStoreCredit)
                {
                    var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                    {
                        Payments = invoice.Payments ?? [],
                        InvoiceTotal = invoice.Total,
                        CurrencyCode = invoice.CurrencyCode,
                        InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                        StoreCurrencyCode = invoice.StoreCurrencyCode
                    });

                    if (paymentDetails.Status == InvoicePaymentStatus.ChargedBack || paymentDetails.TotalChargedBack > 0m)
                    {
                        result.AddErrorMessage("Cannot settle a monetary refund or store credit for an invoice with a lost chargeback.");
                        return;
                    }

                    if (paymentDetails.HasActiveDispute)
                    {
                        result.AddErrorMessage("Cannot settle a monetary refund or store credit while a payment dispute is active on this invoice.");
                        return;
                    }

                    if (paymentDetails.TotalPaid <= 0m)
                    {
                        result.AddErrorMessage("Cannot settle a monetary refund or store credit for an unpaid invoice.");
                        return;
                    }

                    var otherReturns = invoiceReturns.Where(r => r.Id != existing.Id).ToList();
                    var priorStoreCreditSettled = currencyService.Round(
                        otherReturns
                            .Where(r => r is { Status: ReturnStatus.Completed, GiftCardId: not null, RefundPaymentId: null })
                            .Sum(r => r.RefundAmount),
                        currencyCode);
                    // Also what the order page or the API may have refunded
                    var unconfirmedWithoutReturn = RefundAttempts.GetOpen(invoice).Where(a => !RefundAttempts.IsReturnRefund(a.Key)).Sum(a => a.Amount);
                    var remainingUnsettled = currencyService.Round(
                        Math.Max(0m, paymentDetails.NetPayment - priorStoreCreditSettled - unconfirmedElsewhere.Values.Sum() - unconfirmedWithoutReturn),
                        currencyCode);

                    if (targetRefundAmount - refundedAmount > remainingUnsettled)
                    {
                        result.AddErrorMessage(
                            $"Settlement amount ({currencyService.FormatAmount(targetRefundAmount - refundedAmount, currencyCode)}) exceeds the invoice's remaining unsettled amount ({currencyService.FormatAmount(remainingUnsettled, currencyCode)}).");
                        return;
                    }
                }

                // Validate exchange invoice link if supplied (block self-link and enforce same-store isolation even in All Stores mode)
                if (parameters.ExchangeInvoiceId.HasValue)
                {
                    if (parameters.ExchangeInvoiceId.Value == existing.InvoiceId)
                    {
                        result.AddErrorMessage("A return cannot link to its own original invoice as an exchange order.");
                        return;
                    }

                    var targetStoreId = existing.StoreId ?? invoice.StoreId;
                    Guid? defaultStoreId = multiStoreService != null
                        ? (await multiStoreService.GetDefaultStoreAsync(cancellationToken))?.Id
                        : (storeContext is { IsDefaultStore: true, CurrentStoreId: { } sid } && sid != Guid.Empty ? sid : null);

                    (bool Found, Guid? StoreId) exchangeInfo;
                    using (var checkScope = efCoreScopeProvider.CreateScope())
                    {
                        exchangeInfo = await checkScope.ExecuteWithContextAsync(async db =>
                        {
                            var match = await db.Invoices
                                .AsNoTracking()
                                .Where(i => i.Id == parameters.ExchangeInvoiceId.Value && !i.IsDeleted)
                                .Select(i => new { i.StoreId })
                                .FirstOrDefaultAsync(cancellationToken);
                            return match == null ? (false, (Guid?)null) : (true, match.StoreId);
                        });
                        checkScope.Complete();
                    }

                    if (!exchangeInfo.Found || !AreSameStore(exchangeInfo.StoreId, targetStoreId, defaultStoreId))
                    {
                        result.AddErrorMessage("Linked exchange invoice was not found.");
                        return;
                    }
                }

                var refundReason = !string.IsNullOrWhiteSpace(parameters.Reason)
                    ? parameters.Reason.Trim()
                    : $"Return {existing.RmaNumber}";
                string? error = null;
                if (requiresPaymentRefund)
                {
                    plan ??= new ReturnRefundPlan();
                    plan.Amount = targetRefundAmount;
                    plan.RestockingFee = restockingFee;
                    error = await new ReturnPaymentRefunder(paymentService, currencyService, logger)
                        .AddMissingRefundsAsync(existing.Id, plan, invoicePayments, unconfirmedElsewhere, parameters, firstNumber, cancellationToken);
                    foreach (var part in plan.Unconfirmed.Where(p => !p.IsManual && !alreadySent.Contains(p.Number)))
                    {
                        part.Reason = refundReason;
                    }

                    var toPayByHand = plan.Unconfirmed.Where(p => p.IsManual).ToList();
                    var amountToPayByHand = toPayByHand.Sum(p => p.Amount);
                    if (error == null && !parameters.IsManualRefund && parameters.ManualAmountPaid is > 0m and var paid && paid != amountToPayByHand)
                    {
                        error = $"{FormatAmount(paid)} was confirmed as paid back by hand, but {FormatAmount(amountToPayByHand)} of this refund has to be paid back by hand. Check the amounts again, and then try again.";
                    }

                    error ??= await GetSendAgainErrorAsync(existing, plan, alreadySent.Except(recordOnly).ToHashSet(), cancellationToken);
                    if (!parameters.IsManualRefund && parameters.ManualAmountPaid is not > 0m)
                    {
                        toPayByHand.ForEach(p => p.Status = ReturnRefundPartStatus.AwaitingManualPayment);
                    }
                }

                error ??= await GetRefundLimitErrorAsync(
                    invoice,
                    targetRefundAmount,
                    plan?.Refunded.Select(p => invoicePayments.First(r => r.Id == p.RefundPaymentId)).ToList() ?? [],
                    unconfirmedElsewhere.Values.Sum(),
                    parameters,
                    cancellationToken);
                if (error != null)
                {
                    result.AddErrorMessage(error);
                    return;
                }

                if (preview != null)
                {
                    FillPreview(preview, existing, requiresPaymentRefund ? plan!.Parts : [], recordOnly);
                    return;
                }

                oldStatus = existing.Status;

                var refundingNotification = new ReturnRefundingNotification(existing, targetRefundAmount);
                if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
                {
                    result.AddErrorMessage(refundingNotification.CancelReason ?? "Return settlement was cancelled.");
                    return;
                }

                var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Completed);
                if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
                {
                    result.AddErrorMessage(statusChanging.CancelReason ?? "Return status change was cancelled.");
                    return;
                }

                var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    existing.StoreId ?? invoice.StoreId,
                    multiStoreService,
                    cancellationToken);
                using var entityStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

                // Multi-node atomic DB claim BEFORE invoking external payment gateways or minting store credit:
                // prevents two nodes from settling the same RMA concurrently (including Refund vs StoreCredit races).
                var settlementClaimStamp = $"{SettlementClaimPrefix}{Guid.NewGuid():N}";
                bool isClaimed;
                using (var claimScope = efCoreScopeProvider.CreateScope())
                {
                    // The plan is saved with the claim, so a crash from here on leaves every refund marked as unconfirmed
                    var extendedData = ReturnRefundPlans.Write(existing, plan ?? new ReturnRefundPlan());
                    isClaimed = await claimScope.ExecuteWriteWithContextAsync(async db =>
                        await db.Returns
                            .Where(r => r.Id == existing.Id &&
                                        r.ConcurrencyStamp == expectedReturnStamp &&
                                        (r.Status == ReturnStatus.Received || r.Status == ReturnStatus.Processing) &&
                                        r.RefundPaymentId == null &&
                                        r.GiftCardId == null)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(r => r.Status, ReturnStatus.Processing)
                                .SetProperty(r => r.ExtendedData, extendedData)
                                .SetProperty(r => r.ConcurrencyStamp, settlementClaimStamp)
                                .SetProperty(r => r.DateUpdated, DateTime.UtcNow),
                                cancellationToken) == 1);
                    claimScope.Complete();
                }

                if (!isClaimed)
                {
                    result.AddErrorMessage("This return is already being settled or was modified concurrently. Please reload and try again.");
                    return;
                }

                // Staff said that these were not made, so they no longer count as refunded
                if (plan != null)
                {
                    await _refundLedger.CloseAsNotMadeAsync(existing.InvoiceId, ReturnRefundPlans.GetKeysNotMade(existing.Id, plan), parameters.PerformedBy);
                }

                if (requiresPaymentRefund)
                {
                    var failures = await new ReturnPaymentRefunder(paymentService, currencyService, logger)
                        .SendAsync(existing.Id, plan!, recordOnly, refundReason, refundAuthorizationService == null ? parameters.AuthorizingUser : null, parameters.AuthorizingUser?.Key);
                    var settled = (await LoadHydratedReturnAsync(existing.Id, CancellationToken.None))!;
                    plan = ReturnRefundPlans.Load(
                        settled,
                        settled.Invoice?.Payments ?? [],
                        invoiceReturns.Where(r => r.Id != existing.Id))!;
                    foreach (var part in plan.Unconfirmed.ToList())
                    {
                        // A clear refusal now says nothing about a refund that was already sent before
                        if (failures.TryGetValue(part.Number, out var failure) && !failure.IsOutcomeUnknown && !alreadySent.Contains(part.Number))
                        {
                            part.Status = ReturnRefundPartStatus.Failed;
                        }
                    }

                    if (failures.Count > 0 && plan.CommittedAmount <= 0m)
                    {
                        plan.Parts.RemoveAll(p => p.Status == ReturnRefundPartStatus.AwaitingManualPayment);
                    }

                    if (plan.IsFullyRefunded)
                    {
                        (settledAmount, createdRefundPayment) = await CompleteRefundAsync(
                            settled, plan, effectiveReturnType, parameters.ExchangeInvoiceId, parameters.StaffNotes);
                    }
                    else
                    {
                        await SaveUnfinishedRefundAsync(settled, plan, effectiveReturnType, parameters);
                        if (failures.Count == 0 && !plan.Unconfirmed.Any() && plan.AwaitingManualPayment.Any())
                        {
                            // Everything went as asked: only staff can do the rest
                            result.AddWarningMessage(DescribeUnfinishedRefund(settled, plan, failures).First());
                        }
                        else
                        {
                            foreach (var message in DescribeUnfinishedRefund(settled, plan, failures))
                            {
                                result.AddErrorMessage(message);
                            }
                        }
                    }

                    updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
                    return;
                }

                var settlementPersisted = false;
                try
                {
                if (requiresStoreCredit)
                {
                    var txRef = $"return-credit-{existing.Id:N}";
                    Guid? existingCardId = parameters.GiftCardId;
                    var isBuyersAccount = await IsBuyersAccountAsync(invoice, cancellationToken);

                    if (existingCardId.HasValue)
                    {
                        var cardCheck = await giftCardService.GetGiftCardAsync(existingCardId.Value, cancellationToken);
                        if (cardCheck == null)
                        {
                            result.AddErrorMessage("Specified gift card / store credit account was not found.");
                            return;
                        }

                        if (!string.Equals(cardCheck.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
                        {
                            result.AddErrorMessage($"Gift card currency ({cardCheck.CurrencyCode}) does not match return currency ({currencyCode}).");
                            return;
                        }

                        if (cardCheck.Status is not (GiftCardStatus.Active or GiftCardStatus.Depleted))
                        {
                            result.AddErrorMessage($"Cannot credit gift card because its status is {cardCheck.Status}.");
                            return;
                        }

                        if (cardCheck.ExpirationDate.HasValue && cardCheck.ExpirationDate.Value <= DateTime.UtcNow)
                        {
                            result.AddErrorMessage("Cannot credit an expired gift card / store credit account.");
                            return;
                        }

                        var belongsToCustomer =
                            (isBuyersAccount && cardCheck.IssuedToCustomerId == existing.CustomerId) ||
                            (!cardCheck.IssuedToCustomerId.HasValue &&
                             !string.IsNullOrWhiteSpace(invoice.BillingAddress.Email) &&
                             string.Equals(cardCheck.RecipientEmail, invoice.BillingAddress.Email, StringComparison.OrdinalIgnoreCase));
                        if (!belongsToCustomer)
                        {
                            result.AddErrorMessage("The specified gift card / store credit account does not belong to this customer.");
                            return;
                        }
                    }
                    else
                    {
                        // Reuse an existing active reloadable StoreCredit card strictly owned by THIS customer
                        // (never reload a card issued to a different customer who happens to share a billing email).
                        var customerCards = await giftCardService.GetGiftCardsForCustomerAsync(
                            existing.CustomerId,
                            invoice.BillingAddress.Email,
                            cancellationToken);
                        var existingCreditCard = customerCards
                            .Where(c =>
                                c.CardType == GiftCardType.StoreCredit &&
                                c.IsReloadable &&
                                c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted &&
                                string.Equals(c.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase) &&
                                (!c.ExpirationDate.HasValue || c.ExpirationDate.Value > DateTime.UtcNow) &&
                                ((isBuyersAccount && c.IssuedToCustomerId == existing.CustomerId) ||
                                 (!c.IssuedToCustomerId.HasValue &&
                                  !string.IsNullOrWhiteSpace(invoice.BillingAddress?.Email) &&
                                  string.Equals(c.RecipientEmail, invoice.BillingAddress.Email, StringComparison.OrdinalIgnoreCase))))
                            .OrderByDescending(c => c.IssuedToCustomerId == existing.CustomerId)
                            .ThenByDescending(c => c.DateCreated)
                            .FirstOrDefault();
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
                            return;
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
                                IssuedToCustomerId = isBuyersAccount ? existing.CustomerId : null,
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
                            return;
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

                // The credit is issued, so this no longer depends on the request
                await CompleteReturnAsync(
                    existing.Id,
                    effectiveReturnType,
                    restockingFee,
                    settledAmount,
                    paymentFactory.CalculateAmountInStoreCurrency(settledAmount, currencyCode, invoice.StoreCurrencyCode, invoice.PricingExchangeRate),
                    refundPaymentId: null,
                    creditedGiftCard?.Id,
                    parameters.ExchangeInvoiceId,
                    parameters.StaffNotes,
                    plan: null);

                settlementPersisted = true;
                updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
                }
                finally
                {
                    if (!settlementPersisted && creditedGiftCard == null)
                    {
                        using var releaseScope = efCoreScopeProvider.CreateScope();
                        await releaseScope.ExecuteWriteWithContextAsync(async db =>
                            await db.Returns
                                .Where(r => r.Id == existing.Id &&
                                            r.ConcurrencyStamp == settlementClaimStamp &&
                                            r.RefundPaymentId == null &&
                                            r.GiftCardId == null)
                                .ExecuteUpdateAsync(s => s
                                    .SetProperty(r => r.Status, oldStatus)
                                    .SetProperty(r => r.ConcurrencyStamp, Guid.NewGuid().ToString("N"))
                                    .SetProperty(r => r.DateUpdated, DateTime.UtcNow),
                                    CancellationToken.None));
                        releaseScope.Complete();
                    }
                }
            }, cancellationToken);

            if (updated == null)
            {
                return result;
            }
        }

        if (updated != null)
        {
            await PublishReturnNotificationsAsync(updated.StoreId, async ct =>
            {
                if (updated.Status == ReturnStatus.Completed)
                {
                    await notificationPublisher.PublishAsync(
                        new ReturnRefundedNotification(updated, settledAmount, createdRefundPayment, creditedGiftCard),
                        ct);
                }

                if (updated.Status != oldStatus)
                {
                    await notificationPublisher.PublishAsync(
                        new ReturnStatusChangedNotification(updated, oldStatus, updated.Status),
                        ct);
                }
            });
        }

        result.ResultObject = updated;
        return result;
    }

    /// <summary>
    /// Why the user may not settle this amount, or null. The limit counts the whole settlement of the return, however many
    /// payments it is divided over, so PaymentService does not check the refunds again: rounding each of them to the store
    /// currency could put their sum a cent above the whole.
    /// </summary>
    /// <param name="invoice">The invoice of the return.</param>
    /// <param name="amount">The whole settlement, also what was refunded before.</param>
    /// <param name="refunds">What was already refunded for this return.</param>
    /// <param name="unconfirmedElsewhere">What other returns may have refunded.</param>
    /// <param name="parameters">What staff asked for.</param>
    /// <param name="cancellationToken">Cancels the look-up.</param>
    private async Task<string?> GetRefundLimitErrorAsync(
        Invoice invoice,
        decimal amount,
        List<Payment> refunds,
        decimal unconfirmedElsewhere,
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken)
    {
        if (parameters.AuthorizingUser == null || refundAuthorizationService == null || amount <= refunds.Sum(r => Math.Abs(r.Amount)))
        {
            return null;
        }

        // Which kind of limit the user has decides what to count
        var decision = await AuthorizeAsync(0m, invoice.CurrencyCode);
        if (decision.IsAllowed)
        {
            decision = decision.EffectiveCap.EnforcePerInvoiceCumulative
                ? await AuthorizePerInvoiceAsync()
                : await AuthorizeAsync(amount, invoice.CurrencyCode);
        }

        return decision.IsAllowed ? null : decision.DenialReason ?? "You are not authorized to settle this amount.";

        // This limit already counts what was refunded, but not what may have been
        Task<RefundAuthorizationDecision> AuthorizePerInvoiceAsync()
        {
            var whole = paymentFactory.CalculateAmountInStoreCurrency(
                amount + unconfirmedElsewhere, invoice.CurrencyCode, invoice.StoreCurrencyCode, invoice.PricingExchangeRate);
            return whole.HasValue && refunds.All(r => r.AmountInStoreCurrency.HasValue)
                ? AuthorizeAsync(whole.Value - refunds.Sum(r => Math.Abs(r.AmountInStoreCurrency!.Value)), invoice.StoreCurrencyCode)
                : AuthorizeAsync(amount + unconfirmedElsewhere - refunds.Sum(r => Math.Abs(r.Amount)), invoice.CurrencyCode);
        }

        Task<RefundAuthorizationDecision> AuthorizeAsync(decimal requestedAmount, string currencyCode) =>
            refundAuthorizationService.AuthorizeInvoiceSettlementAsync(
                new AuthorizeInvoiceSettlementParameters
                {
                    User = parameters.AuthorizingUser,
                    InvoiceId = invoice.Id,
                    RequestedAmount = requestedAmount,
                    CurrencyCode = currencyCode
                },
                cancellationToken);
    }

    /// <inheritdoc cref="RefundAttemptLedger.GetNotMadeRefusal"/>
    private string? GetNotMadeRefusal(Return ret, int number, IUser? user)
    {
        var key = ReturnRefundPlans.GetIdempotencyKey(ret.Id, number);
        return RefundAttempts.GetOpen(ret.Invoice).FirstOrDefault(a => a.Key == key) is { } attempt
            ? RefundAttemptLedger.GetNotMadeRefusal(attempt, user, refundAuthorizationService)
            : null;
    }

    /// <summary>
    /// Why a refund that got no clear answer may not be sent again, or null. Only a gateway that recognises the request can
    /// be asked twice without paying twice.
    /// </summary>
    private async Task<string?> GetSendAgainErrorAsync(
        Return ret,
        ReturnRefundPlan plan,
        IReadOnlySet<int> alreadySent,
        CancellationToken cancellationToken)
    {
        var again = plan.Unconfirmed.Where(p => !p.IsManual && alreadySent.Contains(p.Number)).ToList();
        var allowed = await GetSafeToSendAgainAsync(ret, again, cancellationToken);
        return again.FirstOrDefault(p => !allowed.Contains(p.Number)) is { } part
            ? $"The payment gateway gave no clear answer about {currencyService.FormatAmount(part.Amount, ret.CurrencyCode)} to {DescribePayment(ret, part.PaymentId)}, and could pay it twice if it is asked again. Check there whether the refund was made, and record the answer here before you go on."
            : null;
    }

    /// <summary>
    /// The refunds that can be sent again with the same idempotency key without paying twice: the gateway must still know
    /// the key, and must get exactly the same request.
    /// </summary>
    private async Task<HashSet<int>> GetSafeToSendAgainAsync(
        Return ret,
        IReadOnlyList<ReturnRefundPart> parts,
        CancellationToken cancellationToken)
    {
        HashSet<int> safe = [];
        if (paymentProviderManager == null || parts.Count == 0)
        {
            return safe;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            ret.StoreId ?? ret.Invoice?.StoreId,
            multiStoreService,
            cancellationToken);
        using var entityStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        foreach (var part in parts.Where(p => p.Reason != null && DateTime.UtcNow - p.SentUtc < RefundAttempts.SendAgainWindow))
        {
            var alias = ret.Invoice?.Payments?.FirstOrDefault(p => p.Id == part.PaymentId)?.PaymentProviderAlias;
            if (!string.IsNullOrWhiteSpace(alias) &&
                await paymentProviderManager.GetProviderAsync(alias, requireEnabled: false, cancellationToken) is { Metadata.SupportsRefundIdempotency: true })
            {
                safe.Add(part.Number);
            }
        }

        return safe;
    }

    private void FillPreview(ReturnRefundPreviewDto preview, Return ret, IEnumerable<ReturnRefundPart> parts, HashSet<int> recordOnly)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService.GetCurrency(ret.CurrencyCode).Symbol;
        preview.Parts = parts
            .Where(p => p.Status is ReturnRefundPartStatus.Unconfirmed or ReturnRefundPartStatus.AwaitingManualPayment && !recordOnly.Contains(p.Number))
            .OrderBy(p => p.Number)
            .Select(p =>
            {
                var payment = ret.Invoice?.Payments?.FirstOrDefault(x => x.Id == p.PaymentId);
                return new ReturnRefundPreviewPartDto
                {
                    PaymentId = p.PaymentId,
                    PaymentMethod = payment?.PaymentMethod ?? payment?.PaymentProviderAlias,
                    PaymentTransactionId = payment?.TransactionId,
                    Amount = p.Amount,
                    FormattedAmount = currencyService.FormatWithSymbol(p.Amount, symbol),
                    IsManual = p.IsManual
                };
            })
            .ToList();
        preview.AutomaticAmount = preview.Parts.Where(p => !p.IsManual).Sum(p => p.Amount);
        preview.FormattedAutomaticAmount = currencyService.FormatWithSymbol(preview.AutomaticAmount, symbol);
        preview.ManualAmount = preview.Parts.Where(p => p.IsManual).Sum(p => p.Amount);
        preview.FormattedManualAmount = currencyService.FormatWithSymbol(preview.ManualAmount, symbol);
    }

    private async Task<(decimal Amount, Payment? Payment)> CompleteRefundAsync(
        Return ret,
        ReturnRefundPlan plan,
        ReturnType returnType,
        Guid? exchangeInvoiceId,
        string? staffNotes)
    {
        var refunds = plan.Refunded
            .Select(part => (ret.Invoice?.Payments ?? []).First(p => p.Id == part.RefundPaymentId))
            .OrderByDescending(p => Math.Abs(p.Amount))
            .ThenBy(p => p.DateCreated)
            .ToList();
        var amount = refunds.Sum(p => Math.Abs(p.Amount));
        var amountsInStoreCurrency = refunds
            .Select(p => p.AmountInStoreCurrency.HasValue
                ? Math.Abs(p.AmountInStoreCurrency.Value)
                : paymentFactory.CalculateAmountInStoreCurrency(
                    Math.Abs(p.Amount),
                    ret.CurrencyCode,
                    ret.Invoice!.StoreCurrencyCode,
                    ret.Invoice.PricingExchangeRate))
            .ToList();
        await CompleteReturnAsync(
            ret.Id,
            returnType,
            plan.RestockingFee,
            amount,
            amountsInStoreCurrency.All(a => a.HasValue) ? amountsInStoreCurrency.Sum() : null,
            refunds[0].Id,
            giftCardId: null,
            exchangeInvoiceId,
            staffNotes,
            plan);
        return (amount, refunds[0]);
    }

    /// <summary>
    /// Not cancellable: the money or the credit is already on its way.
    /// </summary>
    private async Task CompleteReturnAsync(
        Guid returnId,
        ReturnType returnType,
        decimal restockingFee,
        decimal amount,
        decimal? amountInStoreCurrency,
        Guid? refundPaymentId,
        Guid? giftCardId,
        Guid? exchangeInvoiceId,
        string? staffNotes,
        ReturnRefundPlan? plan)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.Returns.FirstOrDefaultAsync(r => r.Id == returnId, CancellationToken.None);
            if (tracked == null)
            {
                return false;
            }

            var now = DateTime.UtcNow;
            tracked.ReturnType = returnType;
            tracked.RestockingFee = restockingFee;
            tracked.RefundAmount = amount;
            tracked.RefundAmountInStoreCurrency = amountInStoreCurrency;
            tracked.RefundPaymentId = refundPaymentId;
            tracked.GiftCardId = giftCardId;
            tracked.ExchangeInvoiceId = exchangeInvoiceId ?? tracked.ExchangeInvoiceId;
            tracked.StaffNotes = staffNotes != null ? TrimToMax(staffNotes, 2000) : tracked.StaffNotes;
            if (plan != null)
            {
                tracked.ExtendedData = ReturnRefundPlans.Write(tracked, plan);
            }

            if (giftCardId != null)
            {
                StoreCreditTaxReturn.Mark(tracked);
            }

            tracked.Status = ReturnStatus.Completed;
            tracked.DateCompleted = now;
            tracked.DateUpdated = now;
            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        });
        scope.Complete();
    }

    /// <summary>
    /// Keeps the return open for a repeat. When nothing was refunded and nothing is in doubt, it is received again, as if
    /// the refund was never tried.
    /// </summary>
    private async Task SaveUnfinishedRefundAsync(
        Return ret,
        ReturnRefundPlan plan,
        ReturnType returnType,
        ProcessReturnRefundParameters parameters)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.Returns.FirstOrDefaultAsync(r => r.Id == ret.Id, CancellationToken.None);
            if (tracked == null)
            {
                return false;
            }

            if (plan.IsStarted)
            {
                tracked.Status = ReturnStatus.Processing;
                tracked.ReturnType = returnType;
                tracked.ExchangeInvoiceId = parameters.ExchangeInvoiceId ?? tracked.ExchangeInvoiceId;
                tracked.StaffNotes = parameters.StaffNotes != null ? TrimToMax(parameters.StaffNotes, 2000) : tracked.StaffNotes;
            }
            else
            {
                tracked.Status = ReturnStatus.Received;
            }

            tracked.ExtendedData = ReturnRefundPlans.Write(tracked, plan);
            tracked.DateUpdated = DateTime.UtcNow;
            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        });
        scope.Complete();
    }

    private List<string> DescribeUnfinishedRefund(
        Return ret,
        ReturnRefundPlan plan,
        Dictionary<int, (string Message, bool IsOutcomeUnknown)> failures)
    {
        if (!plan.IsStarted)
        {
            return failures.Count > 0 ? failures.Values.Select(f => f.Message).Distinct().ToList() : ["Refund processing failed."];
        }

        // One message, because the Backoffice shows only the first
        var refunded = plan.Refunded.Sum(p => p.Amount);
        List<string> sentences = [$"The refund is not finished: {Format(refunded)} of {Format(plan.Amount)} was refunded."];
        foreach (var part in plan.Unconfirmed)
        {
            sentences.Add(
                $"The payment gateway gave no clear answer about {Format(part.Amount)} to {DescribePayment(ret, part.PaymentId)}: check there whether it was refunded before you go on.");
        }

        foreach (var part in plan.AwaitingManualPayment)
        {
            sentences.Add(
                $"No gateway can refund {Format(part.Amount)} to {DescribePayment(ret, part.PaymentId)}: pay it back by hand, and confirm that here to finish the return.");
        }

        var open = plan.Amount - plan.CommittedAmount - plan.AwaitingManualPayment.Sum(p => p.Amount);
        if (open > 0m)
        {
            sentences.Add($"{Format(open)} still has to be refunded.");
        }

        sentences.AddRange(failures.Values.Select(f => f.Message).Distinct());
        return [string.Join(" ", sentences)];

        string Format(decimal amount) => currencyService.FormatAmount(amount, ret.CurrencyCode);
    }

    private static string DescribePayment(Return ret, Guid paymentId)
    {
        var payment = ret.Invoice?.Payments?.FirstOrDefault(p => p.Id == paymentId);
        var name = payment?.PaymentMethod ?? payment?.PaymentProviderAlias ?? "the payment";
        return string.IsNullOrWhiteSpace(payment?.TransactionId) ? name : $"{name} ({payment.TransactionId})";
    }

    private async Task<List<Return>> LoadInvoiceReturnsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var returns = await scope.ExecuteWithContextAsync(async db =>
            await db.Returns.AsNoTracking().Where(r => r.InvoiceId == invoiceId).ToListAsync(cancellationToken));
        scope.Complete();
        return returns;
    }

    private async Task<GiftCardTransaction?> LoadStoreCreditAsync(Guid returnId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var credit = await scope.ExecuteWithContextAsync(async db =>
            await db.GiftCardTransactions
                .AsNoTracking()
                .Include(t => t.GiftCard)
                .Where(t => t.ReturnId == returnId &&
                            (t.TransactionType == GiftCardTransactionType.Refund ||
                             t.TransactionType == GiftCardTransactionType.Activation))
                .OrderByDescending(t => t.DateCreated)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return credit;
    }

    public async Task<ReturnRefundProgress?> GetRefundProgressAsync(Guid returnId, CancellationToken cancellationToken = default)
    {
        var ret = await LoadHydratedReturnAsync(returnId, cancellationToken);
        if (ret == null)
        {
            return null;
        }

        var returns = await LoadInvoiceReturnsAsync(ret.InvoiceId, cancellationToken);
        var plan = ReturnRefundPlans.Load(ret, ret.Invoice?.Payments ?? [], returns.Where(r => r.Id != ret.Id));
        return new ReturnRefundProgress(
            plan is { IsStarted: true } ? plan.Amount : null,
            plan?.Refunded.Sum(p => p.Amount) ?? 0m,
            HasUnconfirmedRefund(ret, plan));
    }

    /// <summary>
    /// Whether staff still have to find out what became of a refund. Not when an older version left it behind and all money
    /// of the order went back since: then no answer changes what the customer has.
    /// </summary>
    private bool HasUnconfirmedRefund(Return ret, ReturnRefundPlan? plan)
    {
        if (plan != null || !ReturnRefundPlans.HasUnconfirmed(ret, plan))
        {
            return ReturnRefundPlans.HasUnconfirmed(ret, plan);
        }

        var payments = ret.Invoice?.Payments?.ToList() ?? [];
        var captured = payments
            .Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true, CaptureStatus: PaymentCaptureStatus.Captured })
            .ToList();
        return captured.Count == 0 || captured.Any(payment => currencyService.Round(
            payment.Amount - payments.Where(p => p.ParentPaymentId == payment.Id && p.PaymentSuccess).Sum(p => Math.Abs(p.Amount)),
            payment.CurrencyCode) > 0m);
    }

    /// <summary>
    /// Why the money of this return keeps it from being cancelled, or null.
    /// </summary>
    private async Task<string?> GetCancelErrorAsync(
        Return ret,
        CancelReturnParameters parameters,
        CancellationToken cancellationToken)
    {
        var returns = await LoadInvoiceReturnsAsync(ret.InvoiceId, cancellationToken);
        var plan = ReturnRefundPlans.Load(ret, ret.Invoice?.Payments ?? [], returns.Where(r => r.Id != ret.Id));
        var refunded = plan?.Refunded.Sum(p => p.Amount) ?? 0m;
        if (refunded > 0m)
        {
            var amount = currencyService.FormatAmount(refunded, ret.CurrencyCode);
            return $"This return cannot be cancelled, because {amount} was already refunded for it. Process the refund again to refund the rest, or set the refund amount to {amount} to finish the return.";
        }

        if (await LoadStoreCreditAsync(ret.Id, cancellationToken) != null)
        {
            return "This return cannot be cancelled, because store credit was already issued for it. Process the store credit again to finish the return.";
        }

        if (IsActiveSettlementClaim(ret.ConcurrencyStamp, ret.DateUpdated, DateTime.UtcNow))
        {
            return "This return cannot be cancelled while its refund is being processed. Please wait a moment and reload.";
        }

        const string staleAnswer =
            "The return was not cancelled, because its refunds have changed since you checked them. Check the refunds of the return again, and then try again.";
        var statedNotMade = parameters.RefundsNotMade.Where(number => !ReturnRefundPlans.IsKnownNotMade(ret, number)).ToHashSet();
        if (!HasUnconfirmedRefund(ret, plan))
        {
            return statedNotMade.Count > 0 && !ReturnRefundPlans.HasUnconfirmed(ret, plan) ? staleAnswer : null;
        }

        var unconfirmed = plan?.Unconfirmed.ToList() ?? [];
        if (statedNotMade.Count > 0)
        {
            // An older version sent only one refund. It has no plan.
            if (!statedNotMade.SetEquals(plan == null ? [1] : unconfirmed.Select(p => p.Number)))
            {
                return staleAnswer;
            }

            if (statedNotMade.Select(number => GetNotMadeRefusal(ret, number, parameters.AuthorizingUser)).FirstOrDefault(r => r != null) is { } refusal)
            {
                return refusal;
            }

            logger.LogWarning(
                "{CancelledBy} stated that refunds {Numbers} of return {ReturnId} were not made at the gateway",
                parameters.CancelledBy, parameters.RefundsNotMade, ret.Id);
            return null;
        }

        var details = unconfirmed.Count > 0
            ? string.Join(", ", unconfirmed.Select(p => $"{currencyService.FormatAmount(p.Amount, ret.CurrencyCode)} to {DescribePayment(ret, p.PaymentId)}"))
            : currencyService.FormatAmount(ret.RefundAmount, ret.CurrencyCode);
        return $"This return cannot be cancelled yet, because its refund got no clear answer from the payment gateway: {details}. Check there first, and confirm that the refund was not made.";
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

            if ((existing.LineItems ?? []).Any(li => li.QuantityRestocked > 0))
            {
                result.AddErrorMessage("Cannot cancel a return after items have been restocked to inventory.");
                return result;
            }

            if (parameters.IsCustomerSelfService &&
                existing.Status is not (ReturnStatus.Requested or ReturnStatus.Pending or ReturnStatus.Approved))
            {
                result.AddErrorMessage("This return can no longer be cancelled because it is already in transit or received.");
                return result;
            }

            if (await GetCancelErrorAsync(existing, parameters, cancellationToken) is { } moneyError)
            {
                result.AddErrorMessage(moneyError);
                return result;
            }

            oldStatus = existing.Status;

            var statusChanging = new ReturnStatusChangingNotification(existing, oldStatus, ReturnStatus.Cancelled, normalizedReason);
            if (await notificationPublisher.PublishCancelableAsync(statusChanging, cancellationToken))
            {
                result.AddErrorMessage(statusChanging.CancelReason ?? "Return cancellation was cancelled.");
                return result;
            }

            // Not part of saving the return: when that fails, the statement of staff about the refund still stands
            if (parameters.RefundsNotMade.Count > 0)
            {
                await _refundLedger.CloseAsNotMadeAsync(
                    existing.InvoiceId,
                    parameters.RefundsNotMade.Select(number => ReturnRefundPlans.GetIdempotencyKey(existing.Id, number)).ToList(),
                    parameters.CancelledBy);
            }

            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
                var saved = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Returns
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .Include(r => r.LineItems)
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

                    if ((tracked.LineItems ?? []).Any(li => li.QuantityRestocked > 0))
                    {
                        result.AddErrorMessage("Cannot cancel a return after items have been restocked to inventory.");
                        return false;
                    }

                    if (parameters.IsCustomerSelfService &&
                        tracked.Status is not (ReturnStatus.Requested or ReturnStatus.Pending or ReturnStatus.Approved))
                    {
                        result.AddErrorMessage("This return can no longer be cancelled because it is already in transit or received.");
                        return false;
                    }

                    // A refund may have started on another server since the check above
                    if (tracked.Status != existing.Status ||
                        tracked.ConcurrencyStamp != existing.ConcurrencyStamp ||
                        IsActiveSettlementClaim(tracked.ConcurrencyStamp, tracked.DateUpdated, DateTime.UtcNow))
                    {
                        result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    tracked.Status = ReturnStatus.Cancelled;
                    tracked.ExtendedData = ReturnRefundPlans.WriteCancelled(tracked);

                    tracked.CancellationReason = normalizedReason;
                    tracked.DateCancelled = now;
                    tracked.DateUpdated = now;
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
            }

            updated = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
            var refundedElsewhere = ReturnRefundPlans.GetRefundedElsewhere(
                existing.DateRequested,
                existing.Invoice?.Payments ?? [],
                await LoadInvoiceReturnsAsync(existing.InvoiceId, CancellationToken.None));
            if (refundedElsewhere > 0m && !parameters.IsCustomerSelfService)
            {
                result.AddWarningMessage(
                    $"The return is cancelled, but {currencyService.FormatAmount(refundedElsewhere, existing.CurrencyCode)} was refunded on this order outside the return after it was requested. That refund stays.");
            }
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

    public async Task<CrudResult<Return>> UpdateReturnNotesAsync(
        UpdateReturnNotesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Return>();

        using (await AcquireReturnLockAsync(parameters.ReturnId, cancellationToken))
        {
            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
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

                    tracked.StaffNotes = TrimToMax(parameters.StaffNotes, 2000);
                    tracked.DateUpdated = DateTime.UtcNow;
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                if (!saved)
                {
                    return result;
                }

                writeScope.Complete();
            }
            catch (DbUpdateConcurrencyException)
            {
                result.AddErrorMessage("This return was modified by another user or process. Please reload and try again.");
                return result;
            }

            result.ResultObject = await LoadHydratedReturnAsync(parameters.ReturnId, CancellationToken.None);
            return result;
        }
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

            if (parameters.Statuses is { Count: > 0 })
            {
                var statusList = parameters.Statuses.Distinct().ToList();
                query = query.Where(r => statusList.Contains(r.Status));
            }
            else if (parameters.Status.HasValue)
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

            if (parameters.ExcludedInvoiceIds is { Count: > 0 } excludedInvoiceIds)
            {
                query = query.Where(r => !excludedInvoiceIds.Contains(r.InvoiceId));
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
                var lowered = parameters.Search.Trim().ToLowerInvariant();
                if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(r =>
                        r.RmaNumber.ToLower().Contains(lowered) ||
                        (r.TrackingNumber != null && r.TrackingNumber.ToLower().Contains(lowered)) ||
                        (r.Invoice != null &&
                         (r.Invoice.InvoiceNumber.ToLower().Contains(lowered) ||
                          (r.Invoice.BillingAddress.Name != null && r.Invoice.BillingAddress.Name.ToLower().Contains(lowered)) ||
                          (r.Invoice.BillingAddress.Email != null && r.Invoice.BillingAddress.Email.ToLower().Contains(lowered)))));
                }
                else
                {
                    query = query.Where(r =>
                        r.RmaNumber.ToLower().Contains(lowered) ||
                        (r.TrackingNumber != null && r.TrackingNumber.ToLower().Contains(lowered)) ||
                        (r.Invoice != null && r.Invoice.InvoiceNumber.ToLower().Contains(lowered)));
                }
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
                .Skip(PagingHelper.GetSkip(page, pageSize))
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return new PaginatedList<Return>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    public async Task<ReturnSummaryStats> GetReturnStatsAsync(CancellationToken cancellationToken = default)
    {
        var storeCurrencyCode = "USD";
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                storeCurrencyCode = runtime.Merchello.StoreCurrencyCode;
            }
        }

        var storeCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;

        List<(Guid? StoreId, ReturnStatus Status, decimal RefundAmount, decimal? RefundAmountInStoreCurrency, decimal RestockingFee, string CurrencyCode, string? InvoiceStoreCurrencyCode, decimal? PricingExchangeRate)> rows;
        Dictionary<Guid, string?> storeCurrencies;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (rows, storeCurrencies) = await scope.ExecuteWithContextAsync(async db =>
            {
                var returnRows = await db.Returns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Select(r => new
                    {
                        StoreId = r.StoreId ?? (r.Invoice != null ? r.Invoice.StoreId : null),
                        r.Status,
                        r.RefundAmount,
                        r.RefundAmountInStoreCurrency,
                        r.RestockingFee,
                        r.CurrencyCode,
                        InvoiceStoreCurrencyCode = r.Invoice != null ? r.Invoice.StoreCurrencyCode : null,
                        PricingExchangeRate = r.Invoice != null ? r.Invoice.PricingExchangeRate : null
                    })
                    .ToListAsync(cancellationToken);

                var currencyLookup = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => !string.IsNullOrEmpty(s.StoreCurrencyCode))
                    .ToDictionaryAsync(s => s.Id, s => s.StoreCurrencyCode, cancellationToken);

                return (
                    returnRows.Select(r => (r.StoreId, r.Status, r.RefundAmount, r.RefundAmountInStoreCurrency, r.RestockingFee, r.CurrencyCode, r.InvoiceStoreCurrencyCode, r.PricingExchangeRate)).ToList(),
                    currencyLookup);
            });
            scope.Complete();
        }

        var stats = new ReturnSummaryStats
        {
            TotalCount = rows.Count,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeCurrencySymbol
        };

        var completedSourceCurrencies = rows
            .Where(r => r.Status == ReturnStatus.Completed)
            .SelectMany(r => new[]
            {
                r.InvoiceStoreCurrencyCode,
                r.StoreId.HasValue && storeCurrencies.TryGetValue(r.StoreId.Value, out var sc) ? sc : null,
                r.CurrencyCode
            })
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fx = await ReportingCurrencyConverter.CreateAsync(
            exchangeRateCache,
            currencyService,
            completedSourceCurrencies,
            storeCurrencyCode,
            cancellationToken);

        decimal totalRefunded = 0m;
        decimal totalRestocking = 0m;

        foreach (var row in rows)
        {
            switch (row.Status)
            {
                case ReturnStatus.Requested:
                case ReturnStatus.Pending:
                    stats.RequestedCount++;
                    stats.OpenCount++;
                    break;
                case ReturnStatus.Approved:
                    stats.ApprovedCount++;
                    stats.OpenCount++;
                    break;
                case ReturnStatus.InTransit:
                    stats.InTransitCount++;
                    stats.OpenCount++;
                    break;
                case ReturnStatus.Received:
                case ReturnStatus.Processing:
                    stats.ReceivedCount++;
                    stats.OpenCount++;
                    break;
                case ReturnStatus.Completed:
                    stats.CompletedCount++;

                    var rowStoreCurrency = !string.IsNullOrWhiteSpace(row.InvoiceStoreCurrencyCode)
                        ? row.InvoiceStoreCurrencyCode!
                        : (row.StoreId.HasValue && storeCurrencies.TryGetValue(row.StoreId.Value, out var mappedCurrency) && !string.IsNullOrWhiteSpace(mappedCurrency)
                            ? mappedCurrency
                            : storeCurrencyCode);

                    var refundSourceAmount = row.RefundAmountInStoreCurrency
                        ?? paymentFactory.CalculateAmountInStoreCurrency(
                            row.RefundAmount,
                            row.CurrencyCode,
                            rowStoreCurrency,
                            row.PricingExchangeRate);
                    var refundSourceCurrency = refundSourceAmount.HasValue ? rowStoreCurrency : row.CurrencyCode;
                    var convertedRefund = fx.Convert(refundSourceAmount ?? row.RefundAmount, refundSourceCurrency);
                    if (convertedRefund.HasValue)
                    {
                        totalRefunded += convertedRefund.Value;
                    }
                    else
                    {
                        fx.RecordSkipped(refundSourceCurrency, storeCurrencyCode, refundSourceAmount ?? row.RefundAmount);
                    }

                    var feeInRowStore = paymentFactory.CalculateAmountInStoreCurrency(
                        row.RestockingFee,
                        row.CurrencyCode,
                        rowStoreCurrency,
                        row.PricingExchangeRate);
                    var feeSourceCurrency = feeInRowStore.HasValue ? rowStoreCurrency : row.CurrencyCode;
                    var convertedFee = fx.Convert(feeInRowStore ?? row.RestockingFee, feeSourceCurrency);
                    if (convertedFee.HasValue)
                    {
                        totalRestocking += convertedFee.Value;
                    }
                    else
                    {
                        fx.RecordSkipped(feeSourceCurrency, storeCurrencyCode, feeInRowStore ?? row.RestockingFee);
                    }

                    break;
                case ReturnStatus.Rejected:
                    stats.RejectedCount++;
                    break;
                case ReturnStatus.Cancelled:
                    stats.CancelledCount++;
                    break;
            }
        }

        fx.LogSkipped(logger, nameof(GetReturnStatsAsync));

        stats.TotalRefundedInStoreCurrency = currencyService.Round(totalRefunded, storeCurrencyCode);
        stats.TotalRestockingFeesInStoreCurrency = currencyService.Round(totalRestocking, storeCurrencyCode);
        return stats;
    }

    public async Task<ReturnDetailDto> BuildReturnDetailDtoAsync(
        Return ret,
        CancellationToken cancellationToken = default)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService.GetCurrency(ret.CurrencyCode).Symbol;
        var storeCurrencyCode = ret.Invoice?.StoreCurrencyCode ?? ret.CurrencyCode;
        var storeSymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;
        var items = ret.LineItems ?? [];

        // Load auxiliary metadata (exchange invoice number, warehouse names, store name, prior store credit total) in one short read scope
        string? exchangeInvoiceNumber = null;
        string? storeName = null;
        Dictionary<Guid, string> warehouseNames = [];
        List<Return> invoiceReturns = [];

        var warehouseIds = items
            .Where(li => li.WarehouseId.HasValue && li.WarehouseId.Value != Guid.Empty)
            .Select(li => li.WarehouseId!.Value)
            .Distinct()
            .ToList();

        using (var metaScope = efCoreScopeProvider.CreateScope())
        {
            (exchangeInvoiceNumber, storeName, warehouseNames, invoiceReturns) = await metaScope.ExecuteWithContextAsync(async db =>
            {
                string? exInvNum = null;
                if (ret.ExchangeInvoiceId.HasValue)
                {
                    exInvNum = await db.Invoices
                        .AsNoTracking()
                        .Where(i => i.Id == ret.ExchangeInvoiceId.Value)
                        .Select(i => i.InvoiceNumber)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                string? stName = null;
                if (ret.StoreId.HasValue)
                {
                    stName = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == ret.StoreId.Value)
                        .Select(s => s.DisplayName)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                var whMap = warehouseIds.Count > 0
                    ? await db.Warehouses
                        .AsNoTracking()
                        .Where(w => warehouseIds.Contains(w.Id))
                        .ToDictionaryAsync(w => w.Id, w => w.Name ?? string.Empty, cancellationToken)
                    : new Dictionary<Guid, string>();

                var returns = await db.Returns
                    .AsNoTracking()
                    .Where(r => r.InvoiceId == ret.InvoiceId)
                    .ToListAsync(cancellationToken);

                return (exInvNum, stName, whMap, returns);
            });
            metaScope.Complete();
        }

        List<Payment> invoicePayments = [.. ret.Invoice?.Payments ?? []];
        var priorStoreCreditSettled = currencyService.Round(
            invoiceReturns
                .Where(r => r is { Status: ReturnStatus.Completed, GiftCardId: not null, RefundPaymentId: null })
                .Sum(r => r.RefundAmount),
            ret.CurrencyCode);
        var unconfirmedByPayment = ReturnRefundPlans.GetUnconfirmedByPayment(invoicePayments, invoiceReturns, ret.Invoice);
        var unavailable = priorStoreCreditSettled + unconfirmedByPayment.Values.Sum();
        var plan = ReturnRefundPlans.Load(ret, invoicePayments, invoiceReturns.Where(r => r.Id != ret.Id));
        var refundedAmount = plan?.Refunded.Sum(p => p.Amount) ?? 0m;
        var hasUnconfirmedRefund = ret.Status == ReturnStatus.Processing && HasUnconfirmedRefund(ret, plan);
        var openRefundAmount = ret.Status == ReturnStatus.Processing && plan is { IsStarted: true }
            ? plan.Amount - refundedAmount
            : 0m;
        var manualAmountDue = ret.Status == ReturnStatus.Processing ? plan?.AwaitingManualPayment.Sum(p => p.Amount) ?? 0m : 0m;
        var safeToSendAgain = await GetSafeToSendAgainAsync(ret, plan?.Unconfirmed.ToList() ?? [], cancellationToken);
        var refundedElsewhere = ReturnRefundPlans.GetRefundedElsewhere(ret.DateRequested, invoicePayments, invoiceReturns);

        // Establish the return's entity store scope before resolving store-scoped providers, gift cards, or store settings
        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            ret.StoreId ?? ret.Invoice?.StoreId,
            multiStoreService,
            cancellationToken);

        string? giftCardMaskedCode = null;
        var refundablePayments = new List<ReturnRefundablePaymentDto>();
        var customerStoreCreditCards = new List<ReturnCustomerGiftCardDto>();
        var returnsSettings = new MerchelloStoreReturnsSettings();

        using (storeContext.BeginResolvedStoreScope(storeScopeTarget))
        {
            returnsSettings = await ResolveStoreReturnsSettingsAsync(cancellationToken);

            if (ret.GiftCardId.HasValue)
            {
                var card = await giftCardService.GetGiftCardAsync(ret.GiftCardId.Value, cancellationToken);
                if (card != null)
                {
                    giftCardMaskedCode = giftCardService.MaskCode(card.Code);
                }
            }

            if (ret.Status is ReturnStatus.Received or ReturnStatus.Processing && !ret.RefundPaymentId.HasValue && !ret.GiftCardId.HasValue)
            {
                var customerCards = await giftCardService.GetGiftCardsForCustomerAsync(
                    ret.CustomerId,
                    ret.Invoice?.BillingAddress?.Email,
                    cancellationToken);
                var isBuyersAccount = await IsBuyersAccountAsync(ret.Invoice, cancellationToken);

                customerStoreCreditCards = customerCards
                    .Where(c =>
                        c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted &&
                        string.Equals(c.CurrencyCode, ret.CurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                        (!c.ExpirationDate.HasValue || c.ExpirationDate.Value > DateTime.UtcNow) &&
                        ((isBuyersAccount && c.IssuedToCustomerId == ret.CustomerId) ||
                         (!c.IssuedToCustomerId.HasValue &&
                          !string.IsNullOrWhiteSpace(ret.Invoice?.BillingAddress?.Email) &&
                          string.Equals(c.RecipientEmail, ret.Invoice.BillingAddress.Email, StringComparison.OrdinalIgnoreCase))))
                    .OrderByDescending(c => c.IssuedToCustomerId == ret.CustomerId)
                    .ThenByDescending(c => c.CardType == GiftCardType.StoreCredit)
                    .ThenByDescending(c => c.IsReloadable)
                    .ThenByDescending(c => c.DateCreated)
                    .Select(c => new ReturnCustomerGiftCardDto
                    {
                        Id = c.Id,
                        MaskedCode = giftCardService.MaskCode(c.Code),
                        CurrentBalance = c.CurrentBalance,
                        FormattedBalance = currencyService.FormatWithSymbol(c.CurrentBalance, symbol),
                        CurrencyCode = c.CurrencyCode,
                        Status = c.Status,
                        CardType = c.CardType,
                        IsReloadable = c.IsReloadable
                    })
                    .ToList();
            }

            var paymentsForDetail = ret.Invoice?.Payments ?? [];
            var detailPaymentStatus = ret.Invoice != null
                ? paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = paymentsForDetail,
                    InvoiceTotal = ret.Invoice.Total,
                    CurrencyCode = ret.Invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = ret.Invoice.TotalInStoreCurrency,
                    StoreCurrencyCode = ret.Invoice.StoreCurrencyCode
                })
                : null;
            var detailRemainingUnsettled = currencyService.Round(
                Math.Max(0m, (detailPaymentStatus?.NetPayment ?? 0m) - unavailable),
                ret.CurrencyCode);

            foreach (var payment in paymentsForDetail
                .Where(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess && p.CaptureStatus == PaymentCaptureStatus.Captured))
            {
                var remaining = Math.Min(
                    payment.GetRemainingRefundableAmount(currencyService) - unconfirmedByPayment.GetValueOrDefault(payment.Id),
                    detailRemainingUnsettled);
                if (remaining <= 0m)
                {
                    continue;
                }

                var supportsAuto = false;
                var supportsPartial = true;
                if (paymentProviderManager != null && !string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
                {
                    var provider = await paymentProviderManager.GetProviderAsync(payment.PaymentProviderAlias, requireEnabled: false, cancellationToken);
                    if (provider != null)
                    {
                        supportsAuto = provider.Metadata.SupportsRefunds;
                        supportsPartial = provider.Metadata.SupportsPartialRefunds;
                    }
                }

                refundablePayments.Add(new ReturnRefundablePaymentDto
                {
                    PaymentId = payment.Id,
                    ProviderAlias = payment.PaymentProviderAlias,
                    PaymentMethod = payment.PaymentMethod,
                    TransactionId = payment.TransactionId,
                    OriginalAmount = payment.Amount,
                    RefundableAmount = remaining,
                    FormattedRefundableAmount = currencyService.FormatWithSymbol(remaining, symbol),
                    CurrencyCode = payment.CurrencyCode,
                    SupportsAutomaticRefund = supportsAuto,
                    SupportsPartialRefunds = supportsPartial,
                    DateCreated = payment.DateCreated
                });
            }
        }

        var payments = ret.Invoice?.Payments ?? [];
        var paymentStatusDetails = ret.Invoice != null
            ? paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = ret.Invoice.Total,
                CurrencyCode = ret.Invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = ret.Invoice.TotalInStoreCurrency,
                StoreCurrencyCode = ret.Invoice.StoreCurrencyCode
            })
            : null;
        var remainingUnsettled = currencyService.Round(
            Math.Max(0m, (paymentStatusDetails?.NetPayment ?? 0m) - unavailable),
            ret.CurrencyCode);
        var isBlockedByChargebackOrDispute = paymentStatusDetails != null &&
            (paymentStatusDetails.Status == InvoicePaymentStatus.ChargedBack ||
             paymentStatusDetails.TotalChargedBack > 0m ||
             paymentStatusDetails.HasActiveDispute);

        var shippedLineItemIds = GetShippedLineItemIds(ret.Invoice);
        var hasRestockedItems = items.Any(li => li.QuantityRestocked > 0);
        var canRestockAny = ret.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed &&
            items.Any(li =>
                li.ShouldRestock &&
                li.Condition.IsResellable() &&
                li.ProductId.HasValue &&
                li.QuantityReceived > li.QuantityRestocked &&
                shippedLineItemIds.Contains(li.OriginalLineItemId));

        return new ReturnDetailDto
        {
            Id = ret.Id,
            StoreId = ret.StoreId,
            StoreName = storeName,
            InvoiceId = ret.InvoiceId,
            InvoiceNumber = ret.Invoice?.InvoiceNumber ?? string.Empty,
            OrderId = ret.OrderId,
            CustomerId = ret.CustomerId,
            CustomerName = ret.Invoice?.BillingAddress?.Name,
            CustomerEmail = ret.Invoice?.BillingAddress?.Email,
            RmaNumber = ret.RmaNumber,
            Status = ret.Status,
            StatusLabel = ret.Status.GetStatusLabel(),
            StatusCssClass = ret.Status.GetStatusCssClass(),
            ReturnType = ret.ReturnType,
            ReturnTypeLabel = ret.ReturnType.GetReturnTypeLabel(),
            CustomerNotes = ret.CustomerNotes,
            StaffNotes = ret.StaffNotes,
            ApprovedBy = ret.ApprovedBy,
            RejectionReason = ret.RejectionReason,
            CancellationReason = ret.CancellationReason,
            Carrier = ret.Carrier,
            TrackingNumber = ret.TrackingNumber,
            RefundAmount = ret.RefundAmount,
            FormattedRefundAmount = currencyService.FormatWithSymbol(ret.RefundAmount, symbol),
            RestockingFee = ret.RestockingFee,
            FormattedRestockingFee = currencyService.FormatWithSymbol(ret.RestockingFee, symbol),
            CurrencyCode = ret.CurrencyCode,
            CurrencySymbol = symbol,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeSymbol,
            PricingExchangeRate = ret.Invoice?.PricingExchangeRate,
            RefundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency,
            FormattedRefundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency.HasValue
                ? currencyService.FormatWithSymbol(ret.RefundAmountInStoreCurrency.Value, storeSymbol)
                : null,
            PricesIncludeTax = ret.Invoice?.PricesIncludeTax ?? false,
            RefundPaymentId = ret.RefundPaymentId,
            RefundTransactionId = ret.RefundPayment?.TransactionId,
            GiftCardId = ret.GiftCardId,
            GiftCardMaskedCode = giftCardMaskedCode,
            ExchangeInvoiceId = ret.ExchangeInvoiceId,
            ExchangeInvoiceNumber = exchangeInvoiceNumber,
            DefaultRestockingFeePercentage = returnsSettings.DefaultRestockingFeePercentage,
            AutoRestockResellableByDefault = returnsSettings.AutoRestockResellableByDefault,
            RemainingUnsettledInvoiceAmount = remainingUnsettled,
            FormattedRemainingUnsettledInvoiceAmount = currencyService.FormatWithSymbol(remainingUnsettled, symbol),
            ItemCount = ret.GetRequestedItemCount(),
            DateRequested = ret.DateRequested,
            DateApproved = ret.DateApproved,
            DateRejected = ret.DateRejected,
            DateInTransit = ret.DateInTransit,
            DateReceived = ret.DateReceived,
            DateCompleted = ret.DateCompleted,
            DateCancelled = ret.DateCancelled,
            CanApprove = ret.Status is ReturnStatus.Requested or ReturnStatus.Pending,
            CanReject = ret.Status is ReturnStatus.Requested or ReturnStatus.Pending,
            CanMarkInTransit = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit,
            CanReceive = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit,
            CanRestock = canRestockAny,
            CanRefund = ret.Status is ReturnStatus.Received or ReturnStatus.Processing &&
                        !ret.RefundPaymentId.HasValue &&
                        !ret.GiftCardId.HasValue &&
                        !isBlockedByChargebackOrDispute,
            CanCancel = ret.Status is not (ReturnStatus.Completed or ReturnStatus.Rejected or ReturnStatus.Cancelled) &&
                        !hasRestockedItems &&
                        refundedAmount <= 0m,
            Refunds = BuildRefundDtos(ret, plan, hasUnconfirmedRefund, safeToSendAgain, symbol),
            RefundedAmount = refundedAmount,
            FormattedRefundedAmount = currencyService.FormatWithSymbol(refundedAmount, symbol),
            OpenRefundAmount = openRefundAmount,
            FormattedOpenRefundAmount = currencyService.FormatWithSymbol(openRefundAmount, symbol),
            HasUnconfirmedRefund = hasUnconfirmedRefund,
            ManualAmountDue = manualAmountDue,
            FormattedManualAmountDue = currencyService.FormatWithSymbol(manualAmountDue, symbol),
            RefundedElsewhereAmount = refundedElsewhere,
            FormattedRefundedElsewhereAmount = currencyService.FormatWithSymbol(refundedElsewhere, symbol),
            LineItems = items.Select(li =>
            {
                var isShipped = shippedLineItemIds.Contains(li.OriginalLineItemId);
                return new ReturnLineItemDto
                {
                    Id = li.Id,
                    OriginalLineItemId = li.OriginalLineItemId,
                    ProductId = li.ProductId,
                    WarehouseId = li.WarehouseId,
                    WarehouseName = li.WarehouseId.HasValue && warehouseNames.TryGetValue(li.WarehouseId.Value, out var whName)
                        ? whName
                        : null,
                    Sku = li.Sku,
                    Name = li.Name,
                    QuantityRequested = li.QuantityRequested,
                    QuantityReceived = li.QuantityReceived,
                    QuantityRestocked = li.QuantityRestocked,
                    UnitPrice = li.UnitPrice,
                    FormattedUnitPrice = currencyService.FormatWithSymbol(li.UnitPrice, symbol),
                    RefundAmount = li.RefundAmount,
                    FormattedRefundAmount = currencyService.FormatWithSymbol(li.RefundAmount, symbol),
                    ReturnReasonId = li.ReturnReasonId,
                    ReturnReasonName = li.ReturnReason?.Name,
                    CustomerComments = li.CustomerComments,
                    Condition = li.Condition,
                    ConditionLabel = li.Condition.GetConditionLabel(),
                    ShouldRestock = li.ShouldRestock,
                    IsOrderShipped = isShipped,
                    CanRestock = ret.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed &&
                                 li.ShouldRestock &&
                                 li.Condition.IsResellable() &&
                                 li.ProductId.HasValue &&
                                 isShipped &&
                                 li.QuantityReceived > li.QuantityRestocked
                };
            }).ToList(),
            RefundablePayments = refundablePayments,
            CustomerStoreCreditCards = customerStoreCreditCards
        };
    }

    private List<ReturnRefundDto> BuildRefundDtos(Return ret, ReturnRefundPlan? plan, bool hasUnconfirmedRefund, IReadOnlySet<int> safeToSendAgain, string symbol)
    {
        if (plan == null)
        {
            // A refund that an older version sent and did not finish. Its date is unknown, but it was after the return came in.
            return hasUnconfirmedRefund
                ? [BuildRefundDto(new ReturnRefundPart { Number = 1, Amount = ret.RefundAmount, SentUtc = ret.DateReceived ?? ret.DateRequested })]
                : [];
        }

        return plan.Parts.OrderBy(p => p.Number).Select(BuildRefundDto).ToList();

        ReturnRefundDto BuildRefundDto(ReturnRefundPart part)
        {
            var payments = ret.Invoice?.Payments ?? [];
            var payment = payments.FirstOrDefault(p => p.Id == part.PaymentId);
            return new ReturnRefundDto
            {
                Number = part.Number,
                PaymentId = payment?.Id,
                PaymentMethod = payment?.PaymentMethod ?? payment?.PaymentProviderAlias,
                PaymentTransactionId = payment?.TransactionId,
                RefundTransactionId = payments.FirstOrDefault(p => p.Id == part.RefundPaymentId)?.TransactionId,
                Amount = part.Amount,
                FormattedAmount = currencyService.FormatWithSymbol(part.Amount, symbol),
                Status = part.Status,
                StatusLabel = part.Status.GetStatusLabel(),
                StatusCssClass = part.Status.GetStatusCssClass(),
                DateSent = part.SentUtc,
                CanSendAgain = safeToSendAgain.Contains(part.Number)
            };
        }
    }

    public async Task<List<ReturnReason>> GetReturnReasonsAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var reasons = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ReturnReasons
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId);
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

        var normalizedName = TrimToMax(parameters.Name, 200)!;
        var stampStoreId = storeContext?.GetStampStoreId();

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var created = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var duplicate = await db.ReturnReasons
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .AnyAsync(r => r.Name.ToLower() == normalizedName.ToLower(), cancellationToken);
                if (duplicate)
                {
                    result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
                    return (ReturnReason?)null;
                }

                var sortOrder = parameters.SortOrder;
                if (sortOrder <= 0)
                {
                    var lastSort = await db.ReturnReasons
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .OrderByDescending(r => r.SortOrder)
                        .Select(r => r.SortOrder)
                        .FirstOrDefaultAsync(cancellationToken);
                    sortOrder = lastSort + 10;
                }

                var reason = returnFactory.CreateReturnReason(
                    normalizedName,
                    parameters.Description,
                    parameters.RequiresCustomerComment,
                    parameters.IsActive,
                    sortOrder,
                    stampStoreId);

                db.ReturnReasons.Add(reason);
                await db.SaveChangesAsync(cancellationToken);
                return reason;
            });

            if (created == null)
            {
                return result;
            }

            scope.Complete();
            result.ResultObject = created;
            return result;
        }
        catch (DbUpdateException ex) when (!HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
            return result;
        }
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

        var normalizedName = TrimToMax(parameters.Name, 200)!;

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var updated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.ReturnReasons
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == parameters.Id, cancellationToken);
                if (tracked == null)
                {
                    result.AddErrorMessage("Return reason not found.");
                    return null;
                }

                var duplicate = await db.ReturnReasons
                    .AsNoTracking()
                    .Where(r => r.StoreId == tracked.StoreId)
                    .AnyAsync(r => r.Id != parameters.Id && r.Name.ToLower() == normalizedName.ToLower(), cancellationToken);
                if (duplicate)
                {
                    result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
                    return null;
                }

                tracked.Name = normalizedName;
                tracked.Description = TrimToMax(parameters.Description, 1000);
                tracked.RequiresCustomerComment = parameters.RequiresCustomerComment;
                tracked.IsActive = parameters.IsActive;
                if (parameters.SortOrder > 0)
                {
                    tracked.SortOrder = parameters.SortOrder;
                }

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
        catch (DbUpdateException ex) when (!HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            result.AddErrorMessage($"A return reason named '{normalizedName}' already exists.");
            return result;
        }
    }

    public async Task<CrudResult<bool>> DeleteReturnReasonAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.ReturnReasons
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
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

    public async Task<CrudResult<bool>> ReorderReturnReasonsAsync(
        List<Guid> orderedIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (orderedIds == null || orderedIds.Count == 0)
        {
            result.AddErrorMessage("At least one return reason ID is required to reorder.");
            return result;
        }

        var distinctIds = orderedIds.Distinct().ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var reordered = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var reasons = await db.ReturnReasons
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => r.Name)
                .ToListAsync(cancellationToken);

            var byId = reasons.ToDictionary(r => r.Id);
            var orderedList = new List<ReturnReason>(reasons.Count);
            var seen = new HashSet<Guid>();

            foreach (var id in distinctIds)
            {
                if (byId.TryGetValue(id, out var reason) && seen.Add(id))
                {
                    orderedList.Add(reason);
                }
            }

            foreach (var remaining in reasons)
            {
                if (seen.Add(remaining.Id))
                {
                    orderedList.Add(remaining);
                }
            }

            for (var i = 0; i < orderedList.Count; i++)
            {
                orderedList[i].SortOrder = (i + 1) * 10;
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });

        scope.Complete();
        result.ResultObject = reordered;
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

    public Task<ReturnEligibility> GetReturnEligibilityAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
        => GetReturnEligibilityAsync(
            new GetReturnEligibilityParameters { InvoiceId = invoiceId, IsCustomerSelfService = false },
            cancellationToken);

    public async Task<ReturnEligibility> GetReturnEligibilityAsync(
        GetReturnEligibilityParameters parameters,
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
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);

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
                InvoiceId = parameters.InvoiceId,
                IsEligible = false,
                IneligibleReason = "Invoice not found."
            };
        }

        var target = await storeContext.ResolveStoreScopeTargetAsync(
            invoice.StoreId,
            multiStoreService,
            cancellationToken);
        using var entityStoreScope = storeContext.BeginResolvedStoreScope(target);

        var returnsSettings = await ResolveStoreReturnsSettingsAsync(cancellationToken);
        var homeTaxRatesByGroup = await ResolveHomeTaxRatesForTaxExemptGrossInvoiceAsync(invoice, cancellationToken);
        return EvaluateEligibility(
            invoice,
            existingReturns,
            returnsSettings,
            parameters.IsCustomerSelfService,
            allowUnshippedOverride: !parameters.IsCustomerSelfService,
            homeTaxRatesByGroup: homeTaxRatesByGroup);
    }

    public async Task EnsureDefaultReturnReasonsAsync(CancellationToken cancellationToken = default)
    {
        var stampStoreId = storeContext?.GetStampStoreId();
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                if (await db.ReturnReasons
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .AnyAsync(cancellationToken))
                {
                    return false;
                }

                foreach (var defaultReason in returnFactory.CreateDefaultReturnReasons(stampStoreId))
                {
                    db.ReturnReasons.Add(defaultReason);
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
        catch (DbUpdateException ex) when (!HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            logger.LogDebug(ex, "Concurrent default return reason seeding skipped.");
        }
    }

    private async Task<Dictionary<Guid, decimal>?> ResolveHomeTaxRatesForTaxExemptGrossInvoiceAsync(
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        if (!invoice.PricesIncludeTax ||
            taxService == null ||
            !InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice))
        {
            return null;
        }

        var taxGroupIds = (invoice.Orders ?? [])
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                         li.IsTaxable &&
                         li.TaxRate <= 0m &&
                         li.TaxGroupId.HasValue &&
                         li.TaxGroupId.Value != Guid.Empty)
            .Select(li => li.TaxGroupId!.Value)
            .Distinct()
            .ToList();

        if (taxGroupIds.Count == 0)
        {
            return null;
        }

        var runtimeSettings = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello
            : null;
        var homeCountry = !string.IsNullOrWhiteSpace(runtimeSettings?.HomeTaxCountryCode)
            ? runtimeSettings.HomeTaxCountryCode
            : (runtimeSettings?.DefaultShippingCountry ?? Constants.FallbackCountryCode);

        var rates = new Dictionary<Guid, decimal>(taxGroupIds.Count);
        foreach (var groupId in taxGroupIds)
        {
            rates[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
        }

        return rates;
    }

    private ReturnEligibility EvaluateEligibility(
        Invoice invoice,
        List<Return> existingReturns,
        MerchelloStoreReturnsSettings? settings = null,
        bool isCustomerSelfService = false,
        bool allowUnshippedOverride = true,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup = null)
    {
        var policy = settings ?? new MerchelloStoreReturnsSettings();
        var allowedTypes = BuildAllowedReturnTypes(policy);

        var eligibility = new ReturnEligibility
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            PricesIncludeTax = invoice.PricesIncludeTax,
            SelfServiceEnabled = policy.EnableCustomerSelfServiceReturns,
            ReturnWindowDays = policy.ReturnWindowDays,
            AllowedReturnTypes = allowedTypes,
            LineItems = []
        };

        if (isCustomerSelfService && !policy.EnableCustomerSelfServiceReturns)
        {
            eligibility.IsEligible = false;
            eligibility.IneligibleReason = "Customer self-service returns are currently disabled for this store.";
            return eligibility;
        }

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

        var rawRefundablePaymentAmount = currencyService.Round(
            payments
                .Where(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess && p.CaptureStatus == PaymentCaptureStatus.Captured)
                .Sum(p =>
                {
                    var refunded = p.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m;
                    return Math.Max(0m, p.Amount - refunded);
                }),
            invoice.CurrencyCode);

        var settledStoreCreditReturns = currencyService.Round(
            existingReturns
                .Where(r => r.Status == ReturnStatus.Completed && r.GiftCardId.HasValue && !r.RefundPaymentId.HasValue)
                .Sum(r => r.RefundAmount),
            invoice.CurrencyCode);
        eligibility.RemainingUnsettledInvoiceAmount = currencyService.Round(
            Math.Max(0m, paymentDetails.NetPayment - settledStoreCreditReturns),
            invoice.CurrencyCode);
        eligibility.RemainingRefundablePaymentAmount = Math.Min(rawRefundablePaymentAmount, eligibility.RemainingUnsettledInvoiceAmount);

        if (paymentDetails.Status == InvoicePaymentStatus.ChargedBack || paymentDetails.TotalChargedBack > 0m)
        {
            eligibility.IsEligible = false;
            eligibility.IneligibleReason = "Orders with a lost chargeback cannot be returned.";
            return eligibility;
        }

        if (paymentDetails.TotalPaid <= 0m)
        {
            eligibility.IsEligible = false;
            eligibility.IneligibleReason = "Unpaid orders cannot be returned.";
            return eligibility;
        }

        if (isCustomerSelfService && policy.ReturnWindowDays > 0)
        {
            var nonCancelledOrders = (invoice.Orders ?? []).Where(o => o.Status != OrderStatus.Cancelled).ToList();
            var referenceDate = nonCancelledOrders
                .Select(o => o.CompletedDate ?? o.ShippedDate)
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .DefaultIfEmpty(invoice.DateCreated)
                .Max();

            if (DateTime.UtcNow > referenceDate.AddDays(policy.ReturnWindowDays))
            {
                eligibility.IsEligible = false;
                eligibility.IneligibleReason = $"The {policy.ReturnWindowDays}-day return window for this order has expired.";
                return eligibility;
            }
        }

        var allLineItems = (invoice.Orders ?? [])
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, LineItem: li)))
            .ToList();

        var isInvoiceTaxExempt =
            InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice) ||
            (invoice.Tax <= 0m && !invoice.PricesIncludeTax);

        var allRawLineItems = allLineItems.Select(x => x.LineItem).ToList();
        var discountedLineTotalsById = LineItemTaxCalculationExtensions
            .BuildReconciledDiscountedLineTotals(
                allRawLineItems,
                currencyService,
                invoice.CurrencyCode,
                invoice.PricesIncludeTax);

        // Compute pre-non-tax-reducing total (including tax if applicable) per product/custom/addon line
        var productLines = allLineItems
            .Where(x => x.LineItem.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var postTaxTotalByLineId = new Dictionary<Guid, decimal>(productLines.Count);
        foreach (var (_, li) in productLines)
        {
            var discountedLine = discountedLineTotalsById.TryGetValue(li.Id, out var reconciledTotal)
                ? reconciledTotal
                : currencyService.Round(li.Amount * li.Quantity, invoice.CurrencyCode);

            decimal paidLineTotal;
            if (li.GetPricesIncludeTax(invoice.PricesIncludeTax))
            {
                // Under gross pricing + B2B TaxExempt, strip embedded home VAT (net = Round(gross / (1 + rate))).
                // When line TaxRate was zeroed on tax-exempt lines, resolve per-line home VAT rates via ITaxService
                // before reconciling any minor rounding residual against Invoice.AdjustedSubTotal.
                var effectiveVatRate = li.TaxRate;
                if (isInvoiceTaxExempt &&
                    li.IsTaxable &&
                    effectiveVatRate <= 0m &&
                    li.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var homeRate) &&
                    homeRate > 0m)
                {
                    effectiveVatRate = homeRate;
                }

                // Where the home tax was replaced by the destination's, the buyer paid the line with that tax
                paidLineTotal = isInvoiceTaxExempt && li.IsTaxable && effectiveVatRate > 0m
                    ? currencyService.Round(discountedLine / (1m + (effectiveVatRate / 100m)), invoice.CurrencyCode)
                    : currencyService.Round(li.ToDestinationAmount(discountedLine, currencyService, invoice.CurrencyCode), invoice.CurrencyCode);
            }
            else
            {
                paidLineTotal = isInvoiceTaxExempt || !li.IsTaxable || li.TaxRate <= 0m
                    ? currencyService.Round(discountedLine, invoice.CurrencyCode)
                    : currencyService.Round(discountedLine * (1m + (li.TaxRate / 100m)), invoice.CurrencyCode);
            }

            postTaxTotalByLineId[li.Id] = Math.Max(0m, paidLineTotal);
        }

        // Pro-rate non-tax-reducing discounts (e.g. non-taxable IPriceAdjuster credits) across product lines so refunds never exceed paid totals
        var nonTaxReducingDiscounts = allRawLineItems
            .Where(li => li.IsNonTaxReducingDiscount())
            .ToList();
        if (nonTaxReducingDiscounts.Count > 0 && productLines.Count > 0)
        {
            var totalNonTaxReducingAbs = nonTaxReducingDiscounts.Sum(d => Math.Abs(d.Amount * Math.Max(1, d.Quantity)));
            var totalPostTax = postTaxTotalByLineId.Values.Sum();
            if (totalNonTaxReducingAbs > 0m && totalPostTax > 0m)
            {
                var remainingDiscountToAllocate = Math.Min(totalNonTaxReducingAbs, totalPostTax);
                for (var idx = 0; idx < productLines.Count; idx++)
                {
                    var liId = productLines[idx].LineItem.Id;
                    var lineTotal = postTaxTotalByLineId[liId];
                    if (lineTotal <= 0m)
                    {
                        continue;
                    }

                    var allocation = idx == productLines.Count - 1
                        ? Math.Min(lineTotal, remainingDiscountToAllocate)
                        : Math.Min(lineTotal, currencyService.Round(totalNonTaxReducingAbs * (lineTotal / totalPostTax), invoice.CurrencyCode));
                    postTaxTotalByLineId[liId] = currencyService.Round(Math.Max(0m, lineTotal - allocation), invoice.CurrencyCode);
                    remainingDiscountToAllocate = Math.Max(0m, remainingDiscountToAllocate - allocation);
                }
            }
        }

        // Under gross pricing, reconcile taxable product lines against Invoice.AdjustedSubTotal whenever embedded home VAT
        // was stripped (e.g. B2B tax-exempt with zeroed line TaxRate) or re-based for cross-border dynamic VAT.
        // Skip reconciliation if AdjustedSubTotal was populated net of VAT (legacy/manual invoices where AdjustedSubTotal + Tax ~= Total).
        if (invoice.PricesIncludeTax && invoice.AdjustedSubTotal > 0m && productLines.Count > 0)
        {
            var nonCancelledShipping = (invoice.Orders ?? [])
                .Where(o => o.Status != OrderStatus.Cancelled)
                .Sum(o => o.ShippingCost);
            var shippingDiscountApplied = LineItemTaxCalculationExtensions.CalculateShippingDiscountApplied(
                allRawLineItems,
                nonCancelledShipping,
                currencyService,
                invoice.CurrencyCode);
            var netNonCancelledShipping = Math.Max(0m, nonCancelledShipping - shippingDiscountApplied);
            var paymentFee = invoice.PaymentFee ?? 0m;
            var expectedTotalIfGross = invoice.AdjustedSubTotal + netNonCancelledShipping + paymentFee;
            var expectedTotalIfNet = expectedTotalIfGross + invoice.Tax;
            var adjustedSubTotalIsNetExclTax =
                invoice.Tax > 0m &&
                Math.Abs(expectedTotalIfNet - invoice.Total) < Math.Abs(expectedTotalIfGross - invoice.Total);

            if (!adjustedSubTotalIsNetExclTax)
            {
                var nonReturnableGiftCardTotal = allRawLineItems
                    .Where(li => li.LineItemType == LineItemType.GiftCard)
                    .Sum(li => currencyService.Round(Math.Max(0m, li.Amount * li.Quantity), invoice.CurrencyCode));
                var targetMerchandiseTotal = currencyService.Round(
                    Math.Max(0m, invoice.AdjustedSubTotal - nonReturnableGiftCardTotal),
                    invoice.CurrencyCode);
                var currentMerchandiseTotal = currencyService.Round(postTaxTotalByLineId.Values.Sum(), invoice.CurrencyCode);

                if (targetMerchandiseTotal != currentMerchandiseTotal)
                {
                    var nonTaxableSum = productLines
                        .Where(x => !x.LineItem.IsTaxable)
                        .Sum(x => postTaxTotalByLineId[x.LineItem.Id]);
                    var taxableLines = productLines
                        .Where(x => x.LineItem.IsTaxable && postTaxTotalByLineId[x.LineItem.Id] > 0m)
                        .ToList();
                    var currentTaxableSum = taxableLines.Sum(x => postTaxTotalByLineId[x.LineItem.Id]);
                    var targetTaxableSum = currencyService.Round(
                        Math.Max(0m, targetMerchandiseTotal - nonTaxableSum),
                        invoice.CurrencyCode);

                    if (taxableLines.Count > 0 && currentTaxableSum > 0m && targetTaxableSum != currentTaxableSum)
                    {
                        var remainingTarget = targetTaxableSum;
                        for (var idx = 0; idx < taxableLines.Count; idx++)
                        {
                            var liId = taxableLines[idx].LineItem.Id;
                            var currentVal = postTaxTotalByLineId[liId];
                            var adjustedVal = idx == taxableLines.Count - 1
                                ? Math.Max(0m, currencyService.Round(remainingTarget, invoice.CurrencyCode))
                                : Math.Max(0m, currencyService.Round(targetTaxableSum * (currentVal / currentTaxableSum), invoice.CurrencyCode));
                            postTaxTotalByLineId[liId] = adjustedVal;
                            remainingTarget = Math.Max(0m, currencyService.Round(remainingTarget - adjustedVal, invoice.CurrencyCode));
                        }
                    }
                }
            }
        }

        var activeReturns = existingReturns
            .Where(r => r.Status != ReturnStatus.Rejected && r.Status != ReturnStatus.Cancelled)
            .ToList();

        var alreadyReturnedByLineId = activeReturns
            .SelectMany(r => (r.LineItems ?? []).Select(li => new
            {
                li.OriginalLineItemId,
                EffectiveQty = r.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed
                    ? li.QuantityReceived
                    : li.QuantityRequested,
                li.RefundAmount
            }))
            .GroupBy(x => x.OriginalLineItemId)
            .ToDictionary(
                g => g.Key,
                g => (Qty: g.Sum(x => x.EffectiveQty), RefundAmount: currencyService.Round(g.Sum(x => x.RefundAmount), invoice.CurrencyCode)));

        foreach (var (order, li) in productLines)
        {
            var isDigital = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var digVal) &&
                bool.TryParse(digVal.UnwrapJsonElement()?.ToString(), out var parsedDig) &&
                parsedDig;

            var returnedSummary = alreadyReturnedByLineId.GetValueOrDefault(li.Id);
            var alreadyReturned = returnedSummary.Qty;
            var alreadyReturnedRefund = returnedSummary.RefundAmount;
            var returnableQty = Math.Max(0, li.Quantity - alreadyReturned);
            var netLineTotal = postTaxTotalByLineId.GetValueOrDefault(li.Id);

            var effectiveUnitRefund = returnableQty > 0
                ? currencyService.Round(Math.Max(0m, netLineTotal - alreadyReturnedRefund) / returnableQty, invoice.CurrencyCode)
                : li.Quantity > 0
                    ? currencyService.Round(netLineTotal / li.Quantity, invoice.CurrencyCode)
                    : 0m;

            var isOrderShipped = IsOrderShipped(order);
            var blockedByUnshipped = isCustomerSelfService && policy.RequireShippedForSelfService && !isOrderShipped && !allowUnshippedOverride;

            var itemEligible = !isDigital && returnableQty > 0 && order.Status != OrderStatus.Cancelled && !blockedByUnshipped;
            var reason = isDigital
                ? "Digital products are not eligible for physical return."
                : order.Status == OrderStatus.Cancelled
                    ? "Order has been cancelled."
                    : blockedByUnshipped
                        ? "Item cannot be returned until the order has shipped."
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
                Name = li.GetNameWithVariant() is { Length: > 0 } name ? name : li.Sku ?? "Item",
                QuantityOrdered = li.Quantity,
                QuantityAlreadyReturned = alreadyReturned,
                QuantityReturnable = itemEligible ? returnableQty : 0,
                UnitPrice = li.ToContainerAmount(li.Amount, invoice.PricesIncludeTax, currencyService, invoice.CurrencyCode),
                EffectiveRefundableUnitAmount = effectiveUnitRefund,
                NetLineTotal = netLineTotal,
                AlreadyReturnedRefundAmount = alreadyReturnedRefund,
                IsOrderShipped = isOrderShipped,
                IsEligible = itemEligible,
                IneligibleReason = reason
            });
        }

        eligibility.IsEligible = eligibility.LineItems.Any(li => li.IsEligible);
        if (!eligibility.IsEligible && string.IsNullOrEmpty(eligibility.IneligibleReason))
        {
            if (eligibility.LineItems.Count == 0)
            {
                eligibility.IneligibleReason = "This order contains no returnable items.";
            }
            else if (eligibility.LineItems.All(li => !li.IsOrderShipped) && isCustomerSelfService && policy.RequireShippedForSelfService)
            {
                eligibility.IneligibleReason = "Items cannot be returned until the order has shipped.";
            }
            else
            {
                eligibility.IneligibleReason = "All returnable items on this order have already been returned.";
            }
        }

        return eligibility;
    }

    private async Task<MerchelloStoreReturnsSettings> ResolveStoreReturnsSettingsAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService == null)
        {
            return new MerchelloStoreReturnsSettings();
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        return runtime.Returns ?? new MerchelloStoreReturnsSettings();
    }

    private static List<ReturnType> BuildAllowedReturnTypes(MerchelloStoreReturnsSettings policy)
    {
        var allowed = new List<ReturnType>(3);
        if (policy.AllowRefundResolution)
        {
            allowed.Add(ReturnType.Refund);
        }

        if (policy.AllowStoreCreditResolution)
        {
            allowed.Add(ReturnType.StoreCredit);
        }

        if (policy.AllowExchangeResolution)
        {
            allowed.Add(ReturnType.Exchange);
        }

        if (allowed.Count == 0)
        {
            allowed.Add(ReturnType.Refund);
        }

        return allowed;
    }

    private static bool IsOrderShipped(Order? order)
        => order != null &&
           (order.Status is OrderStatus.PartiallyShipped or OrderStatus.Shipped or OrderStatus.Completed ||
            order.ShippedDate.HasValue ||
            order.CompletedDate.HasValue);

    private static HashSet<Guid> GetShippedLineItemIds(Invoice? invoice)
    {
        var set = new HashSet<Guid>();
        if (invoice?.Orders == null)
        {
            return set;
        }

        foreach (var order in invoice.Orders)
        {
            if (!IsOrderShipped(order))
            {
                continue;
            }

            foreach (var li in order.LineItems ?? [])
            {
                set.Add(li.Id);
            }
        }

        return set;
    }

    private static bool IsRmaNumberUniqueViolation(DbUpdateException ex)
    {
        if (HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            return false;
        }

        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("RmaNumber", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("IX_merchelloReturns_RmaNumber", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// Waits as long as other work that must not be given up early. A site's handler that changes the return it was called
    /// for would otherwise wait for itself forever.
    /// </summary>
    internal static Task<IDisposable> AcquireReturnLockAsync(Guid returnId, CancellationToken ct, TimeSpan? limit = null)
        => AcquireKeyedLockAsync(ReturnLocks, ReturnLockGate, returnId, limit ?? RequestLock.FollowUpLimit, ct);

    private static async Task<IDisposable> AcquireKeyedLockAsync(
        ConcurrentDictionary<Guid, RefCountedSemaphore> lockMap,
        object gate,
        Guid key,
        TimeSpan limit,
        CancellationToken ct)
    {
        RefCountedSemaphore entry;
        lock (gate)
        {
            if (!lockMap.TryGetValue(key, out entry!))
            {
                entry = new RefCountedSemaphore();
                lockMap[key] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            if (!await entry.Semaphore.WaitAsync(limit, ct))
            {
                throw new LockBusyException();
            }
        }
        catch
        {
            ReleaseKeyedLock(lockMap, gate, key, entry, releaseSemaphore: false);
            throw;
        }

        return new KeyedLockReleaser(lockMap, gate, key, entry);
    }

    private static void ReleaseKeyedLock(
        ConcurrentDictionary<Guid, RefCountedSemaphore> lockMap,
        object gate,
        Guid key,
        RefCountedSemaphore entry,
        bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        bool shouldDispose;
        lock (gate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                lockMap.TryGetValue(key, out var current) &&
                ReferenceEquals(current, entry))
            {
                lockMap.TryRemove(key, out _);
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

    private const string SettlementClaimPrefix = "settle:";
    private static readonly TimeSpan SettlementClaimLease = TimeSpan.FromMinutes(5);

    private static bool IsActiveSettlementClaim(string? concurrencyStamp, DateTime dateUpdatedUtc, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(concurrencyStamp) ||
            !concurrencyStamp.StartsWith(SettlementClaimPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return nowUtc - dateUpdatedUtc < SettlementClaimLease;
    }

    private static bool AreSameStore(Guid? storeA, Guid? storeB, Guid? defaultStoreId)
    {
        var normalizedA = NormalizeStoreId(storeA, defaultStoreId);
        var normalizedB = NormalizeStoreId(storeB, defaultStoreId);
        return normalizedA == normalizedB;
    }

    private static Guid? NormalizeStoreId(Guid? storeId, Guid? defaultStoreId)
    {
        if (!storeId.HasValue || storeId.Value == Guid.Empty)
        {
            return defaultStoreId is { } def && def != Guid.Empty ? def : null;
        }

        return storeId.Value;
    }

    private sealed class RefCountedSemaphore
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class KeyedLockReleaser(
        ConcurrentDictionary<Guid, RefCountedSemaphore> lockMap,
        object gate,
        Guid key,
        RefCountedSemaphore entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseKeyedLock(lockMap, gate, key, entry, releaseSemaphore: true);
            }
        }
    }
}
