using System.Globalization;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Service for managing order fulfilment operations.
/// </summary>
public class FulfilmentService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IFulfilmentProviderManager providerManager,
    ShipmentFactory shipmentFactory,
    IOptions<FulfilmentSettings> settings,
    ILogger<FulfilmentService> logger,
    IInventoryService? inventoryService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IOrderStatusHandler? statusHandler = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IFulfilmentService
{
    private readonly FulfilmentSettings _settings = settings.Value;
    internal static readonly TimeSpan StaleSubmissionLease = TimeSpan.FromMinutes(15);
    private const int MaxOutcomePersistAttempts = 3;

    /// <inheritdoc />
    public Task<CrudResult<Order>> SubmitOrderAsync(Guid orderId, CancellationToken cancellationToken = default) =>
        SubmitOrderAsync(new SendOrderToProviderParameters { OrderId = orderId }, cancellationToken);

    /// <inheritdoc />
    public async Task<CrudResult<Order>> SubmitOrderAsync(
        SendOrderToProviderParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var orderId = parameters.OrderId;
        var result = new CrudResult<Order>();
        var staleCutoffUtc = DateTime.UtcNow - StaleSubmissionLease;

        // Phase 1a: Read order state and resolve warehouse fulfilment provider without holding a write transaction
        Order? order;
        FulfilmentProviderConfiguration? providerConfig;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (order, providerConfig) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var foundOrder = await db.Orders
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

                if (foundOrder == null ||
                    foundOrder.FulfillmentType == ShipmentType.LocalPickup ||
                    !string.IsNullOrEmpty(foundOrder.FulfilmentProviderReference) ||
                    IsSubmissionInProgress(foundOrder, staleCutoffUtc))
                {
                    return (foundOrder, (FulfilmentProviderConfiguration?)null);
                }

                var resolvedProvider = await ResolveProviderForWarehouseInternalAsync(db, foundOrder.WarehouseId, cancellationToken);
                return (foundOrder, resolvedProvider);
            });
            readScope.Complete();
        }

        if (order == null)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
            return result;
        }

        // Guard: Click & Collect / Local Pickup orders are fulfilled in-store and MUST NEVER be dispatched to 3PL providers
        if (order.FulfillmentType == ShipmentType.LocalPickup)
        {
            logger.LogDebug("Skipping 3PL fulfilment submission for Local Pickup order {OrderId}.", orderId);
            result.AddErrorMessage($"Order {orderId} is a local pickup order and cannot be submitted to an external fulfilment provider.");
            result.ResultObject = order;
            return result;
        }

        // Guard: Already submitted
        if (!string.IsNullOrEmpty(order.FulfilmentProviderReference))
        {
            result.AddWarningMessage("Order has already been submitted to fulfilment provider.");
            result.ResultObject = order;
            return result;
        }

        // Guard: Already processing (fresh submission in progress).
        if (IsSubmissionInProgress(order, staleCutoffUtc))
        {
            result.AddWarningMessage("Order submission is already in progress.");
            result.ResultObject = order;
            return result;
        }

        // If no provider configured, this is manual fulfilment - not an error
        if (providerConfig == null)
        {
            logger.LogDebug("No fulfilment provider configured for order {OrderId} warehouse {WarehouseId}. Manual fulfilment assumed.",
                orderId, order.WarehouseId);
            result.ResultObject = order;
            return result;
        }

        // Bind IStoreContext to the order's owning store before resolving per-store fulfilment provider credentials
        var storeScopeTarget = await StoreScopeFilterExtensions.ResolveStoreScopeTargetAsync(
            storeContext, order.StoreId, multiStoreService, cancellationToken);
        using var orderStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        // Resolve provider outside any DB write scope
        var registeredProvider = await providerManager.GetLinkedProviderAsync(providerConfig, cancellationToken);
        if (registeredProvider?.Configuration is not { } effectiveProviderConfig)
        {
            result.AddErrorMessage(
                $"{providerConfig.DisplayName ?? providerConfig.ProviderKey} is not set up for the store of this order, or cannot be started. " +
                "Check it under Providers > Fulfilment.");
            return result;
        }

        if (!registeredProvider.IsEnabled)
        {
            result.AddErrorMessage($"Fulfilment provider '{registeredProvider.Metadata.Key}' is disabled.");
            return result;
        }

        if (!registeredProvider.Metadata.SupportsOrderSubmission)
        {
            logger.LogDebug("Provider {ProviderKey} does not support order submission. Manual fulfilment assumed.",
                registeredProvider.Metadata.Key);
            result.ResultObject = order;
            return result;
        }

        // Phase 1b: Short claim transaction - atomically mark Processing & build fulfilment request, then commit BEFORE external I/O
        FulfilmentOrderRequest? request = null;
        Order? claimedOrder = null;
        OrderStatus statusBeforeClaim = default;
        Order? unclaimableOrder = null;
        Order? unclearOrder = null;
        Order? orderBeforeClaim = null;
        var isStoppedNow = false;
        var hasShipment = false;
        var claimMissingOrder = false;
        var attemptId = Guid.NewGuid();
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            var claimTimestamp = DateTime.UtcNow;
            var claimStaleCutoff = claimTimestamp - StaleSubmissionLease;
            await claimScope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireAsync(db, orderId, cancellationToken);

                orderBeforeClaim = await db.Orders
                    .Include(o => o.Invoice)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                if (orderBeforeClaim == null)
                {
                    claimMissingOrder = true;
                    return false;
                }

                statusBeforeClaim = orderBeforeClaim.Status;
                hasShipment = IsSendable(orderBeforeClaim) &&
                              string.IsNullOrEmpty(orderBeforeClaim.FulfilmentProviderReference) &&
                              await UnsentOrder.HasShipmentAsync(db, orderId, cancellationToken);

                // An earlier attempt may have arrived. Sending again without a check could ship the order twice. A provider
                // can only recognise what was sent to the same account.
                var isRecognised = registeredProvider.Metadata.RecognisesRepeatedOrders &&
                                   orderBeforeClaim.FulfilmentProviderConfigurationId == effectiveProviderConfig.Id &&
                                   !hasShipment;
                if (!parameters.IsConfirmedNotReceived &&
                    !isRecognised &&
                    IsSendable(orderBeforeClaim) &&
                    (UnclearSubmission.NeedsConfirmation(orderBeforeClaim) ||
                     IsStaleAttempt(orderBeforeClaim, claimStaleCutoff)))
                {
                    unclearOrder = await db.Orders
                        .Include(o => o.Invoice)
                        .FirstAsync(o => o.Id == orderId, cancellationToken);
                    isStoppedNow = IsStaleAttempt(orderBeforeClaim, claimStaleCutoff);
                    if (isStoppedNow)
                    {
                        await StopUntilConfirmedAsync(db, unclearOrder, registeredProvider.Metadata.DisplayName, error: null, canFail: true);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    return true;
                }

                if (hasShipment && !parameters.AllowsExistingShipment)
                {
                    return false;
                }

                var claimedRows = await db.Orders
                    .Where(o => o.Id == orderId
                        && o.FulfillmentType != ShipmentType.LocalPickup
                        && o.Status != OrderStatus.Cancelled
                        && o.Status != OrderStatus.OnHold
                        && o.Status != OrderStatus.Shipped
                        && o.Status != OrderStatus.Completed
                        && !db.Invoices.Any(i => i.Id == o.InvoiceId && (i.IsCancelled || i.IsDeleted))
                        && (o.FulfilmentProviderReference == null || o.FulfilmentProviderReference == "")
                        && !(o.FulfilmentProviderConfigurationId != null
                             && (o.FulfilmentErrorMessage == null || o.FulfilmentErrorMessage == "")
                             && o.DateUpdated > claimStaleCutoff))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(o => o.FulfilmentProviderConfigurationId, effectiveProviderConfig.Id)
                        .SetProperty(o => o.Status, OrderStatus.Processing)
                        .SetProperty(o => o.FulfilmentErrorMessage, (string?)null)
                        .SetProperty(o => o.DateUpdated, claimTimestamp), cancellationToken);

                if (claimedRows == 0)
                {
                    unclaimableOrder = await db.Orders
                        .Include(o => o.Invoice)
                        .AsNoTracking()
                        .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                    if (unclaimableOrder == null)
                    {
                        claimMissingOrder = true;
                    }

                    return false;
                }

                SubmissionAttempt.Start(await db.Orders.FirstAsync(o => o.Id == orderId, cancellationToken), attemptId);
                await db.SaveChangesAsync(cancellationToken);

                claimedOrder = await db.Orders
                    .Include(o => o.Invoice)
                    .Include(o => o.LineItems)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

                if (claimedOrder == null)
                {
                    claimMissingOrder = true;
                    return false;
                }

                request = await BuildFulfilmentRequestInternalAsync(db, claimedOrder, effectiveProviderConfig, cancellationToken);
                request = request with
                {
                    MayHaveArrivedBefore = !parameters.IsConfirmedNotReceived && UnclearSubmission.MayHaveArrived(orderBeforeClaim)
                };
                return true;
            });
            claimScope.Complete();
        }

        if (claimMissingOrder)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
            return result;
        }

        if (unclearOrder != null)
        {
            result.AddErrorMessage(unclearOrder.FulfilmentErrorMessage ??
                                   UnclearSubmission.Describe(registeredProvider.Metadata.DisplayName, error: null));
            if (isStoppedNow)
            {
                logger.LogWarning(
                    "An earlier submission of order {OrderId} to {ProviderKey} was interrupted at {DateUpdated:O}. It is not sent again until somebody confirms that the provider does not have it.",
                    orderId, registeredProvider.Metadata.Key, orderBeforeClaim!.DateUpdated);
                result.ResultObject = unclearOrder;
                await AnnounceStatusChangeAsync(
                    unclearOrder, statusBeforeClaim, unclearOrder.Status, OrderStatusChangeSource.FulfilmentSubmission);
            }

            return result;
        }

        if (hasShipment && !parameters.AllowsExistingShipment)
        {
            var providerName = registeredProvider.Metadata.DisplayName;
            result.AddErrorMessage(
                $"This order already has a shipment, so it was not sent to {providerName}: they get the whole order and could send the same goods again. Send the rest yourself, or cancel the shipment first if nothing has left yet.");
            return result;
        }

        if (unclaimableOrder != null)
        {
            if (unclaimableOrder.FulfillmentType == ShipmentType.LocalPickup)
            {
                result.AddErrorMessage($"Order {orderId} is a local pickup order and cannot be submitted to an external fulfilment provider.");
            }
            else if (unclaimableOrder.Invoice?.IsCancelled == true || unclaimableOrder.Invoice?.IsDeleted == true)
            {
                result.AddErrorMessage($"Order {orderId} cannot be submitted to fulfilment because its invoice is cancelled.");
            }
            else if (unclaimableOrder.Status is OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.Shipped or OrderStatus.Completed)
            {
                result.AddErrorMessage($"Order {orderId} cannot be submitted to fulfilment while in {unclaimableOrder.Status} status.");
            }
            else if (!string.IsNullOrEmpty(unclaimableOrder.FulfilmentProviderReference))
            {
                result.AddWarningMessage("Order has already been submitted to fulfilment provider.");
            }
            else
            {
                result.AddWarningMessage("Order submission is already in progress.");
            }

            result.ResultObject = unclaimableOrder;
            return result;
        }

        var wasInterrupted = UnclearSubmission.IsUnfinished(orderBeforeClaim!);
        if (wasInterrupted)
        {
            logger.LogWarning(
                "Recovering stale fulfilment submission claim for order {OrderId} (last updated {DateUpdated:O}, lease {LeaseMinutes}m).",
                orderId,
                orderBeforeClaim!.DateUpdated,
                StaleSubmissionLease.TotalMinutes);
        }

        // A retry of a failed submission is announced by its outcome: when it fails again, nothing has changed.
        var isRetryOfFailure = statusBeforeClaim == OrderStatus.FulfilmentFailed;
        if (!isRetryOfFailure)
        {
            await AnnounceClaimAsync();
        }

        Task AnnounceClaimAsync() => AnnounceStatusChangeAsync(
            claimedOrder!, statusBeforeClaim, OrderStatus.Processing, OrderStatusChangeSource.FulfilmentSubmission);

        // Phase 2: External provider call with NO database scope held open
        FulfilmentOrderResult? providerResult = null;
        Exception? providerException = null;
        try
        {
            providerResult = await registeredProvider.Provider.SubmitOrderAsync(request!, cancellationToken);
        }
        catch (Exception ex)
        {
            providerException = ex;
            logger.LogError(ex, "Exception submitting order {OrderId} to fulfilment provider {ProviderKey}",
                orderId, registeredProvider.Metadata.Key);
        }

        // Phase 3: Short persist transaction with transient retry - record outcome so order is never stranded in Processing
        Order? persistedOrder = null;
        Exception? persistException = null;
        var cancelledInFlight = false;
        var isOvertaken = false;
        OrderStatus statusBeforeOutcome = default;
        for (var attempt = 1; attempt <= MaxOutcomePersistAttempts; attempt++)
        {
            try
            {
                using (var persistScope = efCoreScopeProvider.CreateScope())
                {
                    persistedOrder = await persistScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);

                        var trackedOrder = await db.Orders
                            .Include(o => o.Invoice)
                            .FirstOrDefaultAsync(o => o.Id == orderId, CancellationToken.None);
                        if (trackedOrder == null)
                        {
                            return null;
                        }

                        var isCancelled = trackedOrder.Status == OrderStatus.Cancelled ||
                                          trackedOrder.Invoice?.IsCancelled == true ||
                                          trackedOrder.Invoice?.IsDeleted == true;
                        cancelledInFlight = isCancelled;
                        statusBeforeOutcome = trackedOrder.Status;

                        // A hold placed while the submission was running stays, unless the window placed it.
                        var canFail = !isCancelled &&
                            (trackedOrder.Status != OrderStatus.OnHold ||
                             await OrderHoldState.CanReleaseAsync(
                                 db, trackedOrder, OrderHoldOwner.FulfilmentProvider, CancellationToken.None));

                        // Another attempt was started when this one took too long, and it was the first to finish.
                        if (!string.IsNullOrEmpty(trackedOrder.FulfilmentProviderReference))
                        {
                            if (providerResult?.Success == true &&
                                providerResult.ProviderReference != trackedOrder.FulfilmentProviderReference)
                            {
                                trackedOrder.FulfilmentErrorMessage =
                                    $"{registeredProvider.Metadata.DisplayName} has this order twice, also as {providerResult.ProviderReference}. Ask them to cancel one.";
                                await db.SaveChangesAsync(CancellationToken.None);
                                logger.LogCritical(
                                    "Order {OrderId} is at {ProviderKey} twice: {Reference} and {OtherReference}.",
                                    orderId, registeredProvider.Metadata.Key, trackedOrder.FulfilmentProviderReference, providerResult.ProviderReference);
                            }

                            return trackedOrder;
                        }

                        var isUnclear = providerException != null
                            ? !registeredProvider.Metadata.RecognisesRepeatedOrders && !UnclearSubmission.NeverConnected(providerException)
                            : providerResult is { Success: false, IsOutcomeUnknown: true };

                        // This one was given up and another was started. The order now follows the newer attempt.
                        isOvertaken = false;
                        if (providerResult?.Success != true && !SubmissionAttempt.IsCurrent(trackedOrder, attemptId))
                        {
                            isOvertaken = SubmissionAttempt.IsAnyRunning(trackedOrder) || !isUnclear;
                            if (isOvertaken)
                            {
                                if (isUnclear)
                                {
                                    // The newer attempt must not be followed by another one without a check.
                                    trackedOrder.ExtendedData[UnclearSubmission.ExtendedDataKey] = true;
                                    await db.SaveChangesAsync(CancellationToken.None);
                                }

                                return trackedOrder;
                            }
                        }

                        // An older attempt ended without a clear answer while this one was running.
                        isUnclear |= providerResult?.Success != true &&
                                     UnclearSubmission.NeedsConfirmation(trackedOrder) &&
                                     UnclearSubmission.IsUnfinished(trackedOrder);
                        SubmissionAttempt.Finish(trackedOrder);
                        trackedOrder.ExtendedData.Remove(UnclearSubmission.ExtendedDataKey);
                        if (isUnclear)
                        {
                            trackedOrder.FulfilmentRetryCount++;
                            FulfilmentRefusal.Record(trackedOrder, orderBeforeClaim!, wasInterrupted, isRefused: false);
                            await StopUntilConfirmedAsync(
                                db,
                                trackedOrder,
                                registeredProvider.Metadata.DisplayName,
                                providerException?.Message ?? providerResult?.ErrorMessage,
                                canFail);
                        }
                        else if (providerException != null)
                        {
                            trackedOrder.FulfilmentErrorMessage = providerException.Message;
                            FulfilmentRefusal.Record(
                                trackedOrder,
                                orderBeforeClaim!,
                                wasInterrupted,
                                isRefused: UnclearSubmission.NeverConnected(providerException),
                                parameters.IsConfirmedNotReceived);
                            trackedOrder.FulfilmentRetryCount++;
                            trackedOrder.DateUpdated = DateTime.UtcNow;

                            if (canFail && trackedOrder.FulfilmentRetryCount >= _settings.MaxRetryAttempts)
                            {
                                await OrderHoldState.SetStatusAsync(db, trackedOrder, OrderStatus.FulfilmentFailed, ct: CancellationToken.None);
                            }
                        }
                        else if (providerResult!.Success)
                        {
                            trackedOrder.FulfilmentProviderReference = providerResult.ProviderReference;
                            trackedOrder.FulfilmentSubmittedAt = DateTime.UtcNow;
                            trackedOrder.ExtendedData.Remove(FulfilmentRefusal.ExtendedDataKey);
                            if (trackedOrder.Status == OrderStatus.FulfilmentFailed && !isCancelled)
                            {
                                await OrderHoldState.SetStatusAsync(db, trackedOrder, OrderStatus.Processing);
                            }

                            RememberSentSkus(trackedOrder, request!);
                            await RememberOrderAsync(db, trackedOrder, CancellationToken.None);
                            trackedOrder.FulfilmentErrorMessage = isCancelled
                                ? "Order was cancelled while fulfilment submission was in flight; compensating 3PL cancellation triggered."
                                : null;
                            trackedOrder.DateUpdated = DateTime.UtcNow;

                            if (providerResult.ExtendedData.Count > 0)
                            {
                                foreach (var kvp in providerResult.ExtendedData)
                                {
                                    trackedOrder.ExtendedData[$"Fulfilment:{kvp.Key}"] = kvp.Value;
                                }
                            }
                        }
                        else
                        {
                            trackedOrder.FulfilmentErrorMessage = providerResult.ErrorMessage ?? "Failed to submit order to fulfilment provider.";
                            FulfilmentRefusal.Record(
                                trackedOrder, orderBeforeClaim!, wasInterrupted, providerResult.IsRefused, parameters.IsConfirmedNotReceived);
                            if (!string.IsNullOrWhiteSpace(providerResult.ErrorCode))
                            {
                                trackedOrder.ExtendedData["Fulfilment:ErrorCode"] = providerResult.ErrorCode;
                            }
                            trackedOrder.FulfilmentRetryCount++;
                            trackedOrder.DateUpdated = DateTime.UtcNow;

                            var isRetryableError = IsRetryableFulfilmentError(providerResult.ErrorCode);
                            if (!isRetryableError)
                            {
                                if (canFail)
                                {
                                    await OrderHoldState.SetStatusAsync(db, trackedOrder, OrderStatus.FulfilmentFailed, ct: CancellationToken.None);
                                }
                                // Prevent retry job from re-processing non-retryable failures.
                                trackedOrder.FulfilmentRetryCount = Math.Max(trackedOrder.FulfilmentRetryCount, _settings.MaxRetryAttempts);
                                logger.LogError(
                                    "Order {OrderId} fulfilment failed with non-retryable error code {ErrorCode}. Error: {Error}",
                                    orderId,
                                    providerResult.ErrorCode,
                                    providerResult.ErrorMessage);
                            }
                            else if (trackedOrder.FulfilmentRetryCount >= _settings.MaxRetryAttempts)
                            {
                                if (canFail)
                                {
                                    await OrderHoldState.SetStatusAsync(db, trackedOrder, OrderStatus.FulfilmentFailed, ct: CancellationToken.None);
                                }
                                logger.LogError("Order {OrderId} fulfilment failed after {RetryCount} attempts. Error: {Error}",
                                    orderId, trackedOrder.FulfilmentRetryCount, providerResult.ErrorMessage);
                            }
                            else
                            {
                                logger.LogWarning("Order {OrderId} fulfilment attempt {RetryCount} failed. Error: {Error}. Will retry.",
                                    orderId, trackedOrder.FulfilmentRetryCount, providerResult.ErrorMessage);
                            }
                        }

                        await db.SaveChangesAsync(CancellationToken.None);
                        return trackedOrder;
                    });
                    persistScope.Complete();
                }

                persistException = null;
                break;
            }
            catch (Exception ex) when (attempt < MaxOutcomePersistAttempts)
            {
                persistException = ex;
                var delayMs = attempt * 150;
                logger.LogWarning(
                    ex,
                    "Failed to persist fulfilment submission outcome for order {OrderId} (provider {ProviderKey}, reference {ProviderReference}, attempt {Attempt}/{MaxAttempts}). Retrying in {DelayMs}ms.",
                    orderId,
                    registeredProvider.Metadata.Key,
                    providerResult?.ProviderReference ?? "(none)",
                    attempt,
                    MaxOutcomePersistAttempts,
                    delayMs);
                await Task.Delay(delayMs, CancellationToken.None);
            }
            catch (Exception ex)
            {
                persistException = ex;
                logger.LogCritical(
                    ex,
                    "Failed to persist fulfilment submission outcome for order {OrderId} after {MaxAttempts} attempts. Provider={ProviderKey}, ProviderSuccess={ProviderSuccess}, ProviderReference={ProviderReference}, ProviderError={ProviderError}. Order will become eligible for stale-lease recovery after {LeaseMinutes}m.",
                    orderId,
                    MaxOutcomePersistAttempts,
                    registeredProvider.Metadata.Key,
                    providerResult?.Success ?? false,
                    providerResult?.ProviderReference ?? "(none)",
                    providerException?.Message ?? providerResult?.ErrorMessage ?? "(none)",
                    StaleSubmissionLease.TotalMinutes);
            }
        }

        if (persistException != null)
        {
            result.AddErrorMessage($"Failed to persist fulfilment submission outcome for order {orderId}: {persistException.Message}");
            return result;
        }

        if (persistedOrder == null)
        {
            result.AddErrorMessage($"Order {orderId} not found after submission.");
            return result;
        }

        if (isOvertaken)
        {
            logger.LogWarning(
                "A submission of order {OrderId} to {ProviderKey} failed after a newer one was started, so its result was ignored. Error: {Error}",
                orderId, registeredProvider.Metadata.Key, providerException?.Message ?? providerResult?.ErrorMessage);
            result.AddErrorMessage("This attempt took too long and failed. A newer attempt was already started.");
            result.ResultObject = persistedOrder;
            return result;
        }

        if (isRetryOfFailure && statusBeforeOutcome == OrderStatus.Processing)
        {
            statusBeforeOutcome = statusBeforeClaim;
        }
        else if (isRetryOfFailure)
        {
            await AnnounceClaimAsync();
        }

        await AnnounceStatusChangeAsync(
            persistedOrder, statusBeforeOutcome, persistedOrder.Status, OrderStatusChangeSource.FulfilmentSubmission);

        if (providerException != null)
        {
            result.AddErrorMessage($"Exception during fulfilment submission: {providerException.Message}");
            result.ResultObject = persistedOrder;
            return result;
        }

        if (providerResult!.Success)
        {
            if (cancelledInFlight)
            {
                if (!string.IsNullOrWhiteSpace(providerResult.ProviderReference) &&
                    registeredProvider.Metadata.SupportsOrderCancellation)
                {
                    try
                    {
                        var cancelRes = await registeredProvider.Provider.CancelOrderAsync(
                            providerResult.ProviderReference,
                            CancellationToken.None);
                        if (cancelRes.Success)
                        {
                            logger.LogWarning(
                                "Order {OrderId} was cancelled in-flight during submission to {ProviderKey}; compensating cancellation succeeded for reference {Reference}.",
                                orderId, registeredProvider.Metadata.Key, providerResult.ProviderReference);
                        }
                        else
                        {
                            logger.LogCritical(
                                "CRITICAL: Order {OrderId} was cancelled in-flight during submission to {ProviderKey} (reference {Reference}), and compensating 3PL cancellation FAILED: {Error}",
                                orderId, registeredProvider.Metadata.Key, providerResult.ProviderReference, cancelRes.ErrorMessage);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogCritical(
                            ex,
                            "CRITICAL: Order {OrderId} was cancelled in-flight during submission to {ProviderKey} (reference {Reference}), and compensating 3PL cancellation threw an exception.",
                            orderId, registeredProvider.Metadata.Key, providerResult.ProviderReference);
                    }
                }
                else
                {
                    logger.LogCritical(
                        "CRITICAL: Order {OrderId} was cancelled in-flight during submission to {ProviderKey} (reference {Reference}), but provider does not support automatic cancellation.",
                        orderId, registeredProvider.Metadata.Key, providerResult.ProviderReference);
                }

                result.ResultObject = persistedOrder;
                result.AddErrorMessage("Order was cancelled while fulfilment submission was in flight; compensating 3PL cancellation was requested.");
                return result;
            }

            logger.LogInformation("Order {OrderId} successfully submitted to {ProviderKey}. Reference: {Reference}",
                orderId, registeredProvider.Metadata.Key, providerResult.ProviderReference);

            result.ResultObject = persistedOrder;
            result.AddSuccessMessage($"Order submitted to {registeredProvider.Metadata.DisplayName}.");
            return result;
        }

        result.AddErrorMessage(providerResult.ErrorMessage ?? "Failed to submit order to fulfilment provider.");
        result.ResultObject = persistedOrder;
        return result;
    }

    private static bool IsSubmissionInProgress(Order order, DateTime staleCutoffUtc) =>
        UnclearSubmission.IsUnfinished(order) &&
        order.DateUpdated > staleCutoffUtc;

    private static bool IsStaleAttempt(Order order, DateTime staleCutoffUtc) =>
        UnclearSubmission.IsUnfinished(order) &&
        order.DateUpdated <= staleCutoffUtc;

    private static bool IsStaleSubmissionClaim(Order order, DateTime staleCutoffUtc) =>
        order.Status == OrderStatus.Processing &&
        IsStaleAttempt(order, staleCutoffUtc);

    // The statuses that the claim refuses.
    private static bool IsSendable(Order order) =>
        order.FulfillmentType != ShipmentType.LocalPickup &&
        order.Status is not (OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.Shipped or OrderStatus.Completed) &&
        order.Invoice is not ({ IsCancelled: true } or { IsDeleted: true });

    /// <summary>Stops the automatic retries and tells staff to ask the provider first.</summary>
    internal static async Task StopUntilConfirmedAsync(MerchelloDbContext db, Order order, string providerName, string? error, bool canFail)
    {
        order.ExtendedData[UnclearSubmission.ExtendedDataKey] = true;
        order.FulfilmentErrorMessage = UnclearSubmission.Describe(providerName, error);
        order.DateUpdated = DateTime.UtcNow;
        if (canFail)
        {
            await OrderHoldState.SetStatusAsync(db, order, OrderStatus.FulfilmentFailed);
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Order>> RetrySubmissionAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Order>();

        Order? order;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            order = await scope.ExecuteWithContextAsync(async db =>
                await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken));
            scope.Complete();
        }

        if (order == null)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
            return result;
        }

        if (order.FulfillmentType == ShipmentType.LocalPickup)
        {
            result.AddErrorMessage($"Order {orderId} is a local pickup order and cannot be submitted to an external fulfilment provider.");
            result.ResultObject = order;
            return result;
        }

        // Already has a provider reference - can't retry
        if (!string.IsNullOrEmpty(order.FulfilmentProviderReference))
        {
            result.AddWarningMessage("Order has already been submitted successfully.");
            result.ResultObject = order;
            return result;
        }

        // Can only retry failed orders, orders with errors, or stale in-flight submission claims
        var staleCutoffUtc = DateTime.UtcNow - StaleSubmissionLease;
        if (order.Status != OrderStatus.FulfilmentFailed &&
            string.IsNullOrEmpty(order.FulfilmentErrorMessage) &&
            !IsStaleSubmissionClaim(order, staleCutoffUtc))
        {
            result.AddErrorMessage("Order is not in a retryable state.");
            result.ResultObject = order;
            return result;
        }

        // Delegate directly to SubmitOrderAsync so provider checks occur before mutating order status,
        // avoiding stranding orders in Processing when provider resolution/validation fails.
        return await SubmitOrderAsync(orderId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Order>> CancelOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Order>();

        Order? order;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            order = await scope.ExecuteWithContextAsync(async db =>
                await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken));
            scope.Complete();
        }

        if (order == null)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
            return result;
        }

        // If no provider reference, nothing to cancel at 3PL
        if (string.IsNullOrEmpty(order.FulfilmentProviderReference))
        {
            logger.LogDebug("Order {OrderId} has no fulfilment provider reference. No 3PL cancellation needed.", orderId);
            result.ResultObject = order;
            return result;
        }

        // Get provider
        if (!order.FulfilmentProviderConfigurationId.HasValue)
        {
            result.AddWarningMessage("Order has no fulfilment provider configuration.");
            result.ResultObject = order;
            return result;
        }

        var storeScopeTarget = await StoreScopeFilterExtensions.ResolveStoreScopeTargetAsync(
            storeContext, order.StoreId, multiStoreService, cancellationToken);
        using var orderStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var registeredProvider = await providerManager.GetConfiguredProviderAsync(
            order.FulfilmentProviderConfigurationId.Value, cancellationToken);

        if (registeredProvider == null)
        {
            result.AddWarningMessage("Fulfilment provider configuration not found. Unable to cancel at 3PL.");
            result.ResultObject = order;
            return result;
        }

        if (!registeredProvider.Metadata.SupportsOrderCancellation)
        {
            logger.LogDebug("Provider {ProviderKey} does not support order cancellation.", registeredProvider.Metadata.Key);
            result.ResultObject = order;
            return result;
        }

        try
        {
            var cancelResult = await registeredProvider.Provider.CancelOrderAsync(
                order.FulfilmentProviderReference, cancellationToken);

            if (cancelResult.Success)
            {
                logger.LogInformation("Order {OrderId} cancelled at {ProviderKey}. Reference: {Reference}",
                    orderId, registeredProvider.Metadata.Key, order.FulfilmentProviderReference);
                result.AddSuccessMessage("Order cancelled at fulfilment provider.");
            }
            else
            {
                logger.LogWarning("Failed to cancel order {OrderId} at {ProviderKey}. Error: {Error}",
                    orderId, registeredProvider.Metadata.Key, cancelResult.ErrorMessage);
                result.AddWarningMessage($"Could not cancel at 3PL: {cancelResult.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception cancelling order {OrderId} at fulfilment provider", orderId);
            result.AddWarningMessage($"Exception during 3PL cancellation: {ex.Message}");
        }

        result.ResultObject = order;
        return result;
    }

    private static bool IsBehind(OrderStatus reported, OrderStatus current) => current switch
    {
        OrderStatus.Completed => reported is not (OrderStatus.Completed or OrderStatus.Cancelled),
        OrderStatus.Shipped => reported is not (OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.Cancelled),
        OrderStatus.PartiallyShipped => reported == OrderStatus.Processing,
        _ => false
    };

    internal const string StatusAllocatedQuantitiesExtendedDataKey = "Fulfilment:StatusAllocatedQuantities";

    /// <inheritdoc />
    public async Task<CrudResult<Order>> ProcessStatusUpdateAsync(FulfilmentStatusUpdate update, CancellationToken cancellationToken = default)
    {
        var resolvedOrderId = await ResolveOrderIdByProviderReferenceAsync(
            update.ProviderReference,
            update.ProviderConfigurationId,
            update.ProviderKey,
            cancellationToken);
        if (!resolvedOrderId.HasValue)
        {
            var notFound = new CrudResult<Order>();
            if (await IsForAnotherSiteAsync(update.OrderId, update.ProviderReference, cancellationToken))
            {
                notFound.AddWarningMessage($"Order '{update.OrderId}' does not belong here; the update was ignored.");
                return notFound;
            }

            notFound.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return notFound;
        }

        return await OrderShipmentLocks.ExecuteLockedAsync(
            resolvedOrderId.Value,
            () => ProcessStatusUpdateCoreAsync(resolvedOrderId.Value, update, cancellationToken),
            cancellationToken);
    }

    private async Task<CrudResult<Order>> ProcessStatusUpdateCoreAsync(
        Guid orderId,
        FulfilmentStatusUpdate update,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Order>();

        Order? order;
        OrderStatus oldStatus = default;
        OrderStatus effectiveTargetStatus = update.MappedStatus;
        var transitionRejected = false;
        var holdKept = false;
        var isBehind = false;
        var isNewProviderStatus = false;
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> pendingStockReleases = [];
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> pendingAllocationReversals = [];
        IReadOnlyList<OrderGood> leftWithStatus = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            order = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // A hold placed at the same moment must be seen here or written afterwards, never overwritten.
                await OrderRowLock.AcquireAsync(db, orderId, cancellationToken);

                var tracked = await db.Orders
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.Invoice)
                    .Include(o => o.LineItems)
                    .Include(o => o.Shipments)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

                if (tracked == null ||
                    tracked.FulfillmentType == ShipmentType.LocalPickup ||
                    string.IsNullOrEmpty(tracked.FulfilmentProviderReference))
                {
                    return null;
                }

                oldStatus = tracked.Status;
                await RememberOrderAsync(db, tracked, cancellationToken);
                effectiveTargetStatus = update.MappedStatus;

                // If a Shipped status arrives while active shipments only cover part of the order
                // (e.g. partial shipment processed right before status update in the same webhook),
                // keep PartiallyShipped and avoid prematurely allocating the unshipped remainder.
                if (effectiveTargetStatus == OrderStatus.Shipped && HasStrictlyPartialShipments(tracked))
                {
                    effectiveTargetStatus = OrderStatus.PartiallyShipped;
                }

                var reportedStatus = effectiveTargetStatus;

                // What has been sent stays sent. Only the cancellation of a recorded parcel moves an order back (see
                // MoveOrderBackAsync), so reading an old order, or one that staff changed, never does.
                isBehind = IsBehind(effectiveTargetStatus, oldStatus);
                if (isBehind)
                {
                    effectiveTargetStatus = oldStatus;
                }

                // Everything the provider reports is still recorded below, but a hold that belongs to staff stays.
                // A cancellation goes through: it stops the order rather than letting it continue.
                holdKept = oldStatus == OrderStatus.OnHold &&
                    reportedStatus is not (OrderStatus.OnHold or OrderStatus.Cancelled) &&
                    !await OrderHoldState.CanReleaseAsync(
                        db, tracked, OrderHoldOwner.FulfilmentProvider, cancellationToken);
                if (holdKept)
                {
                    effectiveTargetStatus = OrderStatus.OnHold;
                }

                // A hold the provider reports is its own, unless staff already hold the order.
                var holdOwner = oldStatus == OrderStatus.OnHold && effectiveTargetStatus == OrderStatus.OnHold
                    ? await OrderHoldState.GetOwnerAsync(db, tracked, cancellationToken)
                    : OrderHoldOwner.FulfilmentProvider;
                if (reportedStatus == OrderStatus.OnHold && holdOwner == OrderHoldOwner.PostPurchase)
                {
                    holdOwner = OrderHoldOwner.FulfilmentProvider;
                }

                if (oldStatus != effectiveTargetStatus && statusHandler != null)
                {
                    var canTransition = await statusHandler.CanTransitionAsync(tracked, effectiveTargetStatus, cancellationToken);
                    if (!canTransition)
                    {
                        transitionRejected = true;
                        return tracked;
                    }

                    await statusHandler.OnStatusChangingAsync(tracked, oldStatus, effectiveTargetStatus, cancellationToken);
                }

                await OrderHoldState.SetStatusAsync(db, tracked, effectiveTargetStatus, holdOwner, ct: cancellationToken);
                tracked.DateUpdated = DateTime.UtcNow;

                // Store provider status in extended data for reference
                isNewProviderStatus = !string.Equals(
                    tracked.ExtendedData.GetValueOrDefault("Fulfilment:ProviderStatus")?.UnwrapJsonElement()?.ToString(),
                    update.ProviderStatus,
                    StringComparison.Ordinal);
                tracked.ExtendedData["Fulfilment:ProviderStatus"] = update.ProviderStatus;
                tracked.ExtendedData["Fulfilment:StatusUpdatedAt"] = update.StatusDate.ToString("O", CultureInfo.InvariantCulture);

                if (!string.IsNullOrEmpty(update.ErrorMessage))
                {
                    tracked.FulfilmentErrorMessage = update.ErrorMessage;
                }
                else if (update.MappedStatus is OrderStatus.Processing or OrderStatus.PartiallyShipped or OrderStatus.Shipped or OrderStatus.Completed)
                {
                    // The provider is moving again: the problem it reported before is over.
                    tracked.FulfilmentErrorMessage = null;
                }

                // Update date fields and collect inventory adjustments based on status
                switch (reportedStatus)
                {
                    case OrderStatus.Processing:
                        tracked.ProcessingStartedDate ??= DateTime.UtcNow;
                        break;
                    case OrderStatus.Shipped:
                        tracked.ShippedDate ??= DateTime.UtcNow;
                        if (oldStatus is not (OrderStatus.Shipped or OrderStatus.Completed))
                        {
                            // Status-only polling transition to Shipped without shipment webhooks must allocate
                            // remaining unallocated physical reservations so ReservedStock is not permanently stranded.
                            leftWithStatus = await StatusStock.RecordAsync(db, tracked, cancellationToken);
                        }
                        break;
                    case OrderStatus.Completed:
                        if (holdKept)
                        {
                            tracked.ShippedDate ??= DateTime.UtcNow;
                        }
                        else
                        {
                            tracked.CompletedDate ??= DateTime.UtcNow;
                        }

                        if (oldStatus is not (OrderStatus.Shipped or OrderStatus.Completed))
                        {
                            leftWithStatus = await StatusStock.RecordAsync(db, tracked, cancellationToken);
                        }
                        break;
                    case OrderStatus.Cancelled:
                        tracked.CancelledDate = DateTime.UtcNow;
                        if (oldStatus != OrderStatus.Cancelled)
                        {
                            // Collect unshipped reservations FIRST while Preparing shipments are still counted as allocated
                            var goods = await LoadGoodsAsync(db, tracked, cancellationToken);
                            pendingStockReleases.AddRange(goods.All.Values
                                .Where(good => good.Reserved > 0 && tracked.WarehouseId != Guid.Empty)
                                .Select(good => (good.ProductId, tracked.WarehouseId, good.Reserved, good.LineId)));

                            // Cancel any Preparing shipments atomically and collect their allocated stock for reversal
                            var preparingShipments = (tracked.Shipments ?? [])
                                .Where(s => s.Status == ShipmentStatus.Preparing)
                                .ToList();
                            foreach (var prep in preparingShipments)
                            {
                                var newPrepVersion = Guid.NewGuid().ToByteArray();
                                var claimedPrep = await db.Shipments
                                    .Where(s => s.Id == prep.Id && s.Status == ShipmentStatus.Preparing)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(x => x.Status, ShipmentStatus.Cancelled)
                                        .SetProperty(x => x.RowVersion, newPrepVersion), cancellationToken);
                                if (claimedPrep > 0)
                                {
                                    prep.Status = ShipmentStatus.Cancelled;
                                    prep.RowVersion = newPrepVersion;
                                    var prepEntry = db.Entry(prep);
                                    if (prepEntry.State != EntityState.Detached)
                                    {
                                        prepEntry.Property(x => x.Status).OriginalValue = ShipmentStatus.Cancelled;
                                        prepEntry.Property(x => x.Status).IsModified = false;
                                        prepEntry.Property(x => x.RowVersion).OriginalValue = newPrepVersion;
                                        prepEntry.Property(x => x.RowVersion).IsModified = false;
                                    }

                                    var warehouseId = prep.WarehouseId != Guid.Empty ? prep.WarehouseId : tracked.WarehouseId;
                                    var (reserved, free) = ShipmentStock.TakeBack(goods, tracked, prep);
                                    pendingAllocationReversals.AddRange(reserved.Concat(free)
                                        .Where(_ => warehouseId != Guid.Empty)
                                        .Select(item => (item.ProductId, warehouseId, item.Quantity, item.LineId)));
                                    goods = goods.Refresh();
                                }
                            }
                        }
                        break;
                }

                await db.SaveChangesAsync(cancellationToken);
                return tracked;
            });
            scope.Complete();
        }

        if (order == null)
        {
            result.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return result;
        }

        if (transitionRejected)
        {
            logger.LogWarning(
                "Ignored invalid fulfilment status transition for order {OrderId} from {OldStatus} to {NewStatus} (provider status '{ProviderStatus}').",
                order.Id,
                oldStatus,
                update.MappedStatus,
                update.ProviderStatus);
            result.AddWarningMessage($"Order {order.Id} cannot transition from {oldStatus} to {update.MappedStatus}.");
            result.ResultObject = order;
            return result;
        }

        // Release reserved inventory and reverse Preparing shipment allocations outside the write scope when a 3PL cancels an order.
        // The status change is already committed: never observe the request token and isolate each line so an
        // aborted webhook request (or one failing line) can never strand the remaining stock adjustments.
        if (pendingStockReleases.Count > 0 && inventoryService != null)
        {
            foreach (var (productId, warehouseId, quantity, lineItemId) in pendingStockReleases)
            {
                try
                {
                    var releaseResult = await inventoryService.ReleaseReservationAsync(
                        productId,
                        warehouseId,
                        quantity,
                        CancellationToken.None);

                    if (!releaseResult.ResultObject)
                    {
                        logger.LogWarning(
                            "Failed to release reserved stock for cancelled fulfilment order {OrderId} line item {LineItemId}: {Error}",
                            order.Id,
                            lineItemId,
                            releaseResult.Messages.FirstOrDefault()?.Message);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Error releasing reserved stock for cancelled fulfilment order {OrderId} line item {LineItemId}",
                        order.Id,
                        lineItemId);
                }
            }
        }

        if (pendingAllocationReversals.Count > 0 && inventoryService != null)
        {
            foreach (var (productId, warehouseId, quantity, lineItemId) in pendingAllocationReversals)
            {
                try
                {
                    var reverseResult = await inventoryService.ReverseAllocationAsync(
                        productId,
                        warehouseId,
                        quantity,
                        CancellationToken.None);

                    if (!reverseResult.ResultObject)
                    {
                        logger.LogWarning(
                            "Failed to reverse Preparing shipment allocation for cancelled fulfilment order {OrderId} line item {LineItemId}: {Error}",
                            order.Id,
                            lineItemId,
                            reverseResult.Messages.FirstOrDefault()?.Message);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Error reversing Preparing shipment allocation for cancelled fulfilment order {OrderId} line item {LineItemId}",
                        order.Id,
                        lineItemId);
                }
            }
        }

        // Allocate remaining unshipped stock outside write scope on status-only Shipped/Completed transitions
        if (leftWithStatus.Count > 0 && inventoryService != null)
        {
            await new StatusStock(efCoreScopeProvider, inventoryService, logger).TakeAsync(order, leftWithStatus, update.MappedStatus);
        }

        if (oldStatus != effectiveTargetStatus && statusHandler != null)
        {
            await statusHandler.OnStatusChangedAsync(order, oldStatus, effectiveTargetStatus, cancellationToken);
        }

        await OrderStatusChangePublisher.PublishAsync(
            notificationPublisher, order, oldStatus, effectiveTargetStatus, OrderStatusChangeSource.FulfilmentStatus);

        if (notificationPublisher != null)
        {
            if (order.Invoice != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        order.Invoice,
                        AggregateChangeType.Updated,
                        AggregateChangeSource.Order,
                        order),
                    cancellationToken);
            }
        }

        if (holdKept)
        {
            // Polling reports the same status again and again; staff only need to hear about it once.
            logger.Log(
                isNewProviderStatus ? LogLevel.Warning : LogLevel.Debug,
                "Order {OrderId} stays on hold. The fulfilment provider reported {ReportedStatus} (provider status '{ProviderStatus}').",
                order.Id,
                update.MappedStatus,
                update.ProviderStatus);
            result.AddWarningMessage($"Order {order.Id} stays on hold; the provider status was recorded.");
        }
        else if (isBehind)
        {
            logger.Log(
                isNewProviderStatus ? LogLevel.Warning : LogLevel.Debug,
                "Order {OrderId} stays {Status}. The fulfilment provider reported {ReportedStatus} (provider status '{ProviderStatus}').",
                order.Id,
                order.Status,
                update.MappedStatus,
                update.ProviderStatus);
            result.AddWarningMessage(
                $"Order {order.Id} cannot transition from {oldStatus} to {update.MappedStatus}; the provider status was recorded.");
        }
        else
        {
            logger.LogInformation("Order {OrderId} status updated from {OldStatus} to {NewStatus} via provider update",
                order.Id, oldStatus, effectiveTargetStatus);
        }

        result.ResultObject = order;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> ProcessShipmentUpdateAsync(FulfilmentShipmentUpdate update, CancellationToken cancellationToken = default)
    {
        var resolvedOrderId = await ResolveOrderIdByProviderReferenceAsync(
            update.ProviderReference,
            update.ProviderConfigurationId,
            update.ProviderKey,
            cancellationToken);
        if (!resolvedOrderId.HasValue)
        {
            var notFound = new CrudResult<Shipment>();
            if (await IsForAnotherSiteAsync(update.OrderId, update.ProviderReference, cancellationToken))
            {
                notFound.AddWarningMessage($"Order '{update.OrderId}' does not belong here; the update was ignored.");
                return notFound;
            }

            notFound.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return notFound;
        }

        return await OrderShipmentLocks.ExecuteLockedAsync(
            resolvedOrderId.Value,
            () => ProcessParcelsCoreAsync(resolvedOrderId.Value, [update, .. update.OtherShipments ?? []], cancellationToken),
            cancellationToken);
    }

    private sealed record ParcelChange(Shipment Parcel, bool IsNew, ShipmentStatus Before, string? DescribedBefore)
    {
        public bool LeftAfterCancellation { get; init; }

        public bool IsDelivered { get; init; }

        public bool IsChanged => IsNew || DescribeParcel(Parcel) != DescribedBefore;
    }

    /// <summary>
    /// Applies what the provider says about one or more parcels of an order. The lines of every parcel, the stock and the
    /// order status all follow from the parcels that count afterwards, never from this update alone.
    /// </summary>
    private async Task<CrudResult<Shipment>> ProcessParcelsCoreAsync(
        Guid orderId,
        IReadOnlyList<FulfilmentShipmentUpdate> updates,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Shipment>();
        Order? order = null;
        string? orderLockError = null;
        OrderStatus previousOrderStatus = default;
        var wasSent = false;
        OrderStatus? movedBackFrom = null;
        List<ParcelChange> changes = [];
        Dictionary<string, int> stockChanges = [];
        Dictionary<string, int> alreadyReleased = [];
        Dictionary<string, int> reservationChanges = [];
        Dictionary<string, List<Shipment>> gainedBy = [];

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    order = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        changes = [];
                        stockChanges = [];
                        alreadyReleased = [];
                        movedBackFrom = null;
                        orderLockError = null;
                        await OrderRowLock.AcquireAsync(db, orderId, cancellationToken);

                        // Find the order within active store scope
                        var foundOrder = await db.Orders
                            .ApplyStoreScope(storeContext, o => o.StoreId)
                            .Include(o => o.Invoice)
                            .Include(o => o.Shipments)
                            .Include(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

                        if (foundOrder == null ||
                            foundOrder.FulfillmentType == ShipmentType.LocalPickup ||
                            string.IsNullOrEmpty(foundOrder.FulfilmentProviderReference))
                        {
                            return null;
                        }

                        previousOrderStatus = foundOrder.Status;
                        wasSent = OrderSeenBeforeSent.IsSent(foundOrder.Status, foundOrder.ShippedDate);
                        await RememberOrderAsync(db, foundOrder, cancellationToken);

                        // Cancelling gave the reservation back, so what is reserved now belongs to other orders.
                        var isOrderCancelled = foundOrder.Status == OrderStatus.Cancelled || foundOrder.Invoice?.IsCancelled == true;
                        var (lines, bundles) = await LoadShippableLinesAsync(db, foundOrder, cancellationToken);
                        var goodsBefore = OrderGoods.Create(foundOrder, bundles);
                        var takenBefore = GetTakenQuantities(foundOrder, lines, bundles);
                        var takenByParcel = (foundOrder.Shipments ?? [])
                            .ToDictionary(parcel => parcel.Id, parcel => OrderParcels.GetTaken(parcel, lines, bundles));
                        changes = (foundOrder.Shipments ?? [])
                            .Select(parcel => new ParcelChange(parcel, false, parcel.Status, DescribeParcel(parcel)))
                            .ToList();

                        var cancelled = await CancelParcelsAsync(db, foundOrder, updates, cancellationToken);
                        if (cancelled.Count > 0 && foundOrder.ExtendedData.ContainsKey(StatusAllocatedQuantitiesExtendedDataKey))
                        {
                            // What a cancelled parcel took comes back, so it no longer counts as taken by the status.
                            var takenByStatus = new Dictionary<string, int>(takenBefore, StringComparer.Ordinal);
                            foreach (var (key, quantity) in cancelled.SelectMany(parcel => takenByParcel[parcel.Id]))
                            {
                                takenByStatus[key] = Math.Max(0, takenByStatus.GetValueOrDefault(key) - quantity);
                            }

                            SaveQuantities(foundOrder, StatusAllocatedQuantitiesExtendedDataKey, takenByStatus);
                        }

                        var active = updates.Where(update => !update.IsCancelled).ToList();
                        if (cancelled.Count == 0 && active.Count == 0)
                        {
                            // Never recorded here, already cancelled, or delivered: nothing to undo.
                            changes = [];
                            await db.SaveChangesAsync(cancellationToken);
                            return foundOrder;
                        }

                        foreach (var update in active)
                        {
                            var change = RecordParcel(foundOrder, update, isOrderCancelled, updates.Count > 1);
                            var index = changes.FindIndex(x => x.Parcel.Id == change.Parcel.Id);
                            if (index >= 0)
                            {
                                changes[index] = change;
                                continue;
                            }

                            db.Shipments.Add(change.Parcel);
                            if (foundOrder.Shipments?.Contains(change.Parcel) != true)
                            {
                                (foundOrder.Shipments ??= []).Add(change.Parcel);
                            }

                            changes.Add(change);
                        }

                        OrderParcels.AssignLines(foundOrder, lines, bundles, GetTakenByStatus(foundOrder, lines, bundles));

                        var takenAfter = GetTakenQuantities(foundOrder, lines, bundles);
                        stockChanges = takenBefore.Keys.Union(takenAfter.Keys, StringComparer.Ordinal)
                            .Select(key => (Key: key, Quantity: takenAfter.GetValueOrDefault(key) - takenBefore.GetValueOrDefault(key)))
                            .Where(x => x.Quantity != 0 && foundOrder.WarehouseId != Guid.Empty)
                            .ToDictionary(x => x.Key, x => x.Quantity, StringComparer.Ordinal);

                        gainedBy = stockChanges.Where(x => x.Value > 0).ToDictionary(
                            x => x.Key,
                            x => changes
                                .Select(change => change.Parcel)
                                .Where(parcel => parcel.Status != ShipmentStatus.Cancelled &&
                                                 OrderParcels.GetTaken(parcel, lines, bundles).GetValueOrDefault(x.Key) >
                                                 (takenByParcel.GetValueOrDefault(parcel.Id)?.GetValueOrDefault(x.Key) ?? 0))
                                .ToList(),
                            StringComparer.Ordinal);
                        if (isOrderCancelled)
                        {
                            foreach (var (key, parcels) in gainedBy)
                            {
                                parcels.ForEach(parcel => OrderParcels.MarkNotTaken(parcel, [OrderParcels.ParseKey(key).LineId]));
                                stockChanges.Remove(key);
                            }
                        }
                        else
                        {
                            alreadyReleased = UpdateReleasedQuantities(foundOrder, stockChanges);
                            var goodsAfter = goodsBefore.Refresh();
                            reservationChanges = stockChanges.Keys.Where(goodsBefore.All.ContainsKey).ToDictionary(
                                key => key,
                                key => goodsAfter.All[key].Reserved - goodsBefore.All[key].Reserved,
                                StringComparer.Ordinal);
                        }

                        foreach (var change in changes.Where(change => change.LeftAfterCancellation))
                        {
                            foundOrder.FulfilmentErrorMessage = DescribeLeftAfterCancellation(change.Parcel);
                        }

                        // Never derive the order status written below from a status this scope did not read
                        // (for example an order cancelled on another node after the read above).
                        orderLockError = await ShipmentService.LockOrderStatusForShipmentWriteAsync(
                            db,
                            foundOrder,
                            previousOrderStatus,
                            cancellationToken);
                        if (orderLockError != null)
                        {
                            return null;
                        }

                        if (!isOrderCancelled && changes.Any(change =>
                                change.Before == ShipmentStatus.Shipped && change.Parcel.Status == ShipmentStatus.Cancelled))
                        {
                            await MoveOrderBackAsync(foundOrder, cancellationToken);
                            movedBackFrom = foundOrder.Status == previousOrderStatus ? null : previousOrderStatus;
                        }

                        await db.SaveChangesAsync(cancellationToken);

                        // Update order status based on shipments. A cancelled order stays cancelled.
                        if (!isOrderCancelled)
                        {
                            await UpdateOrderShipmentStatusInternalAsync(db, foundOrder, cancellationToken);
                        }

                        return foundOrder;
                    });

                    if (orderLockError == null)
                    {
                        scope.Complete();
                    }
                }

                if (orderLockError != null && attempt == 0)
                {
                    // The order changed after it was read: re-read it and re-apply the update against its committed state.
                    logger.LogInformation("Order {OrderId} changed while applying a fulfilment shipment update; retrying.", orderId);
                    continue;
                }

                break;
            }
            catch (DbUpdateException ex) when (attempt == 0 && IsProviderShipmentUniqueConstraintViolation(ex))
            {
                logger.LogInformation("Concurrent webhook insert detected for order {OrderId}; retrying as update.", orderId);
            }
        }

        if (orderLockError != null)
        {
            result.AddErrorMessage(orderLockError);
            return result;
        }

        if (order == null)
        {
            result.AddErrorMessage($"Order with provider reference '{updates[0].ProviderReference}' not found.");
            return result;
        }

        if (changes.Count == 0)
        {
            return result;
        }

        await ApplyParcelStockAsync(order, gainedBy, stockChanges, reservationChanges, alreadyReleased, result);
        await TellStaffAboutParcelsAsync(order, changes, previousOrderStatus, movedBackFrom, stockChanges, result);
        await PublishParcelChangesAsync(
            order,
            changes,
            previousOrderStatus,
            wasSent,
            replacesCancelledGoods: alreadyReleased.Values.Any(quantity => quantity > 0),
            FindProviderShipment(order, updates[0].ProviderShipmentId),
            cancellationToken);

        result.ResultObject = FindProviderShipment(order, updates[0].ProviderShipmentId) ?? changes.LastOrDefault(change => change.IsNew)?.Parcel;
        logger.LogInformation("Processed {Count} shipment updates for order {OrderId}. Shipment: {ShipmentId}, Tracking: {TrackingNumber}",
            updates.Count, order.Id, result.ResultObject?.Id, result.ResultObject?.TrackingNumber);
        return result;
    }

    /// <summary>
    /// Cancels the recorded parcels that the provider cancelled, and returns them.
    /// </summary>
    private static async Task<List<Shipment>> CancelParcelsAsync(
        MerchelloDbContext db,
        Order order,
        IReadOnlyList<FulfilmentShipmentUpdate> updates,
        CancellationToken cancellationToken)
    {
        List<Shipment> cancelled = [];
        foreach (var update in updates.Where(update => update.IsCancelled))
        {
            var parcel = FindProviderShipment(order, update.ProviderShipmentId);
            if (parcel is { Status: ShipmentStatus.Cancelled })
            {
                OrderParcels.MarkCancelledByProvider(parcel);
            }

            if (parcel is not { Status: ShipmentStatus.Preparing or ShipmentStatus.Shipped })
            {
                continue;
            }

            // Claim the change, so that a cancellation by staff on another node cannot give the stock back as well.
            var previousStatus = parcel.Status;
            var newVersion = Guid.NewGuid().ToByteArray();
            var claimed = await db.Shipments
                .Where(s => s.Id == parcel.Id && s.Status == previousStatus)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ShipmentStatus.Cancelled)
                    .SetProperty(x => x.RowVersion, newVersion), cancellationToken);
            if (claimed == 0)
            {
                continue;
            }

            parcel.Status = ShipmentStatus.Cancelled;
            parcel.RowVersion = newVersion;
            var entry = db.Entry(parcel);
            entry.Property(x => x.Status).OriginalValue = ShipmentStatus.Cancelled;
            entry.Property(x => x.Status).IsModified = false;
            entry.Property(x => x.RowVersion).OriginalValue = newVersion;
            entry.Property(x => x.RowVersion).IsModified = false;
            OrderParcels.MarkCancelledByProvider(parcel);
            cancelled.Add(parcel);
        }

        return cancelled;
    }

    /// <summary>
    /// Records a parcel or updates what is known about it. Its lines are worked out later, with those of the other parcels.
    /// </summary>
    private ParcelChange RecordParcel(Order order, FulfilmentShipmentUpdate update, bool isOrderCancelled, bool isOneOfAll)
    {
        var trackingUrl = SanitizeTrackingUrl(update.TrackingUrl);
        if (!string.IsNullOrWhiteSpace(update.TrackingUrl) && trackingUrl == null)
        {
            logger.LogWarning(
                "Ignored unsafe tracking URL from fulfilment provider for reference {ProviderReference}",
                update.ProviderReference);
        }

        // Prefer the indexed ProviderShipmentId column, with ExtendedData fallback for legacy rows
        var providerShipmentId = string.IsNullOrWhiteSpace(update.ProviderShipmentId) ? null : update.ProviderShipmentId.Trim();
        if (FindProviderShipment(order, providerShipmentId) is not { } parcel)
        {
            parcel = shipmentFactory.CreateFromWebhook(
                order,
                trackingNumber: update.TrackingNumber,
                trackingUrl: trackingUrl,
                carrier: update.Carrier,
                shippedDate: update.ShippedDate);
            parcel.ProviderShipmentId = providerShipmentId;
            if (providerShipmentId != null)
            {
                parcel.ExtendedData["Fulfilment:ProviderShipmentId"] = providerShipmentId;
            }

            OrderParcels.RememberContents(parcel, update.Items);
            return new ParcelChange(parcel, true, ShipmentStatus.Preparing, null)
            {
                LeftAfterCancellation = isOrderCancelled && parcel.Status == ShipmentStatus.Shipped,
                IsDelivered = update.IsDelivered
            };
        }

        var change = new ParcelChange(parcel, false, parcel.Status, DescribeParcel(parcel));
        parcel.Order ??= order;
        if (string.IsNullOrWhiteSpace(parcel.ProviderShipmentId))
        {
            parcel.ProviderShipmentId = providerShipmentId;
        }

        if (string.IsNullOrWhiteSpace(parcel.Address?.AddressOne) && order.Invoice?.ShippingAddress != null)
        {
            parcel.Address = order.Invoice.ShippingAddress;
        }

        parcel.TrackingNumber = update.TrackingNumber ?? parcel.TrackingNumber;
        parcel.TrackingUrl = trackingUrl ?? parcel.TrackingUrl;
        parcel.Carrier = update.Carrier ?? parcel.Carrier;
        if (isOneOfAll && update.Items is { Count: > 0 } && OrderParcels.HasContents(parcel))
        {
            // Read together with all other parcels, so it can say more than what was reported before.
            OrderParcels.RememberContents(parcel, update.Items);
        }

        if (update.ShippedDate.HasValue &&
            (parcel.Status == ShipmentStatus.Preparing || (isOrderCancelled && parcel.Status == ShipmentStatus.Cancelled)))
        {
            parcel.Status = ShipmentStatus.Shipped;
            parcel.ShippedDate = update.ShippedDate;
            change = change with { LeftAfterCancellation = isOrderCancelled, IsDelivered = update.IsDelivered };
        }

        return change;
    }

    /// <summary>
    /// Takes the goods of new parcels from stock and gives back those of cancelled ones. The parcels are already
    /// committed: never observe the request token, isolate each line, and record any failed line on its parcel so
    /// cancel/delete can never restore unallocated stock.
    /// </summary>
    private async Task ApplyParcelStockAsync(
        Order order,
        Dictionary<string, List<Shipment>> gainedBy,
        Dictionary<string, int> stockChanges,
        Dictionary<string, int> reservationChanges,
        Dictionary<string, int> takenAgain,
        CrudResult<Shipment> result)
    {
        if (inventoryService == null)
        {
            return;
        }

        // A finished or cancelled order waits for nothing, so its goods are free again. Any other order keeps them reserved.
        var isReservationOver = order.Status is OrderStatus.Completed or OrderStatus.Cancelled || order.Invoice?.IsCancelled == true;
        foreach (var (key, change) in stockChanges.Where(x => x.Value < 0))
        {
            var (lineId, productId) = OrderParcels.ParseKey(key);
            var toReserve = isReservationOver ? 0 : Math.Clamp(reservationChanges.GetValueOrDefault(key), 0, -change);
            await TryChangeStockAsync(lineId, () => toReserve == 0
                ? Task.FromResult(new CrudResult<bool> { ResultObject = true })
                : inventoryService.RestoreAllocationToReservationAsync(productId, order.WarehouseId, toReserve, CancellationToken.None));
            await TryChangeStockAsync(lineId, () => -change == toReserve
                ? Task.FromResult(new CrudResult<bool> { ResultObject = true })
                : inventoryService.ReverseAllocationAsync(productId, order.WarehouseId, -change - toReserve, CancellationToken.None));
        }

        // The parts of one line leave together: what is written down when it fails is the whole line.
        foreach (var line in stockChanges.Where(x => x.Value > 0).GroupBy(x => OrderParcels.ParseKey(x.Key).LineId))
        {
            var items = line
                .Select(x => new AllocateStockItem
                {
                    ProductId = OrderParcels.ParseKey(x.Key).ProductId,
                    Quantity = x.Value,
                    UnreservedQuantity = x.Value - Math.Clamp(-reservationChanges.GetValueOrDefault(x.Key), 0, x.Value)
                })
                .ToList();
            var error = await TryChangeStockAsync(line.Key, () => AllocateAsync(inventoryService, order.WarehouseId, items));
            if (error == null)
            {
                continue;
            }

            await GiveUpAgainAsync(order.Id, line.Select(x => x.Key).Where(key => takenAgain.GetValueOrDefault(key) > 0).ToDictionary(key => key, key => takenAgain[key]));
            foreach (var parcel in line.SelectMany(x => gainedBy.GetValueOrDefault(x.Key) ?? []).DistinctBy(parcel => parcel.Id))
            {
                await MarkUnallocatedLineItemsOnShipmentAsync(parcel.Id, [line.Key], CancellationToken.None);
                result.AddWarningMessage(
                    $"Shipment {parcel.Id} saved, but stock allocation failed for line item {line.Key}: {error}");
            }
        }

        async Task<string?> TryChangeStockAsync(Guid lineId, Func<Task<CrudResult<bool>>> change)
        {
            try
            {
                var stockResult = await change();
                if (stockResult.ResultObject)
                {
                    return null;
                }

                var error = stockResult.Messages.FirstOrDefault()?.Message ?? "Stock allocation failed.";
                logger.LogWarning("Failed to change stock for order {OrderId} line item {LineItemId}: {Error}", order.Id, lineId, error);
                return error;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error changing stock for order {OrderId} line item {LineItemId}", order.Id, lineId);
                return "Stock allocation failed.";
            }
        }
    }

    internal static Task<CrudResult<bool>> AllocateAsync(IInventoryService inventory, Guid warehouseId, IReadOnlyList<AllocateStockItem> items) =>
        items is [{ UnreservedQuantity: 0 } item]
            ? inventory.AllocateStockAsync(item.ProductId, warehouseId, item.Quantity, CancellationToken.None)
            : inventory.AllocateStockAsync(
                new AllocateStockParameters { WarehouseId = warehouseId, Items = items }, CancellationToken.None);

    private async Task TellStaffAboutParcelsAsync(
        Order order,
        IReadOnlyList<ParcelChange> changes,
        OrderStatus previousOrderStatus,
        OrderStatus? movedBackFrom,
        Dictionary<string, int> stockChanges,
        CrudResult<Shipment> result)
    {
        foreach (var change in changes.Where(change => change.LeftAfterCancellation))
        {
            await AddStaffNoteAsync(order.InvoiceId, DescribeLeftAfterCancellation(change.Parcel));
            result.AddWarningMessage($"Order {order.Id} is cancelled; the shipment was recorded and stock was not changed.");
        }

        var isShortWhenCompleted = previousOrderStatus == OrderStatus.Completed && stockChanges.Values.Any(quantity => quantity < 0);
        if (movedBackFrom == null && !isShortWhenCompleted)
        {
            return;
        }

        var parcels = string.Join(", ", changes
            .Where(change => change.Before != ShipmentStatus.Cancelled && change.Parcel.Status == ShipmentStatus.Cancelled)
            .Select(change => change.Parcel.TrackingNumber ?? change.Parcel.ProviderShipmentId));
        await AddStaffNoteAsync(order.InvoiceId, movedBackFrom == null
            ? $"The fulfilment provider cancelled a recorded parcel ({parcels}) of a completed order. The order stays completed and the " +
              "goods are back in stock. Check whether the customer still needs them. The customer was not told."
            : $"The fulfilment provider cancelled a recorded parcel ({parcels}). The order went back from {movedBackFrom} to {order.Status} " +
              "and the goods are reserved for it again. The customer was not told.");
    }

    private async Task PublishParcelChangesAsync(
        Order order,
        IReadOnlyList<ParcelChange> changes,
        OrderStatus previousOrderStatus,
        bool wasSent,
        bool replacesCancelledGoods,
        Shipment? reportedParcel,
        CancellationToken cancellationToken)
    {
        await OrderStatusChangePublisher.PublishAsync(
            notificationPublisher, order, previousOrderStatus, order.Status, OrderStatusChangeSource.Shipment);
        if (notificationPublisher == null)
        {
            return;
        }

        var isReplacement = replacesCancelledGoods ||
            changes.Any(change => change.Before != ShipmentStatus.Cancelled && change.Parcel.Status == ShipmentStatus.Cancelled);
        var isTracked = changes.Any(change => !change.IsNew && !string.IsNullOrWhiteSpace(change.Parcel.ProviderShipmentId));

        // Whoever has the parcel needs no "on its way" message. An earlier version sent an order without the mark and did
        // not record its parcels, so all of them are old news. Only a parcel that the recorded ones leave no goods for is
        // new: it replaces one whose cancellation is still to come.
        bool IsNewsForCustomer(ParcelChange change) => !change.IsDelivered &&
            (!wasSent || isReplacement || OrderSeenBeforeSent.IsMarked(order) ||
             (isTracked && OrderParcels.IsSurplus(change.Parcel)));

        // A provider repeats what it already said; only a change is worth announcing.
        var changed = changes.Where(change => change.IsChanged).ToList();
        foreach (var change in changed)
        {
            var (parcel, isNew, before, _) = change;
            var isOldNews = isNew ? !IsNewsForCustomer(change) : change.IsDelivered && parcel.Status == ShipmentStatus.Shipped;
            if (isNew)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentCreatedNotification(parcel) { SuppressCustomerMessages = isOldNews },
                    cancellationToken);
            }
            else if (parcel.Status != ShipmentStatus.Cancelled)
            {
                await notificationPublisher.PublishAsync(new ShipmentSavedNotification(parcel), cancellationToken);
            }

            if (before != parcel.Status)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentStatusChangedNotification(parcel, before, parcel.Status)
                    {
                        SuppressCustomerMessages = parcel.Status == ShipmentStatus.Cancelled || isOldNews
                    },
                    cancellationToken);
            }
        }

        if (order.Invoice == null)
        {
            return;
        }

        foreach (var (parcel, isNew, _, _) in changed)
        {
            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    order.Invoice,
                    isNew ? AggregateChangeType.Created : AggregateChangeType.Updated,
                    AggregateChangeSource.Shipment,
                    parcel),
                cancellationToken);
        }

        if (changed.Count == 0 && previousOrderStatus != order.Status)
        {
            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    order.Invoice, AggregateChangeType.Updated, AggregateChangeSource.Order, reportedParcel ?? (object)order),
                cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Order>> GetOrdersForPollingAsync(Guid providerConfigId, CancellationToken cancellationToken = default)
    {
        // Orders that a store sent before it had its own row point at the global row. A store row that uses the global
        // settings is the same 3PL account, so it polls those orders too.
        var globalAccountRow = (await providerManager.GetProvidersAsync(cancellationToken) ?? [])
            .Select(p => p.Configuration)
            .FirstOrDefault(c => c is { StoreId: not null, UsesGlobalConfiguration: true } && c.Id == providerConfigId);
        var globalStoreId = globalAccountRow?.StoreId;
        var globalKey = globalAccountRow?.ProviderKey.ToLowerInvariant();

        using var scope = efCoreScopeProvider.CreateScope();
        var orders = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Where(o => o.FulfilmentProviderConfigurationId == providerConfigId ||
                            (globalStoreId != null &&
                             o.StoreId == globalStoreId &&
                             db.ProviderConfigurations
                                 .OfType<FulfilmentProviderConfiguration>()
                                 .Any(c => c.Id == o.FulfilmentProviderConfigurationId &&
                                           c.StoreId == null &&
                                           c.ProviderKey.ToLower() == globalKey)))
                .Where(o => o.Status == OrderStatus.Processing ||
                            o.Status == OrderStatus.OnHold ||
                            o.Status == OrderStatus.PartiallyShipped ||
                            o.Status == OrderStatus.Shipped)
                .Where(o => !string.IsNullOrEmpty(o.FulfilmentProviderReference))
                .AsNoTracking()
                .ToListAsync(cancellationToken));
        scope.Complete();
        return orders;
    }

    /// <inheritdoc />
    public async Task<FulfilmentProviderConfiguration?> ResolveProviderForWarehouseAsync(Guid warehouseId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await ResolveProviderForWarehouseInternalAsync(db, warehouseId, cancellationToken));
        scope.Complete();
        return result;
    }

    private static async Task<FulfilmentProviderConfiguration?> ResolveProviderForWarehouseInternalAsync(
        MerchelloDbContext db,
        Guid warehouseId,
        CancellationToken cancellationToken)
    {
        var warehouse = await db.Warehouses
            .Include(w => w.FulfilmentProviderConfiguration)
            .Include(w => w.Supplier)
            .ThenInclude(s => s!.DefaultFulfilmentProviderConfiguration)
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

        if (warehouse == null)
        {
            return null;
        }

        // Hierarchical resolution: Warehouse override > Supplier default
        return await FulfilmentProviderLink.GetSharedAsync(
            db,
            warehouse.FulfilmentProviderConfiguration ?? warehouse.Supplier?.DefaultFulfilmentProviderConfiguration,
            cancellationToken);
    }

    /// <summary>
    /// Gets orders that are ready for retry based on retry count and delay.
    /// </summary>
    [CrossStoreQuery("FulfilmentRetryJob retries the orders of every store, each one inside the scope of its own store.")]
    public async Task<IReadOnlyList<Order>> GetOrdersReadyForRetryAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var staleCutoff = now - StaleSubmissionLease;

        using var scope = efCoreScopeProvider.CreateScope();
        var orders = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .Where(o => o.FulfillmentType != ShipmentType.LocalPickup)
                .Where(o => string.IsNullOrEmpty(o.FulfilmentProviderReference))
                .Where(o => o.FulfilmentRetryCount < _settings.MaxRetryAttempts)
                .Where(o => o.Invoice != null && !o.Invoice.IsCancelled && !o.Invoice.IsDeleted)
                // The address of an erased customer is gone
                .Where(o => !db.Customers.Any(c => c.Id == o.Invoice!.CustomerId && c.IsAnonymized))
                .Where(o =>
                    (o.FulfilmentProviderConfigurationId != null &&
                     (((o.Status == OrderStatus.Processing || o.Status == OrderStatus.FulfilmentFailed) &&
                       !string.IsNullOrEmpty(o.FulfilmentErrorMessage) &&
                       !db.Shipments.Any(s => s.OrderId == o.Id && s.Status != ShipmentStatus.Cancelled)) ||
                      (o.Status == OrderStatus.Processing &&
                       string.IsNullOrEmpty(o.FulfilmentErrorMessage) &&
                       o.DateUpdated <= staleCutoff))) ||
                    // Not sent because something failed before the provider was asked. Its record is checked below.
                    (o.FulfilmentProviderConfigurationId == null &&
                     (o.Status == OrderStatus.Pending ||
                      o.Status == OrderStatus.ReadyToFulfill ||
                      o.Status == OrderStatus.Processing) &&
                     !string.IsNullOrEmpty(o.FulfilmentErrorMessage) &&
                     !db.Shipments.Any(s => s.OrderId == o.Id && s.Status != ShipmentStatus.Cancelled)))
                .AsNoTracking()
                .ToListAsync(cancellationToken));
        scope.Complete();

        // Filter by delay (done in memory as delay calculation depends on retry count).
        // Stale in-flight claims have already exceeded StaleSubmissionLease and are immediately eligible.
        // An order that may be at the provider already waits for a person.
        return orders.Where(o =>
            !UnclearSubmission.NeedsConfirmation(o) &&
            !UnsentOrder.IsStoppedByRefund(o) &&
            (o.FulfilmentProviderConfigurationId.HasValue || UnsentOrder.IsForTheJob(o))).Where(o =>
        {
            if (IsStaleSubmissionClaim(o, staleCutoff))
            {
                return true;
            }

            var lastAttempt = o.DateUpdated;
            var delay = _settings.GetNextRetryDelay(o.FulfilmentRetryCount - 1);
            return now >= lastAttempt.Add(delay);
        }).ToList();
    }

    private async Task<FulfilmentOrderRequest> BuildFulfilmentRequestInternalAsync(
        MerchelloDbContext db,
        Order order,
        FulfilmentProviderConfiguration providerConfig,
        CancellationToken cancellationToken)
    {
        // Get invoice for customer details
        var invoice = order.Invoice;
        if (invoice == null)
        {
            invoice = await db.Invoices
                .Include(i => i.BillingAddress)
                .Include(i => i.ShippingAddress)
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == order.InvoiceId, cancellationToken);
        }

        var lineItems = order.LineItems;
        if (lineItems == null)
        {
            lineItems = await db.LineItems
                .Where(li => li.OrderId == order.Id)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
        }

        var shippableLines = lineItems.Where(IsShippableLineItem).ToList();
        var shippableProductIds = shippableLines
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        // Preload ExplodeComponents bundles so 3PL fulfilment payloads contain exact pickable component SKUs
        var explodedBundles = await LoadExplodedBundlesAsync(
            db, shippableProductIds, cancellationToken, OrderBundles.Read(order.ExtendedData));

        var fulfilmentLineItems = new List<FulfilmentLineItem>();
        foreach (var li in shippableLines)
        {
            if (li.ProductId.HasValue && explodedBundles.TryGetValue(li.ProductId.Value, out var comps) && comps.Any(c => !c.IsDigital))
            {
                // Allocate the bundle's unit price proportionally across component SKUs for 3PL customs/commercial invoices
                var bundleStoreUnitPrice = li.AmountInStoreCurrency ?? (
                    invoice != null &&
                    !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                    !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                    !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                    invoice.PricingExchangeRate is > 0m
                        ? Math.Round(li.Amount * invoice.PricingExchangeRate.Value, 2, MidpointRounding.AwayFromZero)
                        : li.Amount);

                var totalWeight = comps.Sum(c => Math.Max(0m, c.ComponentRetailPrice) * Math.Max(1, c.QtyPerBundle));
                var totalUnits = comps.Sum(c => Math.Max(1, c.QtyPerBundle));
                var remainingBundleValue = li.Amount;
                var remainingStoreValue = bundleStoreUnitPrice;

                for (var idx = 0; idx < comps.Count; idx++)
                {
                    var comp = comps[idx];
                    var compQtyPerBundle = Math.Max(1, comp.QtyPerBundle);
                    var isLast = idx == comps.Count - 1;

                    decimal allocatedValuePerBundle;
                    decimal allocatedStoreValuePerBundle;
                    if (isLast)
                    {
                        allocatedValuePerBundle = Math.Max(0m, remainingBundleValue);
                        allocatedStoreValuePerBundle = Math.Max(0m, remainingStoreValue);
                    }
                    else
                    {
                        var share = totalWeight > 0m
                            ? (Math.Max(0m, comp.ComponentRetailPrice) * compQtyPerBundle) / totalWeight
                            : (decimal)compQtyPerBundle / Math.Max(1, totalUnits);
                        allocatedValuePerBundle = Math.Min(remainingBundleValue, Math.Round(li.Amount * share, 2, MidpointRounding.AwayFromZero));
                        allocatedStoreValuePerBundle = Math.Min(remainingStoreValue, Math.Round(bundleStoreUnitPrice * share, 2, MidpointRounding.AwayFromZero));
                        remainingBundleValue -= allocatedValuePerBundle;
                        remainingStoreValue -= allocatedStoreValuePerBundle;
                    }

                    if (comp.IsDigital)
                    {
                        // It keeps its share of the price, but there is nothing to pick.
                        continue;
                    }

                    var compUnitPrice = Math.Round(allocatedValuePerBundle / compQtyPerBundle, 2, MidpointRounding.AwayFromZero);
                    var compStoreUnitPrice = Math.Round(allocatedStoreValuePerBundle / compQtyPerBundle, 2, MidpointRounding.AwayFromZero);

                    var compExt = new Dictionary<string, object>(li.ExtendedData)
                    {
                        ["ParentBundleLineItemId"] = li.Id.ToString(),
                        ["ParentBundleSku"] = li.Sku ?? "",
                        ["ParentBundleName"] = li.Name ?? "",
                        [BundleComponentProductIdKey] = comp.ComponentId.ToString()
                    };

                    fulfilmentLineItems.Add(new FulfilmentLineItem
                    {
                        LineItemId = li.Id,
                        Sku = comp.Sku,
                        Name = comp.Name,
                        Quantity = compQtyPerBundle * Math.Max(1, li.Quantity),
                        UnitPrice = compUnitPrice,
                        UnitPriceInStoreCurrency = compStoreUnitPrice,
                        ExtendedData = compExt
                    });
                }

                continue;
            }

            fulfilmentLineItems.Add(new FulfilmentLineItem
            {
                LineItemId = li.Id,
                Sku = li.Sku ?? "",
                Name = li.Name ?? "",
                Quantity = li.Quantity,
                UnitPrice = li.Amount,
                UnitPriceInStoreCurrency = li.AmountInStoreCurrency ?? (
                    invoice != null &&
                    !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                    !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                    !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                    invoice.PricingExchangeRate is > 0m
                        ? Math.Round(li.Amount * invoice.PricingExchangeRate.Value, 2, MidpointRounding.AwayFromZero)
                        : li.Amount),
                ExtendedData = li.ExtendedData
            });
        }

        var shippingAddress = MapToFulfilmentAddress(invoice?.ShippingAddress);

        // Resolve 3PL shipping method via fallback chain
        var shippingServiceCode = ResolveShippingServiceCode(
            order,
            providerConfig.SettingsJson ?? providerConfig.GlobalSettingsWithoutSecretsJson);

        var isSupplierDirect = string.Equals(
            providerConfig.ProviderKey,
            SupplierDirectProviderDefaults.ProviderKey,
            StringComparison.OrdinalIgnoreCase);

        // Build extended data with supplier context (strip SupplierDirect:* for non-SupplierDirect providers)
        var extendedData = new Dictionary<string, object>();
        foreach (var kvp in order.ExtendedData)
        {
            if (!isSupplierDirect && kvp.Key.StartsWith("SupplierDirect:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            extendedData[kvp.Key] = kvp.Value;
        }

        // Load warehouse and supplier context
        if (order.WarehouseId != Guid.Empty)
        {
            var warehouse = await db.Warehouses
                .Include(w => w.Supplier)
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == order.WarehouseId, cancellationToken);

            if (warehouse != null)
            {
                extendedData["WarehouseId"] = warehouse.Id;
                extendedData["WarehouseName"] = warehouse.Name ?? "";

                if (warehouse.Supplier != null)
                {
                    extendedData["SupplierId"] = warehouse.Supplier.Id;
                    extendedData["SupplierName"] = warehouse.Supplier.Name;
                    extendedData["SupplierCode"] = warehouse.Supplier.Code ?? "";
                    extendedData["SupplierContactEmail"] = warehouse.Supplier.ContactEmail ?? "";

                    // Only attach SupplierDirect profile/credentials when submitting to Supplier Direct provider
                    if (isSupplierDirect && warehouse.Supplier.ExtendedData.Count > 0)
                    {
                        if (warehouse.Supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var profileObj))
                        {
                            var profileJson = profileObj?.UnwrapJsonElement()?.ToString();
                            if (!string.IsNullOrWhiteSpace(profileJson))
                            {
                                extendedData[SupplierDirectExtendedDataKeys.Profile] = profileJson;

                                var profile = SupplierDirectProfile.FromJson(profileJson);
                                if (profile != null)
                                {
                                    extendedData[SupplierDirectExtendedDataKeys.DeliveryMethod] = profile.DeliveryMethod.ToString();

                                    var emailRecipient = profile.EmailSettings?.RecipientEmail;
                                    if (!string.IsNullOrWhiteSpace(emailRecipient))
                                    {
                                        extendedData[SupplierDirectExtendedDataKeys.OrderEmail] = emailRecipient;
                                    }

                                    var ftpSettings = profile.FtpSettings;
                                    if (ftpSettings != null)
                                    {
                                        if (!string.IsNullOrWhiteSpace(ftpSettings.Host))
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.FtpHost] = ftpSettings.Host;
                                        }

                                        if (!string.IsNullOrWhiteSpace(ftpSettings.Username))
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.FtpUsername] = ftpSettings.Username;
                                        }

                                        if (!string.IsNullOrWhiteSpace(ftpSettings.Password))
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.FtpPassword] = ftpSettings.Password;
                                        }

                                        if (ftpSettings.Port.HasValue)
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.FtpPort] = ftpSettings.Port.Value.ToString(CultureInfo.InvariantCulture);
                                        }

                                        if (!string.IsNullOrWhiteSpace(ftpSettings.RemotePath))
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.FtpRemotePath] = ftpSettings.RemotePath;
                                        }

                                        if (!string.IsNullOrWhiteSpace(ftpSettings.HostFingerprint))
                                        {
                                            extendedData[SupplierDirectExtendedDataKeys.SftpHostFingerprint] = ftpSettings.HostFingerprint;
                                        }
                                    }
                                }
                            }
                        }

                        foreach (var kvp in warehouse.Supplier.ExtendedData)
                        {
                            // Prefix supplier data to avoid conflicts
                            if (kvp.Key.StartsWith("SupplierDirect:", StringComparison.OrdinalIgnoreCase))
                            {
                                extendedData[kvp.Key] = kvp.Value;
                            }
                        }
                    }
                }
            }
        }

        return new FulfilmentOrderRequest
        {
            OrderId = order.Id,
            OrderNumber = invoice?.InvoiceNumber ?? order.Id.ToString("N")[..8].ToUpperInvariant(),
            OrderDateUtc = order.DateCreated,
            LineItems = fulfilmentLineItems,
            ShippingAddress = shippingAddress,
            BillingAddress = invoice?.BillingAddress != null ? MapToFulfilmentAddress(invoice.BillingAddress) : null,
            CustomerEmail = invoice?.BillingAddress?.Email,
            CustomerPhone = invoice?.ShippingAddress?.Phone ?? invoice?.BillingAddress?.Phone,
            ShippingServiceCode = shippingServiceCode,
            CurrencyCode = invoice?.CurrencyCode,
            StoreCurrencyCode = invoice?.StoreCurrencyCode,
            RequestedDeliveryDate = order.RequestedDeliveryDate,
            InternalNotes = order.InternalNotes,
            CustomerNote = invoice?.CustomerNote,
            DeliveryInstructions = invoice?.DeliveryInstructions,
            IsGift = invoice?.IsGift ?? false,
            GiftMessage = invoice?.IsGift == true ? invoice.GiftMessage : null,
            ExtendedData = extendedData
        };
    }

    internal static string? ResolveShippingServiceCode(Order order, string? settingsJson)
    {
        if (string.IsNullOrEmpty(settingsJson)) return order.ShippingServiceCode;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(settingsJson);
            var root = doc.RootElement;

            // 1. Category inference (works for both flat-rate and dynamic)
            if (order.ShippingServiceCategory.HasValue)
            {
                var categoryKey = $"ServiceCategoryMapping_{order.ShippingServiceCategory.Value}";
                if (root.TryGetProperty(categoryKey, out var categoryMapping))
                {
                    var code = categoryMapping.GetString();
                    if (!string.IsNullOrEmpty(code)) return code;
                }
            }

            // 2. DefaultShippingMethod
            if (root.TryGetProperty("DefaultShippingMethod", out var defaultVal))
            {
                var code = defaultVal.GetString();
                if (!string.IsNullOrEmpty(code)) return code;
            }
        }
        catch (System.Text.Json.JsonException) { /* fall through */ }

        // 3. Raw carrier code (last resort)
        return order.ShippingServiceCode;
    }

    private static FulfilmentAddress MapToFulfilmentAddress(Locality.Models.Address? address)
    {
        if (address == null)
        {
            return new FulfilmentAddress
            {
                AddressOne = "",
                TownCity = "",
                PostalCode = "",
                CountryCode = ""
            };
        }

        var countyStateCode = !string.IsNullOrWhiteSpace(address.CountyState?.RegionCode)
            ? address.CountyState.RegionCode
            : (!string.IsNullOrWhiteSpace(address.CountyState?.Name) ? address.CountyState.Name : null);
        var countyStateName = !string.IsNullOrWhiteSpace(address.CountyState?.Name)
            ? address.CountyState.Name
            : (!string.IsNullOrWhiteSpace(address.CountyState?.RegionCode) ? address.CountyState.RegionCode : null);

        var countryCode = address.CountryCode ?? "";
        var countryName = ResolveCountryName(address.Country, countryCode);

        return new FulfilmentAddress
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne ?? "",
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity ?? "",
            CountyState = countyStateCode,
            CountyStateName = countyStateName,
            PostalCode = address.PostalCode ?? "",
            CountryCode = countryCode,
            CountryName = countryName,
            Phone = address.Phone
        };
    }

    private static string? ResolveCountryName(string? explicitCountryName, string? countryCode)
    {
        if (!string.IsNullOrWhiteSpace(explicitCountryName))
        {
            return explicitCountryName.Trim();
        }

        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return null;
        }

        var normalized = countryCode.Trim().ToUpperInvariant();
        if (Locality.Data.LocalityData.AdditionalCountries.TryGetValue(normalized, out var additionalName))
        {
            return additionalName;
        }

        if (normalized.Length == 2 && char.IsAsciiLetter(normalized[0]) && char.IsAsciiLetter(normalized[1]))
        {
            try
            {
                return new RegionInfo(normalized).EnglishName;
            }
            catch (ArgumentException)
            {
                // Ignore unrecognized ISO region codes
            }
        }

        return null;
    }

    /// <param name="remembered">
    /// What the bundles held when the order was placed. The order gets those parts when the bundle has other ones now.
    /// </param>
    private static async Task<Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice, bool IsDigital)>>> LoadExplodedBundlesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken,
        Dictionary<Guid, List<BundlePart>>? remembered = null)
    {
        Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice, bool IsDigital)>> explodedBundles = [];
        if (productIds.Count == 0)
        {
            return explodedBundles;
        }

        var bundleProducts = await db.Products
            .AsNoTracking()
            .Where(p => productIds.Contains(p.Id) &&
                        p.IsBundle &&
                        p.BundleFulfilmentMode == Products.Models.BundleFulfilmentMode.ExplodeComponents)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        var bundleIds = productIds
            .Where(id => remembered?.GetValueOrDefault(id) is { } parts ? parts.Count > 0 : bundleProducts.Contains(id))
            .Distinct();
        foreach (var bundleId in bundleIds)
        {
            var leafQuantities = new Dictionary<Guid, int>();
            var queue = new Queue<(Guid ProdId, int Mult, HashSet<Guid> Path)>();
            queue.Enqueue((bundleId, 1, [bundleId]));
            var visited = 0;
            while (queue.Count > 0 && visited < 256)
            {
                var (curr, mult, path) = queue.Dequeue();
                visited++;
                var comps = await db.ProductBundleComponents
                    .AsNoTracking()
                    .Include(c => c.ComponentProduct)
                    .Where(c => c.BundleProductId == curr && !c.IsOptional && c.Quantity > 0)
                    .OrderBy(c => c.SortOrder)
                    .ToListAsync(cancellationToken);
                foreach (var comp in comps)
                {
                    var nextQty = Math.Max(1, comp.Quantity) * mult;
                    if (comp.ComponentProduct is { IsBundle: true, BundleFulfilmentMode: Products.Models.BundleFulfilmentMode.ExplodeComponents } &&
                        !path.Contains(comp.ComponentProductId))
                    {
                        var nextPath = new HashSet<Guid>(path) { comp.ComponentProductId };
                        queue.Enqueue((comp.ComponentProductId, nextQty, nextPath));
                    }
                    else
                    {
                        leafQuantities[comp.ComponentProductId] = leafQuantities.GetValueOrDefault(comp.ComponentProductId) + nextQty;
                    }
                }
            }

            var soldParts = remembered?.GetValueOrDefault(bundleId) ?? [];
            if (leafQuantities.Count > 0 || soldParts.Count > 0)
            {
                var leafIds = leafQuantities.Keys.Union(soldParts.Select(part => part.ProductId)).ToList();
                var leafMeta = await db.Products
                    .AsNoTracking()
                    .Where(p => leafIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.Sku, p.Name, p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc, p.ProductRoot.IsDigitalProduct })
                    .ToDictionaryAsync(p => p.Id, cancellationToken);

                // Digital parts are not remembered, so an unchanged bundle is read from the catalogue
                if (soldParts.Count > 0 &&
                    !soldParts.ToDictionary(part => part.ProductId, part => part.Quantity).OrderBy(part => part.Key).SequenceEqual(
                        leafQuantities.Where(part => leafMeta.GetValueOrDefault(part.Key)?.IsDigitalProduct == false).OrderBy(part => part.Key)))
                {
                    leafQuantities = soldParts.ToDictionary(part => part.ProductId, part => part.Quantity);
                }

                var nowUtc = DateTime.UtcNow;
                explodedBundles[bundleId] = leafQuantities
                    .Where(kvp => leafMeta.ContainsKey(kvp.Key))
                    .Select(kvp =>
                    {
                        var meta = leafMeta[kvp.Key];
                        var effectivePrice = ProductSalePricingExtensions.GetEffectiveSalePricing(
                            meta.Price, meta.OnSale, meta.PreviousPrice, meta.SaleStartUtc, meta.SaleEndUtc, nowUtc).EffectivePrice;
                        return (kvp.Key, meta.Sku ?? "", meta.Name ?? "", kvp.Value, effectivePrice, meta.IsDigitalProduct);
                    })
                    .Concat(soldParts
                        .Where(part => !leafMeta.ContainsKey(part.ProductId))
                        .Select(part => (part.ProductId, part.Sku, part.Sku, part.Quantity, 0m, false)))
                    .ToList();
            }
        }

        return explodedBundles;
    }

    /// <summary>
    /// Whether an update names a Merchello order that is certainly not for this endpoint: no such order exists, or it
    /// belongs to another store that already knows its provider reference and is polled there. An order that is being
    /// submitted has no reference yet; its update must be sent again.
    /// </summary>
    private async Task<bool> IsForAnotherSiteAsync(Guid? orderId, string providerReference, CancellationToken cancellationToken)
    {
        if (orderId is not { } id)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var (exists, isElsewhere) = await scope.ExecuteWithContextAsync(async db =>
        {
            var order = await db.Orders.AsNoTracking()
                .Where(o => o.Id == id)
                .Select(o => new { o.FulfilmentProviderReference })
                .FirstOrDefaultAsync(cancellationToken);
            var isHere = order != null &&
                await db.Orders.ApplyStoreScope(storeContext, o => o.StoreId).AnyAsync(o => o.Id == id, cancellationToken);
            return (order != null, !isHere && order?.FulfilmentProviderReference == providerReference);
        });
        scope.Complete();

        if (!exists)
        {
            logger.LogInformation(
                "Ignored a fulfilment update for provider reference {ProviderReference}: order {OrderId} does not exist here.",
                providerReference, id);
        }
        else if (isElsewhere)
        {
            logger.LogWarning(
                "Ignored a fulfilment update for provider reference {ProviderReference}: order {OrderId} belongs to another store. " +
                "Send its webhooks to that store's own webhook address.",
                providerReference, id);
        }

        return !exists || isElsewhere;
    }

    private async Task<Guid?> ResolveOrderIdByProviderReferenceAsync(
        string? providerReference,
        Guid? providerConfigurationId,
        string? providerKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerReference))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var id = await scope.ExecuteWithContextAsync(async db =>
        {
            HashSet<Guid>? allowedConfigIds = null;
            if (providerConfigurationId.HasValue && providerConfigurationId.Value != Guid.Empty)
            {
                allowedConfigIds = [providerConfigurationId.Value];
                if (!string.IsNullOrWhiteSpace(providerKey))
                {
                    // Allow matching a Global configuration of the same ProviderKey when a Store Override shadows Global
                    var normalizedKey = providerKey.Trim();
                    var globalConfigIds = await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .AsNoTracking()
                        .Where(c => c.StoreId == null && c.ProviderKey == normalizedKey)
                        .Select(c => c.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var globalId in globalConfigIds)
                    {
                        allowedConfigIds.Add(globalId);
                    }
                }
            }

            IQueryable<Order> baseQuery = db.Orders
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Where(o => o.FulfillmentType != ShipmentType.LocalPickup &&
                            !string.IsNullOrEmpty(o.FulfilmentProviderReference));

            if (allowedConfigIds != null)
            {
                baseQuery = baseQuery.Where(o =>
                    o.FulfilmentProviderConfigurationId.HasValue &&
                    allowedConfigIds.Contains(o.FulfilmentProviderConfigurationId.Value));
            }

            var foundId = await baseQuery
                .Where(o => o.FulfilmentProviderReference == providerReference)
                .Select(o => (Guid?)o.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (!foundId.HasValue && Guid.TryParse(providerReference, out var parsedOrderId))
            {
                foundId = await baseQuery
                    .Where(o => o.Id == parsedOrderId)
                    .Select(o => (Guid?)o.Id)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            return foundId;
        });
        scope.Complete();
        return id;
    }

    private static bool HasStrictlyPartialShipments(Order order)
    {
        var activeShipments = (order.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .ToList();
        if (activeShipments.Count == 0)
        {
            return false;
        }

        var totalOrdered = (order.LineItems ?? [])
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);
        if (totalOrdered <= 0)
        {
            return false;
        }

        var totalCoveredByActiveShipments = activeShipments
            .SelectMany(s => s.LineItems ?? [])
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);

        return totalCoveredByActiveShipments > 0 && totalCoveredByActiveShipments < totalOrdered;
    }

    /// <summary>
    /// Goods that were given back to free stock after a completed order lost a parcel. The order has no reservation for
    /// them any more.
    /// </summary>
    internal const string ReleasedQuantitiesExtendedDataKey = "Fulfilment:ReleasedQuantities";

    internal static Dictionary<string, int> ReadQuantities(Order order, string extendedDataKey)
    {
        if (order.ExtendedData.TryGetValue(extendedDataKey, out var raw))
        {
            var json = raw?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    return JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new Dictionary<string, int>(StringComparer.Ordinal);
                }
                catch (JsonException)
                {
                    // Ignore malformed extended data
                }
            }
        }

        return new Dictionary<string, int>(StringComparer.Ordinal);
    }

    internal static void SaveQuantities(Order order, string extendedDataKey, Dictionary<string, int> quantities)
    {
        var map = quantities.Where(x => x.Value > 0).ToDictionary();
        if (map.Count == 0)
        {
            order.ExtendedData.Remove(extendedDataKey);
        }
        else
        {
            order.ExtendedData[extendedDataKey] = JsonSerializer.Serialize(map);
        }
    }

    /// <summary>
    /// What has left stock per line and product, with each bundle split into its parts: by parcels, or by a "shipped"
    /// status that came without them.
    /// </summary>
    private static Dictionary<string, int> GetTakenQuantities(
        Order order,
        IReadOnlyList<LineItem> lines,
        Dictionary<Guid, List<BundlePart>> bundles)
    {
        var taken = OrderParcels.GetTaken(order, lines, bundles);
        foreach (var (key, quantity) in GetTakenByStatus(order, lines, bundles))
        {
            taken[key] = Math.Max(quantity, taken.GetValueOrDefault(key));
        }

        return taken;
    }

    /// <summary>
    /// What a "shipped" status took. Earlier versions recorded a bundle under its own product.
    /// </summary>
    internal static Dictionary<string, int> GetTakenByStatus(
        Order order,
        IReadOnlyList<LineItem> lines,
        Dictionary<Guid, List<BundlePart>> explodedBundles)
    {
        var byStatus = ReadQuantities(order, StatusAllocatedQuantitiesExtendedDataKey);
        foreach (var line in lines)
        {
            if (line.ProductId.HasValue &&
                explodedBundles.TryGetValue(line.ProductId.Value, out var components) &&
                components.Count > 0 &&
                byStatus.Remove(OrderParcels.BuildKey(line.Id, line.ProductId.Value), out var bundles))
            {
                foreach (var component in components)
                {
                    var key = OrderParcels.BuildKey(line.Id, component.ProductId);
                    byStatus[key] = byStatus.GetValueOrDefault(key) + (bundles * component.Quantity);
                }
            }
        }

        return byStatus;
    }

    /// <summary>
    /// Records what a completed order gives up, and returns how much of what it takes now was given up before.
    /// </summary>
    private static Dictionary<string, int> UpdateReleasedQuantities(Order order, Dictionary<string, int> stockChanges)
    {
        var released = ReadQuantities(order, ReleasedQuantitiesExtendedDataKey);
        var takenAgain = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, change) in stockChanges)
        {
            if (change > 0)
            {
                takenAgain[key] = Math.Min(change, released.GetValueOrDefault(key));
                released[key] = released.GetValueOrDefault(key) - takenAgain[key];
            }
            else if (order.Status == OrderStatus.Completed)
            {
                released[key] = released.GetValueOrDefault(key) - change;
            }
        }

        SaveQuantities(order, ReleasedQuantitiesExtendedDataKey, released);
        return takenAgain;
    }

    /// <summary>
    /// What each product on the order consisted of when its stock was reserved, or when this version first handled the
    /// order. The provider sends those goods: a bundle or SKU that is edited later changes nothing for this order.
    /// </summary>
    private static async Task<Dictionary<Guid, List<BundlePart>>> LoadBundlesAsync(
        MerchelloDbContext db,
        Order order,
        IEnumerable<Guid> productIds,
        CancellationToken cancellationToken)
    {
        var bundles = OrderBundles.Read(order.ExtendedData);
        var unknown = productIds.Distinct().Where(id => !bundles.ContainsKey(id)).ToList();
        if (unknown.Count == 0)
        {
            return bundles;
        }

        var current = await LoadExplodedBundlesAsync(db, unknown, cancellationToken);
        foreach (var productId in unknown)
        {
            bundles[productId] = (current.GetValueOrDefault(productId) ?? [])
                .Where(part => !part.IsDigital)
                .Select(part => new BundlePart(part.ComponentId, part.Sku.Trim(), Math.Max(1, part.QtyPerBundle)))
                .ToList();
        }

        OrderBundles.Save(order.ExtendedData, bundles);
        return bundles;
    }

    private static async Task<(List<LineItem> Lines, Dictionary<Guid, List<BundlePart>> Bundles)> LoadShippableLinesAsync(
        MerchelloDbContext db,
        Order order,
        CancellationToken cancellationToken)
    {
        var lines = (order.LineItems ?? []).Where(IsShippableLineItem).ToList();
        var bundles = await LoadBundlesAsync(
            db, order, lines.Where(li => li.ProductId.HasValue).Select(li => li.ProductId!.Value), cancellationToken);
        return (lines, bundles);
    }

    /// <summary>
    /// Records what later reports must not depend on: that this version knew the order before it was sent, and what its
    /// bundles consisted of.
    /// </summary>
    private static async Task RememberOrderAsync(MerchelloDbContext db, Order order, CancellationToken cancellationToken)
    {
        OrderSeenBeforeSent.Mark(order, order.Status, order.ShippedDate);
        var productIds = await db.LineItems.AsNoTracking()
            .Where(li => li.OrderId == order.Id && li.ProductId != null)
            .Select(li => li.ProductId!.Value)
            .ToListAsync(cancellationToken);
        await LoadBundlesAsync(db, order, productIds, cancellationToken);
    }

    private const string BundleComponentProductIdKey = "BundleComponentProductId";

    /// <summary>
    /// The provider names the parts of a bundle in its reports by the SKU that it was sent, which can be newer than the one
    /// from when the order was placed.
    /// </summary>
    private static void RememberSentSkus(Order order, FulfilmentOrderRequest request)
    {
        var sentSkus = request.LineItems
            .Where(line => line.ExtendedData.ContainsKey(BundleComponentProductIdKey))
            .GroupBy(line => line.ExtendedData[BundleComponentProductIdKey].UnwrapJsonElement()?.ToString() ?? string.Empty)
            .ToDictionary(lines => lines.Key, lines => lines.First().Sku.Trim());
        var bundles = OrderBundles.Read(order.ExtendedData);
        if (bundles.Count == 0 || sentSkus.Count == 0)
        {
            return;
        }

        OrderBundles.Save(order.ExtendedData, bundles.ToDictionary(
            bundle => bundle.Key,
            bundle => bundle.Value
                .Select(part => sentSkus.TryGetValue(part.ProductId.ToString(), out var sku) ? part with { Sku = sku } : part)
                .ToList()));
    }

    /// <summary>
    /// Goods that the order had given up could not be taken again, so it still has no reservation for them.
    /// </summary>
    private async Task GiveUpAgainAsync(Guid orderId, Dictionary<string, int> quantities)
    {
        if (quantities.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
                var tracked = await db.Orders.SingleAsync(o => o.Id == orderId, CancellationToken.None);
                var released = ReadQuantities(tracked, ReleasedQuantitiesExtendedDataKey);
                foreach (var (key, quantity) in quantities)
                {
                    released[key] = released.GetValueOrDefault(key) + quantity;
                }

                SaveQuantities(tracked, ReleasedQuantitiesExtendedDataKey, released);
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to record goods without a reservation on order {OrderId}", orderId);
        }
    }

    private async Task MarkUnallocatedLineItemsOnShipmentAsync(
        Guid shipmentId,
        HashSet<Guid> failedLineItemIds,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var tracked = await db.Shipments.FirstOrDefaultAsync(s => s.Id == shipmentId, cancellationToken);
                if (tracked == null)
                {
                    return false;
                }

                OrderParcels.MarkNotTaken(tracked, failedLineItemIds);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to record unallocated line items on shipment {ShipmentId}", shipmentId);
        }
    }

    private static bool IsProviderShipmentUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (!string.IsNullOrWhiteSpace(message) &&
                (message.Contains("ProviderShipmentId", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("IX_merchelloShipments_OrderId_ProviderShipmentId", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("UNIQUE constraint failed: merchelloShipments", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("2601", StringComparison.Ordinal) ||
                 message.Contains("2627", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    internal static async Task<OrderGoods> LoadGoodsAsync(MerchelloDbContext db, Order order, CancellationToken cancellationToken)
    {
        var (_, bundles) = await LoadShippableLinesAsync(db, order, cancellationToken);
        return OrderGoods.Create(order, bundles);
    }

    /// <summary>
    /// Announces a change made around the call to the provider. A failing listener must not stop the submission.
    /// </summary>
    private async Task AnnounceStatusChangeAsync(
        Order order,
        OrderStatus oldStatus,
        OrderStatus newStatus,
        OrderStatusChangeSource source)
    {
        try
        {
            await OrderStatusChangePublisher.PublishAsync(notificationPublisher, order, oldStatus, newStatus, source);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to announce that order {OrderId} changed from {OldStatus} to {NewStatus}",
                order.Id, oldStatus, newStatus);
        }
    }

    private static string DescribeParcel(Shipment parcel) =>
        string.Join('|',
        [
            parcel.Status.ToString(), parcel.TrackingNumber, parcel.TrackingUrl, parcel.Carrier, parcel.ProviderShipmentId,
            .. parcel.LineItems.OrderBy(li => li.Id).Select(li => $"{li.Id}x{li.Quantity}"),
            parcel.ExtendedData.GetValueOrDefault(OrderParcels.BundleComponentsKey)?.UnwrapJsonElement()?.ToString()
        ]);

    private static string DescribeLeftAfterCancellation(Shipment shipment)
    {
        var tracking = string.IsNullOrWhiteSpace(shipment.TrackingNumber) ? "" : $" (tracking {shipment.TrackingNumber})";
        return $"The fulfilment provider sent a parcel{tracking} after this order was cancelled. The shipment was recorded, " +
               "the order stays cancelled and stock was not changed. Correct the stock, and stop the parcel or settle it with the customer.";
    }

    private async Task AddStaffNoteAsync(Guid invoiceId, string description)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);

                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None);
                if (invoice == null)
                {
                    return false;
                }

                invoice.Notes ??= [];
                invoice.Notes.Add(new InvoiceNote
                {
                    DateCreated = DateTime.UtcNow,
                    Author = "System",
                    VisibleToCustomer = false,
                    Description = description
                });
                invoice.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            // The order itself shows the same message.
            logger.LogError(ex, "Failed to add a staff note to invoice {InvoiceId}: {Note}", invoiceId, description);
        }
    }

    private static Shipment? FindProviderShipment(Order order, string? providerShipmentId) =>
        string.IsNullOrWhiteSpace(providerShipmentId) ? null : order.Shipments?.FirstOrDefault(s =>
            string.Equals(s.ProviderShipmentId, providerShipmentId.Trim(), StringComparison.Ordinal) ||
            (s.ExtendedData.TryGetValue("Fulfilment:ProviderShipmentId", out var id) &&
             string.Equals(id?.UnwrapJsonElement()?.ToString(), providerShipmentId.Trim(), StringComparison.Ordinal)));

    /// <summary>
    /// Moves a shipped order back when the parcels that are left no longer cover it. Call only when a parcel that was
    /// recorded as shipped has just been cancelled: a status that staff set later is theirs. Any other status stays.
    /// </summary>
    private async Task MoveOrderBackAsync(Order order, CancellationToken cancellationToken)
    {
        if (order.Status is not (OrderStatus.Shipped or OrderStatus.PartiallyShipped))
        {
            return;
        }

        var ordered = (order.LineItems ?? []).Where(IsShippableLineItem).Sum(li => li.Quantity);
        var left = (order.Shipments ?? []).Where(OrderParcels.HasLeft).ToList();
        var shipped = left.SelectMany(s => s.LineItems).Where(IsShippableLineItem).Sum(li => li.Quantity);
        var target = left.Count == 0 ? OrderStatus.Processing : OrderStatus.PartiallyShipped;
        var current = order.Status;
        if (shipped >= ordered || target == current)
        {
            return;
        }

        if (statusHandler != null)
        {
            await statusHandler.OnStatusChangingAsync(order, current, target, cancellationToken);
        }

        OrderHoldState.SetStatus(order, target);
        order.ShippedDate = null;

        if (statusHandler != null)
        {
            await statusHandler.OnStatusChangedAsync(order, current, target, cancellationToken);
        }
    }

    private async Task UpdateOrderShipmentStatusInternalAsync(
        MerchelloDbContext db,
        Order order,
        CancellationToken cancellationToken)
    {
        // Reload shipments
        var shipments = await db.Shipments
            .Where(s => s.OrderId == order.Id)
            .ToListAsync(cancellationToken);

        if (shipments.Count == 0)
        {
            return;
        }

        var lineItems = order.LineItems;
        if (lineItems == null)
        {
            lineItems = await db.LineItems
                .Where(li => li.OrderId == order.Id)
                .ToListAsync(cancellationToken);
        }

        var totalOrdered = lineItems
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);

        var totalShipped = shipments
            .Where(s => s.Status == ShipmentStatus.Shipped || s.Status == ShipmentStatus.Delivered)
            .SelectMany(s => s.LineItems ?? [])
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);

        if (totalOrdered <= 0)
        {
            return;
        }

        var oldStatus = order.Status;

        // A late shipment report never takes back a delivered order, nor one that has fully left.
        if (oldStatus == OrderStatus.Completed || (oldStatus == OrderStatus.Shipped && totalShipped < totalOrdered))
        {
            return;
        }

        // The shipment is recorded, but a hold that belongs to staff stays.
        if (oldStatus == OrderStatus.OnHold &&
            !await OrderHoldState.CanReleaseAsync(db, order, OrderHoldOwner.FulfilmentProvider, cancellationToken))
        {
            if (totalShipped >= totalOrdered && order.ShippedDate == null)
            {
                order.ShippedDate = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        if (totalShipped >= totalOrdered)
        {
            await OrderHoldState.SetStatusAsync(db, order, OrderStatus.Shipped, ct: cancellationToken);
            order.ShippedDate ??= DateTime.UtcNow;
        }
        else if (totalShipped > 0)
        {
            await OrderHoldState.SetStatusAsync(db, order, OrderStatus.PartiallyShipped, ct: cancellationToken);
        }

        if (oldStatus != order.Status)
        {
            order.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation("Order {OrderId} status updated from {OldStatus} to {NewStatus} based on shipments",
                order.Id, oldStatus, order.Status);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsDuplicateWebhookAsync(Guid providerConfigId, string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var isDuplicate = await scope.ExecuteWithContextAsync(async db =>
            await db.FulfilmentWebhookLogs
                .AnyAsync(l => l.ProviderConfigurationId == providerConfigId && l.MessageId == messageId, cancellationToken));
        scope.Complete();
        return isDuplicate;
    }

    /// <inheritdoc />
    public async Task<bool> TryLogWebhookAsync(Guid providerConfigId, string messageId, string? eventType, string? payload, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            throw new ArgumentException("Webhook message ID cannot be empty.", nameof(messageId));
        }

        // Without an event type the webhook is not finished yet: CompleteWebhookLogAsync takes the mark away.
        return await InsertWebhookLogAsync(
                   providerConfigId, messageId, string.IsNullOrWhiteSpace(eventType) ? UnfinishedWebhook : eventType, payload, cancellationToken) ||
               await TakeOverInterruptedWebhookAsync(providerConfigId, messageId.Trim(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> IsWebhookInProgressAsync(Guid providerConfigId, string messageId, CancellationToken cancellationToken = default)
    {
        var resolvedMessageId = messageId.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var isFinished = await scope.ExecuteWithContextAsync(async db =>
            await db.FulfilmentWebhookLogs.AnyAsync(
                x => x.ProviderConfigurationId == providerConfigId && x.MessageId == resolvedMessageId && x.EventType != UnfinishedWebhook,
                cancellationToken));
        scope.Complete();

        // A delivery that fails takes its record away, so without a record it is not done either.
        return !isFinished;
    }

    private const string UnfinishedWebhook = "in progress";

    private static readonly TimeSpan InterruptedWebhookAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A webhook that is unfinished after this long was cut off, for example by a restart, so the next delivery may do it.
    /// </summary>
    private async Task<bool> TakeOverInterruptedWebhookAsync(Guid providerConfigId, string messageId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var cutOff = now - InterruptedWebhookAge;
        using var scope = efCoreScopeProvider.CreateScope();
        var claimed = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.FulfilmentWebhookLogs
                .Where(x => x.ProviderConfigurationId == providerConfigId &&
                            x.MessageId == messageId &&
                            x.EventType == UnfinishedWebhook &&
                            x.ProcessedAt < cutOff)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAt, now), cancellationToken));
        scope.Complete();
        return claimed > 0;
    }

    private async Task<bool> InsertWebhookLogAsync(
        Guid providerConfigId,
        string messageId,
        string? eventType,
        string? payload,
        CancellationToken cancellationToken)
    {
        var log = new FulfilmentWebhookLog
        {
            ProviderConfigurationId = providerConfigId,
            MessageId = messageId.Trim(),
            EventType = eventType,
            Payload = payload,
            ProcessedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(_settings.WebhookLogRetentionDays)
        };

        using var scope = efCoreScopeProvider.CreateScope();
        try
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.FulfilmentWebhookLogs.Add(log);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
            return true;
        }
        catch (DbUpdateException ex) when (IsDuplicateWebhookInsertException(ex))
        {
            logger.LogDebug("Duplicate fulfilment webhook ignored. ProviderConfig: {ProviderConfigId}, MessageId: {MessageId}",
                providerConfigId, messageId);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task CompleteWebhookLogAsync(Guid providerConfigId, string messageId, string? eventType, string? payload, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            throw new ArgumentException("Webhook message ID cannot be empty.", nameof(messageId));
        }

        var resolvedMessageId = messageId.Trim();
        var completedAt = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existing = await db.FulfilmentWebhookLogs
                .FirstOrDefaultAsync(x => x.ProviderConfigurationId == providerConfigId && x.MessageId == resolvedMessageId, cancellationToken);

            if (existing == null)
            {
                return false;
            }

            existing.EventType = !string.IsNullOrWhiteSpace(eventType)
                ? eventType.Trim()
                : existing.EventType == UnfinishedWebhook ? null : existing.EventType;
            if (payload != null)
            {
                existing.Payload = payload;
            }

            existing.ProcessedAt = completedAt;
            existing.ExpiresAt = completedAt.AddDays(_settings.WebhookLogRetentionDays);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    /// <inheritdoc />
    public async Task RemoveWebhookLogAsync(Guid providerConfigId, string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        var resolvedMessageId = messageId.Trim();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existing = await db.FulfilmentWebhookLogs
                .FirstOrDefaultAsync(x => x.ProviderConfigurationId == providerConfigId && x.MessageId == resolvedMessageId, cancellationToken);

            if (existing == null)
            {
                return false;
            }

            db.FulfilmentWebhookLogs.Remove(existing);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    /// <inheritdoc />
    public async Task LogWebhookAsync(Guid providerConfigId, string? messageId, string? eventType, string? payload, CancellationToken cancellationToken = default)
    {
        var resolvedMessageId = string.IsNullOrWhiteSpace(messageId)
            ? throw new ArgumentException("Webhook message ID cannot be empty.", nameof(messageId))
            : messageId.Trim();

        var inserted = await InsertWebhookLogAsync(providerConfigId, resolvedMessageId, eventType, payload, cancellationToken);
        if (!inserted)
        {
            throw new InvalidOperationException($"Webhook '{resolvedMessageId}' has already been logged.");
        }
    }

    private static bool IsDuplicateWebhookInsertException(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Cannot insert duplicate key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRetryableFulfilmentError(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            return true;
        }

        if (!Enum.TryParse<ErrorClassification>(errorCode, true, out var classification))
        {
            return true;
        }

        return SupplierDirectErrorClassifier.IsRetryable(classification);
    }

    internal static bool IsShippableLineItem(LineItem lineItem) =>
        lineItem.LineItemType is LineItemType.Product or LineItemType.Custom &&
        !IsDigitalLineItem(lineItem);

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData != null &&
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var val) &&
        val.UnwrapJsonElement() is true or "true" or "True";

    private static string? SanitizeTrackingUrl(string? trackingUrl)
    {
        if (string.IsNullOrWhiteSpace(trackingUrl))
        {
            return null;
        }

        var trimmed = trackingUrl.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? trimmed
            : null;
    }
}
