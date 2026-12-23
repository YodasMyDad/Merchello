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
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Services.Interfaces;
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
    private const string ExplodedBundleComponentsExtendedDataKey = "Fulfilment:ExplodedBundleComponents";
    private readonly FulfilmentSettings _settings = settings.Value;
    internal static readonly TimeSpan StaleSubmissionLease = TimeSpan.FromMinutes(15);
    private const int MaxOutcomePersistAttempts = 3;

    /// <inheritdoc />
    public async Task<CrudResult<Order>> SubmitOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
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
        // Allow retries when a previous attempt recorded an error or the in-flight claim lease has expired.
        if (IsSubmissionInProgress(order, staleCutoffUtc))
        {
            result.AddWarningMessage("Order submission is already in progress.");
            result.ResultObject = order;
            return result;
        }

        if (IsStaleSubmissionClaim(order, staleCutoffUtc))
        {
            logger.LogWarning(
                "Recovering stale fulfilment submission claim for order {OrderId} (last updated {DateUpdated:O}, lease {LeaseMinutes}m).",
                orderId,
                order.DateUpdated,
                StaleSubmissionLease.TotalMinutes);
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
        var registeredProvider = await providerManager.GetConfiguredProviderAsync(providerConfig.Id, cancellationToken);
        if (registeredProvider == null && providerConfig.StoreId == null && !string.IsNullOrWhiteSpace(providerConfig.ProviderKey))
        {
            // When the warehouse references a Global configuration but this store defines a Store Override
            // for the same provider key, FulfilmentProviderManager returns the store's override configuration.
            registeredProvider = await providerManager.GetProviderAsync(
                providerConfig.ProviderKey,
                requireEnabled: false,
                cancellationToken);
        }

        if (registeredProvider == null)
        {
            result.AddErrorMessage($"Fulfilment provider configuration {providerConfig.Id} not found.");
            return result;
        }

        var effectiveProviderConfig = registeredProvider.Configuration ?? providerConfig;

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
        Order? unclaimableOrder = null;
        var claimMissingOrder = false;
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            var claimTimestamp = DateTime.UtcNow;
            var claimStaleCutoff = claimTimestamp - StaleSubmissionLease;
            await claimScope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireAsync(db, orderId, cancellationToken);

                var claimedRows = await db.Orders
                    .Where(o => o.Id == orderId
                        && o.FulfillmentType != ShipmentType.LocalPickup
                        && o.Status != OrderStatus.Cancelled
                        && o.Status != OrderStatus.OnHold
                        && o.Status != OrderStatus.Shipped
                        && o.Status != OrderStatus.Completed
                        && !db.Invoices.Any(i => i.Id == o.InvoiceId && (i.IsCancelled || i.IsDeleted))
                        && (o.FulfilmentProviderReference == null || o.FulfilmentProviderReference == "")
                        && !(o.Status == OrderStatus.Processing
                             && o.FulfilmentProviderConfigurationId != null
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

                var claimedOrder = await db.Orders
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
                return true;
            });
            claimScope.Complete();
        }

        if (claimMissingOrder)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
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

                        if (providerException != null)
                        {
                            trackedOrder.FulfilmentErrorMessage = providerException.Message;
                            trackedOrder.FulfilmentRetryCount++;
                            trackedOrder.DateUpdated = DateTime.UtcNow;

                            if (canFail && trackedOrder.FulfilmentRetryCount >= _settings.MaxRetryAttempts)
                            {
                                OrderHoldState.SetStatus(trackedOrder, OrderStatus.FulfilmentFailed);
                            }
                        }
                        else if (providerResult!.Success)
                        {
                            trackedOrder.FulfilmentProviderReference = providerResult.ProviderReference;
                            trackedOrder.FulfilmentSubmittedAt = DateTime.UtcNow;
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
                                    OrderHoldState.SetStatus(trackedOrder, OrderStatus.FulfilmentFailed);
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
                                    OrderHoldState.SetStatus(trackedOrder, OrderStatus.FulfilmentFailed);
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

        await PublishHoldEndedAsync(persistedOrder, statusBeforeOutcome);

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

    private static bool HasUnresolvedInFlightClaim(Order order) =>
        order.Status == OrderStatus.Processing &&
        order.FulfilmentProviderConfigurationId.HasValue &&
        string.IsNullOrEmpty(order.FulfilmentProviderReference) &&
        string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage);

    private static bool IsSubmissionInProgress(Order order, DateTime staleCutoffUtc) =>
        HasUnresolvedInFlightClaim(order) &&
        order.DateUpdated > staleCutoffUtc;

    private static bool IsStaleSubmissionClaim(Order order, DateTime staleCutoffUtc) =>
        HasUnresolvedInFlightClaim(order) &&
        order.DateUpdated <= staleCutoffUtc;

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

    private const string StatusAllocatedQuantitiesExtendedDataKey = "Fulfilment:StatusAllocatedQuantities";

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
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> pendingStockReleases = [];
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> pendingAllocationReversals = [];
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> pendingStatusAllocations = [];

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
                effectiveTargetStatus = update.MappedStatus;

                // If a Shipped status arrives while active shipments only cover part of the order
                // (e.g. partial shipment processed right before status update in the same webhook),
                // keep PartiallyShipped and avoid prematurely allocating the unshipped remainder.
                if (effectiveTargetStatus == OrderStatus.Shipped && HasStrictlyPartialShipments(tracked))
                {
                    effectiveTargetStatus = OrderStatus.PartiallyShipped;
                }

                // Everything the provider reports is still recorded below, but a hold that belongs to staff stays.
                // A cancellation goes through: it stops the order rather than letting it continue.
                var reportedStatus = effectiveTargetStatus;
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

                OrderHoldState.SetStatus(tracked, effectiveTargetStatus, holdOwner);
                tracked.DateUpdated = DateTime.UtcNow;

                // Store provider status in extended data for reference
                tracked.ExtendedData["Fulfilment:ProviderStatus"] = update.ProviderStatus;
                tracked.ExtendedData["Fulfilment:StatusUpdatedAt"] = update.StatusDate.ToString("O", CultureInfo.InvariantCulture);

                if (!string.IsNullOrEmpty(update.ErrorMessage))
                {
                    tracked.FulfilmentErrorMessage = update.ErrorMessage;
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
                            await CollectUnshippedStockReleasesInternalAsync(db, tracked, pendingStatusAllocations, cancellationToken);
                            if (pendingStatusAllocations.Count > 0)
                            {
                                RecordStatusAllocatedQuantities(tracked, pendingStatusAllocations);
                            }
                        }
                        break;
                    case OrderStatus.Completed:
                        if (holdKept)
                        {
                            tracked.ShippedDate ??= DateTime.UtcNow;
                        }
                        else
                        {
                            tracked.CompletedDate = DateTime.UtcNow;
                        }

                        if (oldStatus is not (OrderStatus.Shipped or OrderStatus.Completed))
                        {
                            await CollectUnshippedStockReleasesInternalAsync(db, tracked, pendingStatusAllocations, cancellationToken);
                            if (pendingStatusAllocations.Count > 0)
                            {
                                RecordStatusAllocatedQuantities(tracked, pendingStatusAllocations);
                            }
                        }
                        break;
                    case OrderStatus.Cancelled:
                        tracked.CancelledDate = DateTime.UtcNow;
                        if (oldStatus != OrderStatus.Cancelled)
                        {
                            // Collect unshipped reservations FIRST while Preparing shipments are still counted as allocated
                            await CollectUnshippedStockReleasesInternalAsync(db, tracked, pendingStockReleases, cancellationToken);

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

                                    CollectShipmentAllocationsForReversal(prep, tracked, pendingAllocationReversals);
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
        if (pendingStatusAllocations.Count > 0 && inventoryService != null)
        {
            List<(Guid ProductId, int Quantity, Guid LineItemId)> failedStatusAllocations = [];
            foreach (var (productId, warehouseId, quantity, lineItemId) in pendingStatusAllocations)
            {
                try
                {
                    var allocResult = await inventoryService.AllocateStockAsync(
                        productId,
                        warehouseId,
                        quantity,
                        CancellationToken.None);

                    if (!allocResult.ResultObject)
                    {
                        failedStatusAllocations.Add((productId, quantity, lineItemId));
                        logger.LogWarning(
                            "Failed to allocate remaining stock for status-only {Status} fulfilment order {OrderId} line item {LineItemId}: {Error}",
                            update.MappedStatus,
                            order.Id,
                            lineItemId,
                            allocResult.Messages.FirstOrDefault()?.Message);
                    }
                }
                catch (Exception ex)
                {
                    failedStatusAllocations.Add((productId, quantity, lineItemId));
                    logger.LogError(
                        ex,
                        "Error allocating remaining stock for status-only {Status} fulfilment order {OrderId} line item {LineItemId}",
                        update.MappedStatus,
                        order.Id,
                        lineItemId);
                }
            }

            if (failedStatusAllocations.Count > 0)
            {
                await RevertFailedStatusAllocationsAsync(order.Id, failedStatusAllocations, CancellationToken.None);
            }
        }

        if (oldStatus != effectiveTargetStatus && statusHandler != null)
        {
            await statusHandler.OnStatusChangedAsync(order, oldStatus, effectiveTargetStatus, cancellationToken);
        }

        if (notificationPublisher != null)
        {
            if (oldStatus != effectiveTargetStatus)
            {
                await notificationPublisher.PublishAsync(
                    new OrderStatusChangedNotification(order, oldStatus, effectiveTargetStatus),
                    cancellationToken);
            }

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
            logger.LogWarning(
                "Order {OrderId} stays on hold. The fulfilment provider reported {ReportedStatus} (provider status '{ProviderStatus}').",
                order.Id,
                update.MappedStatus,
                update.ProviderStatus);
            result.AddWarningMessage($"Order {order.Id} stays on hold; the provider status was recorded.");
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
            notFound.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return notFound;
        }

        return await OrderShipmentLocks.ExecuteLockedAsync(
            resolvedOrderId.Value,
            () => ProcessShipmentUpdateCoreAsync(resolvedOrderId.Value, update, cancellationToken),
            cancellationToken);
    }

    private async Task<CrudResult<Shipment>> ProcessShipmentUpdateCoreAsync(
        Guid orderId,
        FulfilmentShipmentUpdate update,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Shipment>();
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];
        var isNewShipment = false;
        ShipmentStatus? previousShipmentStatus = null;
        OrderStatus previousOrderStatus = default;

        var sanitizedTrackingUrl = SanitizeTrackingUrl(update.TrackingUrl);
        if (!string.IsNullOrWhiteSpace(update.TrackingUrl) && sanitizedTrackingUrl == null)
        {
            logger.LogWarning(
                "Ignored unsafe tracking URL from fulfilment provider for reference {ProviderReference}",
                update.ProviderReference);
        }

        var normalizedProviderShipmentId = string.IsNullOrWhiteSpace(update.ProviderShipmentId)
            ? null
            : update.ProviderShipmentId.Trim();

        Order? order = null;
        Shipment? shipment = null;
        string? orderLockError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            allocations.Clear();
            isNewShipment = false;
            previousShipmentStatus = null;
            orderLockError = null;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (order, shipment) = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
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
                            return ((Order?)null, (Shipment?)null);
                        }

                        var readOrderStatus = foundOrder.Status;
                        previousOrderStatus = readOrderStatus;

                        // Check if shipment already exists (prefer indexed ProviderShipmentId column, with ExtendedData fallback for legacy rows)
                        var existingShipment = !string.IsNullOrWhiteSpace(normalizedProviderShipmentId)
                            ? foundOrder.Shipments?.FirstOrDefault(s =>
                                string.Equals(s.ProviderShipmentId, normalizedProviderShipmentId, StringComparison.Ordinal) ||
                                (s.ExtendedData.TryGetValue("Fulfilment:ProviderShipmentId", out var id) &&
                                 string.Equals(id?.UnwrapJsonElement()?.ToString(), normalizedProviderShipmentId, StringComparison.Ordinal)))
                            : null;

                        Shipment targetShipment;

                        if (existingShipment != null)
                        {
                            // Update existing shipment
                            targetShipment = existingShipment;
                            previousShipmentStatus = existingShipment.Status;
                            targetShipment.Order ??= foundOrder;
                            if (string.IsNullOrWhiteSpace(targetShipment.ProviderShipmentId) && !string.IsNullOrWhiteSpace(normalizedProviderShipmentId))
                            {
                                targetShipment.ProviderShipmentId = normalizedProviderShipmentId;
                            }
                            if (string.IsNullOrWhiteSpace(targetShipment.Address?.AddressOne) && foundOrder.Invoice?.ShippingAddress != null)
                            {
                                targetShipment.Address = foundOrder.Invoice.ShippingAddress;
                            }
                            targetShipment.TrackingNumber = update.TrackingNumber ?? targetShipment.TrackingNumber;
                            targetShipment.TrackingUrl = sanitizedTrackingUrl ?? targetShipment.TrackingUrl;
                            targetShipment.Carrier = update.Carrier ?? targetShipment.Carrier;

                            if (update.ShippedDate.HasValue && targetShipment.Status == ShipmentStatus.Preparing)
                            {
                                targetShipment.Status = ShipmentStatus.Shipped;
                                targetShipment.ShippedDate = update.ShippedDate;
                            }
                        }
                        else
                        {
                            isNewShipment = true;

                            // Create new shipment
                            targetShipment = shipmentFactory.CreateFromWebhook(
                                foundOrder,
                                trackingNumber: update.TrackingNumber,
                                trackingUrl: sanitizedTrackingUrl,
                                carrier: update.Carrier,
                                shippedDate: update.ShippedDate);

                            targetShipment.ProviderShipmentId = normalizedProviderShipmentId;
                            if (!string.IsNullOrWhiteSpace(normalizedProviderShipmentId))
                            {
                                targetShipment.ExtendedData["Fulfilment:ProviderShipmentId"] = normalizedProviderShipmentId;
                            }

                            var priorActiveShipments = (foundOrder.Shipments ?? [])
                                .Where(s => s.Status != ShipmentStatus.Cancelled)
                                .ToList();

                            var priorWholeShippedByLineId = new Dictionary<Guid, int>();
                            foreach (var priorLine in priorActiveShipments.SelectMany(s => s.LineItems ?? []))
                            {
                                priorWholeShippedByLineId[priorLine.Id] =
                                    priorWholeShippedByLineId.GetValueOrDefault(priorLine.Id) + priorLine.Quantity;
                            }

                            var statusAllocatedQuantities = ReadStatusAllocatedQuantities(foundOrder);

                            int ComputeNewAllocationDelta(Guid lineItemId, Guid productId, int priorQty, int shippedNow)
                            {
                                var statusAllocatedQty = statusAllocatedQuantities.GetValueOrDefault(
                                    BuildStatusAllocatedKey(lineItemId, productId));
                                var alreadyAllocated = Math.Max(priorQty, statusAllocatedQty);
                                return Math.Max(0, (priorQty + shippedNow) - alreadyAllocated);
                            }

                            // Assign line items to shipment
                            if (update.Items != null && update.Items.Count > 0)
                            {
                                var shippableOrderLines = (foundOrder.LineItems ?? [])
                                    .Where(IsShippableLineItem)
                                    .ToList();
                                var shippableProductIds = shippableOrderLines
                                    .Where(li => li.ProductId.HasValue)
                                    .Select(li => li.ProductId!.Value)
                                    .Distinct()
                                    .ToList();
                                var explodedBundles = await LoadExplodedBundlesAsync(db, shippableProductIds, cancellationToken);

                                var remainingBySku = update.Items
                                    .Where(i => !string.IsNullOrWhiteSpace(i.Sku) && i.QuantityShipped > 0)
                                    .GroupBy(i => i.Sku.Trim(), StringComparer.OrdinalIgnoreCase)
                                    .ToDictionary(g => g.Key, g => g.Sum(i => i.QuantityShipped), StringComparer.OrdinalIgnoreCase);

                                var componentSkusInBundles = explodedBundles.Values
                                    .SelectMany(comps => comps)
                                    .Where(c => !string.IsNullOrWhiteSpace(c.Sku))
                                    .Select(c => c.Sku.Trim())
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                                // Pass 1: Match direct order line items by SKU (always capping against remaining unshipped quantity)
                                foreach (var skuKey in remainingBySku.Keys.ToList())
                                {
                                    var availableQty = remainingBySku[skuKey];
                                    if (availableQty <= 0)
                                    {
                                        continue;
                                    }

                                    var matchingLines = shippableOrderLines
                                        .Where(li => string.Equals(li.Sku?.Trim(), skuKey, StringComparison.OrdinalIgnoreCase))
                                        .ToList();

                                    if (matchingLines.Count == 0)
                                    {
                                        continue;
                                    }

                                    var skuSharedWithBundleComponent = componentSkusInBundles.Contains(skuKey);
                                    if (!skuSharedWithBundleComponent && matchingLines.Count == 1)
                                    {
                                        var lineItem = matchingLines[0];
                                        var priorQty = priorWholeShippedByLineId.GetValueOrDefault(lineItem.Id);
                                        var unshipped = Math.Max(0, lineItem.Quantity - priorQty);
                                        var take = Math.Min(availableQty, unshipped);
                                        if (take > 0)
                                        {
                                            targetShipment.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(lineItem, take));
                                            if (lineItem.ProductId.HasValue && foundOrder.WarehouseId != Guid.Empty)
                                            {
                                                var deltaToAllocate = ComputeNewAllocationDelta(lineItem.Id, lineItem.ProductId.Value, priorQty, take);
                                                if (deltaToAllocate > 0)
                                                {
                                                    allocations.Add((lineItem.ProductId.Value, foundOrder.WarehouseId, deltaToAllocate, lineItem.Id));
                                                }
                                            }
                                            priorWholeShippedByLineId[lineItem.Id] = priorQty + take;
                                        }
                                        remainingBySku[skuKey] = Math.Max(0, availableQty - take);
                                        continue;
                                    }

                                    foreach (var lineItem in matchingLines)
                                    {
                                        if (availableQty <= 0)
                                        {
                                            break;
                                        }

                                        var priorQty = priorWholeShippedByLineId.GetValueOrDefault(lineItem.Id);
                                        var unshipped = Math.Max(0, lineItem.Quantity - priorQty);
                                        var take = Math.Min(availableQty, unshipped);
                                        if (take <= 0)
                                        {
                                            continue;
                                        }

                                        targetShipment.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(lineItem, take));
                                        if (lineItem.ProductId.HasValue && foundOrder.WarehouseId != Guid.Empty)
                                        {
                                            var deltaToAllocate = ComputeNewAllocationDelta(lineItem.Id, lineItem.ProductId.Value, priorQty, take);
                                            if (deltaToAllocate > 0)
                                            {
                                                allocations.Add((lineItem.ProductId.Value, foundOrder.WarehouseId, deltaToAllocate, lineItem.Id));
                                            }
                                        }

                                        priorWholeShippedByLineId[lineItem.Id] = priorQty + take;
                                        availableQty -= take;
                                    }

                                    remainingBySku[skuKey] = availableQty;
                                }

                                // Pass 2: Map remaining shipped component SKUs back to ExplodeComponents bundle line items
                                if (explodedBundles.Count > 0 && remainingBySku.Values.Any(q => q > 0))
                                {
                                    var priorBundleCompProgress = ReadPriorExplodedBundleComponentProgress(
                                        priorActiveShipments,
                                        shippableOrderLines,
                                        explodedBundles);

                                    var thisShipmentBundleComponents = new Dictionary<Guid, Dictionary<Guid, int>>();

                                    foreach (var bundleLine in shippableOrderLines)
                                    {
                                        if (!bundleLine.ProductId.HasValue ||
                                            !explodedBundles.TryGetValue(bundleLine.ProductId.Value, out var comps) ||
                                            comps.Count == 0)
                                        {
                                            continue;
                                        }

                                        var priorWholeBundles = priorWholeShippedByLineId.GetValueOrDefault(bundleLine.Id);
                                        if (priorWholeBundles >= bundleLine.Quantity)
                                        {
                                            continue;
                                        }

                                        priorBundleCompProgress.TryGetValue(bundleLine.Id, out var priorCompCounts);
                                        priorCompCounts ??= [];

                                        var shippedNowByCompId = new Dictionary<Guid, int>();
                                        foreach (var comp in comps)
                                        {
                                            if (string.IsNullOrWhiteSpace(comp.Sku))
                                            {
                                                continue;
                                            }

                                            var compSkuKey = comp.Sku.Trim();
                                            if (!remainingBySku.TryGetValue(compSkuKey, out var availableCompQty) || availableCompQty <= 0)
                                            {
                                                continue;
                                            }

                                            var totalRequiredCompQty = bundleLine.Quantity * Math.Max(1, comp.QtyPerBundle);
                                            var alreadyShippedCompQty = priorCompCounts.GetValueOrDefault(comp.ComponentId);
                                            var maxNeeded = Math.Max(0, totalRequiredCompQty - alreadyShippedCompQty);
                                            var take = Math.Min(availableCompQty, maxNeeded);
                                            if (take <= 0)
                                            {
                                                continue;
                                            }

                                            remainingBySku[compSkuKey] = availableCompQty - take;
                                            shippedNowByCompId[comp.ComponentId] = shippedNowByCompId.GetValueOrDefault(comp.ComponentId) + take;

                                            if (foundOrder.WarehouseId != Guid.Empty)
                                            {
                                                var deltaToAllocate = ComputeNewAllocationDelta(bundleLine.Id, comp.ComponentId, alreadyShippedCompQty, take);
                                                if (deltaToAllocate > 0)
                                                {
                                                    allocations.Add((comp.ComponentId, foundOrder.WarehouseId, deltaToAllocate, bundleLine.Id));
                                                }
                                            }
                                        }

                                        if (shippedNowByCompId.Count == 0)
                                        {
                                            continue;
                                        }

                                        thisShipmentBundleComponents[bundleLine.Id] = shippedNowByCompId;

                                        var cumulativeCompletedBundles = comps.Min(comp =>
                                        {
                                            var cumulativeCompQty =
                                                priorCompCounts.GetValueOrDefault(comp.ComponentId) +
                                                shippedNowByCompId.GetValueOrDefault(comp.ComponentId);
                                            return cumulativeCompQty / Math.Max(1, comp.QtyPerBundle);
                                        });
                                        cumulativeCompletedBundles = Math.Min(bundleLine.Quantity, cumulativeCompletedBundles);

                                        var newlyCompletedBundles = Math.Max(0, cumulativeCompletedBundles - priorWholeBundles);
                                        if (newlyCompletedBundles > 0)
                                        {
                                            targetShipment.LineItems.Add(
                                                LineItemFactory.CreateShipmentTrackingLineItem(bundleLine, newlyCompletedBundles));
                                            priorWholeShippedByLineId[bundleLine.Id] = priorWholeBundles + newlyCompletedBundles;
                                        }
                                    }

                                    if (thisShipmentBundleComponents.Count > 0)
                                    {
                                        targetShipment.ExtendedData[ExplodedBundleComponentsExtendedDataKey] =
                                            JsonSerializer.Serialize(thisShipmentBundleComponents);
                                    }
                                }
                            }
                            else if (foundOrder.LineItems != null)
                            {
                                // Full shipment fallback - cap every shippable item against remaining unshipped quantity
                                foreach (var li in foundOrder.LineItems.Where(IsShippableLineItem))
                                {
                                    var priorQty = priorWholeShippedByLineId.GetValueOrDefault(li.Id);
                                    var remaining = Math.Max(0, li.Quantity - priorQty);
                                    if (remaining <= 0)
                                    {
                                        continue;
                                    }

                                    targetShipment.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(li, remaining));
                                    if (li.ProductId.HasValue && foundOrder.WarehouseId != Guid.Empty)
                                    {
                                        var deltaToAllocate = ComputeNewAllocationDelta(li.Id, li.ProductId.Value, priorQty, remaining);
                                        if (deltaToAllocate > 0)
                                        {
                                            allocations.Add((li.ProductId.Value, foundOrder.WarehouseId, deltaToAllocate, li.Id));
                                        }
                                    }
                                    priorWholeShippedByLineId[li.Id] = priorQty + remaining;
                                }
                            }

                            db.Shipments.Add(targetShipment);
                        }

                        // Never derive the order status written below from a status this scope did not read
                        // (for example an order cancelled on another node after the read above).
                        orderLockError = await ShipmentService.LockOrderStatusForShipmentWriteAsync(
                            db,
                            foundOrder,
                            readOrderStatus,
                            cancellationToken);
                        if (orderLockError != null)
                        {
                            return ((Order?)null, (Shipment?)null);
                        }

                        await db.SaveChangesAsync(cancellationToken);

                        // Update order status based on shipments
                        await UpdateOrderShipmentStatusInternalAsync(db, foundOrder, cancellationToken);

                        return (foundOrder, targetShipment);
                    });

                    if (orderLockError == null)
                    {
                        scope.Complete();
                    }
                }

                if (orderLockError != null && attempt == 0)
                {
                    // The order changed after it was read: re-read it and re-apply the update against its committed state.
                    logger.LogInformation(
                        "Order {OrderId} changed while applying fulfilment shipment update '{ProviderShipmentId}'; retrying.",
                        orderId,
                        normalizedProviderShipmentId);
                    continue;
                }

                break;
            }
            catch (DbUpdateException ex) when (attempt == 0 &&
                                               !string.IsNullOrWhiteSpace(normalizedProviderShipmentId) &&
                                               IsProviderShipmentUniqueConstraintViolation(ex))
            {
                logger.LogInformation(
                    "Concurrent webhook insert detected for order {OrderId} provider shipment '{ProviderShipmentId}'; retrying as update.",
                    orderId,
                    normalizedProviderShipmentId);
            }
        }

        if (orderLockError != null)
        {
            result.AddErrorMessage(orderLockError);
            return result;
        }

        if (order == null || shipment == null)
        {
            result.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return result;
        }

        // Allocate stock for newly created webhook shipments outside write scope.
        // The shipment is already committed: never observe the request token, isolate each line, and record
        // any failed line items on the shipment so cancel/delete can never restore unallocated stock.
        if (isNewShipment && inventoryService != null && allocations.Count > 0)
        {
            var failedAllocationLineIds = new HashSet<Guid>();
            foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
            {
                string? allocationError = null;
                try
                {
                    var allocationResult = await inventoryService.AllocateStockAsync(
                        productId,
                        warehouseId,
                        quantity,
                        CancellationToken.None);

                    if (!allocationResult.ResultObject)
                    {
                        allocationError = allocationResult.Messages.FirstOrDefault()?.Message ?? "Stock allocation failed.";
                        logger.LogWarning(
                            "Failed to allocate stock for webhook shipment {ShipmentId} line item {LineItemId}: {Error}",
                            shipment.Id,
                            lineItemId,
                            allocationError);
                    }
                }
                catch (Exception ex)
                {
                    allocationError = "Stock allocation failed.";
                    logger.LogError(
                        ex,
                        "Stock allocation threw for webhook shipment {ShipmentId} line item {LineItemId}; recording the line as unallocated.",
                        shipment.Id,
                        lineItemId);
                }

                if (allocationError != null)
                {
                    failedAllocationLineIds.Add(lineItemId);
                    result.AddWarningMessage(
                        $"Shipment {shipment.Id} saved, but stock allocation failed for line item {lineItemId}: {allocationError}");
                }
            }

            if (failedAllocationLineIds.Count > 0)
            {
                await MarkUnallocatedLineItemsOnShipmentAsync(shipment.Id, failedAllocationLineIds, CancellationToken.None);
            }
        }

        await PublishHoldEndedAsync(order, previousOrderStatus);

        if (notificationPublisher != null)
        {
            if (isNewShipment)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentCreatedNotification(shipment),
                    cancellationToken);

                if (shipment.Status == ShipmentStatus.Shipped)
                {
                    await notificationPublisher.PublishAsync(
                        new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Preparing, ShipmentStatus.Shipped),
                        cancellationToken);
                }
            }
            else
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentSavedNotification(shipment),
                    cancellationToken);

                if (previousShipmentStatus.HasValue && previousShipmentStatus.Value != shipment.Status)
                {
                    await notificationPublisher.PublishAsync(
                        new ShipmentStatusChangedNotification(shipment, previousShipmentStatus.Value, shipment.Status),
                        cancellationToken);
                }
            }

            if (order.Invoice != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        order.Invoice,
                        isNewShipment ? AggregateChangeType.Created : AggregateChangeType.Updated,
                        AggregateChangeSource.Shipment,
                        shipment),
                    cancellationToken);
            }
        }

        logger.LogInformation("Processed shipment update for order {OrderId}. Shipment: {ShipmentId}, Tracking: {TrackingNumber}",
            order.Id, shipment.Id, shipment.TrackingNumber);

        result.ResultObject = shipment;
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Order>> GetOrdersForPollingAsync(Guid providerConfigId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var orders = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Where(o => o.FulfilmentProviderConfigurationId == providerConfigId)
                .Where(o => o.Status == OrderStatus.Processing ||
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
        return warehouse.FulfilmentProviderConfiguration
               ?? warehouse.Supplier?.DefaultFulfilmentProviderConfiguration;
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
                .Where(o => o.FulfilmentProviderConfigurationId != null)
                .Where(o => o.Invoice != null && !o.Invoice.IsCancelled && !o.Invoice.IsDeleted)
                .Where(o =>
                    ((o.Status == OrderStatus.Processing || o.Status == OrderStatus.FulfilmentFailed) &&
                     !string.IsNullOrEmpty(o.FulfilmentErrorMessage)) ||
                    (o.Status == OrderStatus.Processing &&
                     string.IsNullOrEmpty(o.FulfilmentErrorMessage) &&
                     o.DateUpdated <= staleCutoff))
                .AsNoTracking()
                .ToListAsync(cancellationToken));
        scope.Complete();

        // Filter by delay (done in memory as delay calculation depends on retry count).
        // Stale in-flight claims have already exceeded StaleSubmissionLease and are immediately eligible.
        return orders.Where(o =>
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
        var explodedBundles = await LoadExplodedBundlesAsync(db, shippableProductIds, cancellationToken);

        var fulfilmentLineItems = new List<FulfilmentLineItem>();
        foreach (var li in shippableLines)
        {
            if (li.ProductId.HasValue && explodedBundles.TryGetValue(li.ProductId.Value, out var comps) && comps.Count > 0)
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

                    var compUnitPrice = Math.Round(allocatedValuePerBundle / compQtyPerBundle, 2, MidpointRounding.AwayFromZero);
                    var compStoreUnitPrice = Math.Round(allocatedStoreValuePerBundle / compQtyPerBundle, 2, MidpointRounding.AwayFromZero);

                    var compExt = new Dictionary<string, object>(li.ExtendedData)
                    {
                        ["ParentBundleLineItemId"] = li.Id.ToString(),
                        ["ParentBundleSku"] = li.Sku ?? "",
                        ["ParentBundleName"] = li.Name ?? "",
                        ["BundleComponentProductId"] = comp.ComponentId.ToString()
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
        var shippingServiceCode = ResolveShippingServiceCode(order, providerConfig.SettingsJson);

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

    private static async Task<Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice)>>> LoadExplodedBundlesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken)
    {
        Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice)>> explodedBundles = [];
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

        foreach (var bundleId in bundleProducts)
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

            if (leafQuantities.Count > 0)
            {
                var leafIds = leafQuantities.Keys.ToList();
                var leafMeta = await db.Products
                    .AsNoTracking()
                    .Where(p => leafIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.Sku, p.Name, p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc })
                    .ToDictionaryAsync(p => p.Id, cancellationToken);

                var nowUtc = DateTime.UtcNow;
                explodedBundles[bundleId] = leafQuantities
                    .Where(kvp => leafMeta.ContainsKey(kvp.Key))
                    .Select(kvp =>
                    {
                        var meta = leafMeta[kvp.Key];
                        var effectivePrice = ProductSalePricingExtensions.GetEffectiveSalePricing(
                            meta.Price, meta.OnSale, meta.PreviousPrice, meta.SaleStartUtc, meta.SaleEndUtc, nowUtc).EffectivePrice;
                        return (kvp.Key, meta.Sku ?? "", meta.Name ?? "", kvp.Value, effectivePrice);
                    })
                    .ToList();
            }
        }

        return explodedBundles;
    }

    private static Dictionary<Guid, Dictionary<Guid, int>> ReadPriorExplodedBundleComponentProgress(
        List<Shipment> priorActiveShipments,
        List<LineItem> shippableOrderLines,
        Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice)>> explodedBundles)
    {
        var progress = new Dictionary<Guid, Dictionary<Guid, int>>();
        var orderLineById = shippableOrderLines.ToDictionary(li => li.Id);

        foreach (var shipment in priorActiveShipments)
        {
            if (shipment.ExtendedData.TryGetValue(ExplodedBundleComponentsExtendedDataKey, out var raw) &&
                raw?.UnwrapJsonElement()?.ToString() is { Length: > 0 } json)
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<Guid, int>>>(json);
                    if (parsed != null)
                    {
                        foreach (var (lineId, compMap) in parsed)
                        {
                            if (!progress.TryGetValue(lineId, out var agg))
                            {
                                agg = [];
                                progress[lineId] = agg;
                            }

                            foreach (var (compId, qty) in compMap)
                            {
                                if (qty > 0)
                                {
                                    agg[compId] = agg.GetValueOrDefault(compId) + qty;
                                }
                            }
                        }

                        continue;
                    }
                }
                catch (JsonException)
                {
                    // Fall through to whole-bundle tracking line items
                }
            }

            foreach (var shippedLine in shipment.LineItems ?? [])
            {
                if (shippedLine.Quantity <= 0 ||
                    !orderLineById.TryGetValue(shippedLine.Id, out var orderLine) ||
                    !orderLine.ProductId.HasValue ||
                    !explodedBundles.TryGetValue(orderLine.ProductId.Value, out var comps))
                {
                    continue;
                }

                if (!progress.TryGetValue(orderLine.Id, out var agg))
                {
                    agg = [];
                    progress[orderLine.Id] = agg;
                }

                foreach (var comp in comps)
                {
                    agg[comp.ComponentId] = agg.GetValueOrDefault(comp.ComponentId) + (shippedLine.Quantity * Math.Max(1, comp.QtyPerBundle));
                }
            }
        }

        return progress;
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

    private static string BuildStatusAllocatedKey(Guid lineItemId, Guid productId) =>
        $"{lineItemId:N}:{productId:N}";

    private static Dictionary<string, int> ReadStatusAllocatedQuantities(Order order)
    {
        if (order.ExtendedData.TryGetValue(StatusAllocatedQuantitiesExtendedDataKey, out var raw))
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

    private static void RecordStatusAllocatedQuantities(
        Order order,
        IReadOnlyList<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations)
    {
        var map = ReadStatusAllocatedQuantities(order);
        foreach (var (productId, _, quantity, lineItemId) in allocations)
        {
            if (quantity <= 0)
            {
                continue;
            }

            var key = BuildStatusAllocatedKey(lineItemId, productId);
            map[key] = map.GetValueOrDefault(key) + quantity;
        }

        order.ExtendedData[StatusAllocatedQuantitiesExtendedDataKey] = JsonSerializer.Serialize(map);
    }

    private async Task RevertFailedStatusAllocationsAsync(
        Guid orderId,
        IReadOnlyList<(Guid ProductId, int Quantity, Guid LineItemId)> failedAllocations,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (tracked == null)
            {
                return false;
            }

            var map = ReadStatusAllocatedQuantities(tracked);
            foreach (var (productId, quantity, lineItemId) in failedAllocations)
            {
                var key = BuildStatusAllocatedKey(lineItemId, productId);
                var updated = Math.Max(0, map.GetValueOrDefault(key) - quantity);
                if (updated == 0)
                {
                    map.Remove(key);
                }
                else
                {
                    map[key] = updated;
                }
            }

            if (map.Count == 0)
            {
                tracked.ExtendedData.Remove(StatusAllocatedQuantitiesExtendedDataKey);
            }
            else
            {
                tracked.ExtendedData[StatusAllocatedQuantitiesExtendedDataKey] = JsonSerializer.Serialize(map);
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private static void CollectShipmentAllocationsForReversal(
        Shipment shipment,
        Order order,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> reversals)
    {
        var warehouseId = shipment.WarehouseId != Guid.Empty ? shipment.WarehouseId : order.WarehouseId;
        if (warehouseId == Guid.Empty)
        {
            return;
        }

        HashSet<Guid>? unallocatedLineIds = null;
        if (shipment.ExtendedData.TryGetValue(ShipmentService.UnallocatedLineItemIdsExtendedDataKey, out var rawUnalloc))
        {
            var unallocJson = rawUnalloc?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(unallocJson))
            {
                try
                {
                    unallocatedLineIds = JsonSerializer.Deserialize<HashSet<Guid>>(unallocJson);
                }
                catch (JsonException)
                {
                    // Ignore malformed marker
                }
            }
        }

        var explodedBundleLineIds = new HashSet<Guid>();
        if (shipment.ExtendedData.TryGetValue(ExplodedBundleComponentsExtendedDataKey, out var rawBundleMap))
        {
            var json = rawBundleMap?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<Guid, int>>>(json);
                    if (parsed != null)
                    {
                        foreach (var (bundleLineId, components) in parsed)
                        {
                            explodedBundleLineIds.Add(bundleLineId);
                            if (unallocatedLineIds?.Contains(bundleLineId) == true)
                            {
                                continue;
                            }

                            foreach (var (componentProductId, qty) in components)
                            {
                                if (componentProductId != Guid.Empty && qty > 0)
                                {
                                    reversals.Add((componentProductId, warehouseId, qty, bundleLineId));
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Fall back to shipment.LineItems below
                }
            }
        }

        var orderLinesById = (order.LineItems ?? []).ToDictionary(li => li.Id);
        foreach (var line in (shipment.LineItems ?? []).Where(li => li.Quantity > 0 && IsShippableLineItem(li)))
        {
            if (explodedBundleLineIds.Contains(line.Id) || unallocatedLineIds?.Contains(line.Id) == true)
            {
                continue;
            }

            var productId = line.ProductId;
            if (!productId.HasValue && orderLinesById.TryGetValue(line.Id, out var sourceLine))
            {
                productId = sourceLine.ProductId;
            }

            if (productId.HasValue)
            {
                reversals.Add((productId.Value, warehouseId, line.Quantity, line.Id));
            }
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

                tracked.ExtendedData[ShipmentService.UnallocatedLineItemIdsExtendedDataKey] =
                    JsonSerializer.Serialize(failedLineItemIds);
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

    private static async Task CollectUnshippedStockReleasesInternalAsync(
        MerchelloDbContext db,
        Order order,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> releases,
        CancellationToken cancellationToken)
    {
        if (order.WarehouseId == Guid.Empty || order.LineItems == null || order.LineItems.Count == 0)
        {
            return;
        }

        var shippableLines = order.LineItems.Where(IsShippableLineItem).ToList();
        if (shippableLines.Count == 0)
        {
            return;
        }

        var activeShipments = (order.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .ToList();

        var shippedByLineId = new Dictionary<Guid, int>();
        foreach (var shippedLine in activeShipments.SelectMany(s => s.LineItems ?? []))
        {
            shippedByLineId[shippedLine.Id] = shippedByLineId.GetValueOrDefault(shippedLine.Id) + shippedLine.Quantity;
        }

        var productIds = shippableLines
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();
        var explodedBundles = await LoadExplodedBundlesAsync(db, productIds, cancellationToken);
        var bundleCompProgress = explodedBundles.Count > 0
            ? ReadPriorExplodedBundleComponentProgress(activeShipments, shippableLines, explodedBundles)
            : [];

        var statusAllocated = ReadStatusAllocatedQuantities(order);

        foreach (var li in shippableLines)
        {
            if (!li.ProductId.HasValue || li.Quantity <= 0)
            {
                continue;
            }

            if (explodedBundles.TryGetValue(li.ProductId.Value, out var comps) &&
                bundleCompProgress.TryGetValue(li.Id, out var shippedComps) &&
                shippedComps.Count > 0)
            {
                foreach (var comp in comps)
                {
                    var alreadyAllocatedComp = Math.Max(
                        shippedComps.GetValueOrDefault(comp.ComponentId),
                        statusAllocated.GetValueOrDefault(BuildStatusAllocatedKey(li.Id, comp.ComponentId)));
                    var remainingCompQty = Math.Max(0, (li.Quantity * Math.Max(1, comp.QtyPerBundle)) - alreadyAllocatedComp);
                    if (remainingCompQty > 0)
                    {
                        releases.Add((comp.ComponentId, order.WarehouseId, remainingCompQty, li.Id));
                    }
                }
                continue;
            }

            var alreadyAllocatedLine = Math.Max(
                shippedByLineId.GetValueOrDefault(li.Id),
                statusAllocated.GetValueOrDefault(BuildStatusAllocatedKey(li.Id, li.ProductId.Value)));
            var unshipped = Math.Max(0, li.Quantity - alreadyAllocatedLine);
            if (unshipped > 0)
            {
                releases.Add((li.ProductId.Value, order.WarehouseId, unshipped, li.Id));
            }
        }
    }

    /// <summary>
    /// Announces that a submission outcome or a shipment ended the order's hold: what waited for the hold, such as
    /// download links, depends on it. Call after the change is committed.
    /// </summary>
    private async Task PublishHoldEndedAsync(Order order, OrderStatus previousStatus)
    {
        if (notificationPublisher == null ||
            previousStatus != OrderStatus.OnHold ||
            order.Status == OrderStatus.OnHold)
        {
            return;
        }

        await notificationPublisher.PublishAsync(
            new OrderStatusChangedNotification(order, previousStatus, order.Status),
            CancellationToken.None);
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
            OrderHoldState.SetStatus(order, OrderStatus.Shipped);
            order.ShippedDate ??= DateTime.UtcNow;
        }
        else if (totalShipped > 0)
        {
            OrderHoldState.SetStatus(order, OrderStatus.PartiallyShipped);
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

            existing.EventType = string.IsNullOrWhiteSpace(eventType) ? existing.EventType : eventType.Trim();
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

        var inserted = await TryLogWebhookAsync(providerConfigId, resolvedMessageId, eventType, payload, cancellationToken);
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

    private static bool IsShippableLineItem(LineItem lineItem) =>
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
