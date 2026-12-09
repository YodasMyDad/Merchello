using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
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
    IStoreContext? storeContext = null) : IFulfilmentService
{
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

        // Resolve provider outside any DB write scope
        var registeredProvider = await providerManager.GetConfiguredProviderAsync(providerConfig.Id, cancellationToken);
        if (registeredProvider == null)
        {
            result.AddErrorMessage($"Fulfilment provider configuration {providerConfig.Id} not found.");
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
        Order? unclaimableOrder = null;
        var claimMissingOrder = false;
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            var claimTimestamp = DateTime.UtcNow;
            var claimStaleCutoff = claimTimestamp - StaleSubmissionLease;
            await claimScope.ExecuteWithContextAsync(async db =>
            {
                var claimedRows = await db.Orders
                    .Where(o => o.Id == orderId
                        && (o.FulfilmentProviderReference == null || o.FulfilmentProviderReference == "")
                        && !(o.Status == OrderStatus.Processing
                             && o.FulfilmentProviderConfigurationId != null
                             && (o.FulfilmentErrorMessage == null || o.FulfilmentErrorMessage == "")
                             && o.DateUpdated > claimStaleCutoff))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(o => o.FulfilmentProviderConfigurationId, providerConfig.Id)
                        .SetProperty(o => o.Status, OrderStatus.Processing)
                        .SetProperty(o => o.FulfilmentErrorMessage, (string?)null)
                        .SetProperty(o => o.DateUpdated, claimTimestamp), cancellationToken);

                if (claimedRows == 0)
                {
                    unclaimableOrder = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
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

                request = await BuildFulfilmentRequestInternalAsync(db, claimedOrder, providerConfig, cancellationToken);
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
            if (!string.IsNullOrEmpty(unclaimableOrder.FulfilmentProviderReference))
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
        for (var attempt = 1; attempt <= MaxOutcomePersistAttempts; attempt++)
        {
            try
            {
                using (var persistScope = efCoreScopeProvider.CreateScope())
                {
                    persistedOrder = await persistScope.ExecuteWithContextAsync(async db =>
                    {
                        var trackedOrder = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, CancellationToken.None);
                        if (trackedOrder == null)
                        {
                            return null;
                        }

                        if (providerException != null)
                        {
                            trackedOrder.FulfilmentErrorMessage = providerException.Message;
                            trackedOrder.FulfilmentRetryCount++;
                            trackedOrder.DateUpdated = DateTime.UtcNow;

                            if (trackedOrder.FulfilmentRetryCount >= _settings.MaxRetryAttempts)
                            {
                                trackedOrder.Status = OrderStatus.FulfilmentFailed;
                            }
                        }
                        else if (providerResult!.Success)
                        {
                            trackedOrder.FulfilmentProviderReference = providerResult.ProviderReference;
                            trackedOrder.FulfilmentSubmittedAt = DateTime.UtcNow;
                            trackedOrder.FulfilmentErrorMessage = null;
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
                                trackedOrder.Status = OrderStatus.FulfilmentFailed;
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
                                trackedOrder.Status = OrderStatus.FulfilmentFailed;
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

        if (providerException != null)
        {
            result.AddErrorMessage($"Exception during fulfilment submission: {providerException.Message}");
            result.ResultObject = persistedOrder;
            return result;
        }

        if (providerResult!.Success)
        {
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

    /// <inheritdoc />
    public async Task<CrudResult<Order>> ProcessStatusUpdateAsync(FulfilmentStatusUpdate update, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Order>();

        Order? order;
        OrderStatus oldStatus = default;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            order = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.Orders
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.Invoice)
                    .FirstOrDefaultAsync(o => o.FulfilmentProviderReference == update.ProviderReference, cancellationToken);

                if (tracked == null && Guid.TryParse(update.ProviderReference, out var orderId))
                {
                    // Some providers emit our internal order ID in webhooks instead of the provider reference.
                    // Fallback so those events still resolve to the correct order.
                    tracked = await db.Orders
                        .ApplyStoreScope(storeContext, o => o.StoreId)
                        .Include(o => o.Invoice)
                        .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                }

                if (tracked == null)
                {
                    return null;
                }

                oldStatus = tracked.Status;
                if (oldStatus != update.MappedStatus && statusHandler != null)
                {
                    await statusHandler.OnStatusChangingAsync(tracked, oldStatus, update.MappedStatus, cancellationToken);
                }

                tracked.Status = update.MappedStatus;
                tracked.DateUpdated = DateTime.UtcNow;

                // Store provider status in extended data for reference
                tracked.ExtendedData["Fulfilment:ProviderStatus"] = update.ProviderStatus;
                tracked.ExtendedData["Fulfilment:StatusUpdatedAt"] = update.StatusDate.ToString("O", CultureInfo.InvariantCulture);

                if (!string.IsNullOrEmpty(update.ErrorMessage))
                {
                    tracked.FulfilmentErrorMessage = update.ErrorMessage;
                }

                // Update date fields based on status
                switch (update.MappedStatus)
                {
                    case OrderStatus.Processing:
                        tracked.ProcessingStartedDate ??= DateTime.UtcNow;
                        break;
                    case OrderStatus.Shipped:
                        tracked.ShippedDate ??= DateTime.UtcNow;
                        break;
                    case OrderStatus.Completed:
                        tracked.CompletedDate = DateTime.UtcNow;
                        break;
                    case OrderStatus.Cancelled:
                        tracked.CancelledDate = DateTime.UtcNow;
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

        if (oldStatus != update.MappedStatus && statusHandler != null)
        {
            await statusHandler.OnStatusChangedAsync(order, oldStatus, update.MappedStatus, cancellationToken);
        }

        if (notificationPublisher != null)
        {
            if (oldStatus != update.MappedStatus)
            {
                await notificationPublisher.PublishAsync(
                    new OrderStatusChangedNotification(order, oldStatus, update.MappedStatus),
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

        logger.LogInformation("Order {OrderId} status updated from {OldStatus} to {NewStatus} via provider update",
            order.Id, oldStatus, update.MappedStatus);

        result.ResultObject = order;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> ProcessShipmentUpdateAsync(FulfilmentShipmentUpdate update, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Shipment>();
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];
        var isNewShipment = false;
        ShipmentStatus? previousShipmentStatus = null;

        var sanitizedTrackingUrl = SanitizeTrackingUrl(update.TrackingUrl);
        if (!string.IsNullOrWhiteSpace(update.TrackingUrl) && sanitizedTrackingUrl == null)
        {
            logger.LogWarning(
                "Ignored unsafe tracking URL from fulfilment provider for reference {ProviderReference}",
                update.ProviderReference);
        }

        Order? order;
        Shipment? shipment;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (order, shipment) = await scope.ExecuteWithContextAsync(async db =>
            {
                // Find the order within active store scope
                var foundOrder = await db.Orders
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.Invoice)
                    .Include(o => o.Shipments)
                    .Include(o => o.LineItems)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(o => o.FulfilmentProviderReference == update.ProviderReference, cancellationToken);

                if (foundOrder == null && Guid.TryParse(update.ProviderReference, out var orderId))
                {
                    foundOrder = await db.Orders
                        .ApplyStoreScope(storeContext, o => o.StoreId)
                        .Include(o => o.Invoice)
                        .Include(o => o.Shipments)
                        .Include(o => o.LineItems)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                }

                if (foundOrder == null)
                {
                    return ((Order?)null, (Shipment?)null);
                }

                // Check if shipment already exists (by provider shipment ID)
                var existingShipment = foundOrder.Shipments?
                    .FirstOrDefault(s => s.ExtendedData.TryGetValue("Fulfilment:ProviderShipmentId", out var id) &&
                                         string.Equals(id?.UnwrapJsonElement()?.ToString(), update.ProviderShipmentId, StringComparison.Ordinal));

                Shipment targetShipment;

                if (existingShipment != null)
                {
                    // Update existing shipment
                    targetShipment = existingShipment;
                    previousShipmentStatus = existingShipment.Status;
                    targetShipment.Order ??= foundOrder;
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

                    targetShipment.ExtendedData["Fulfilment:ProviderShipmentId"] = update.ProviderShipmentId;

                    // Assign line items to shipment
                    if (update.Items != null && update.Items.Count > 0)
                    {
                        // Partial shipment - assign specified items
                        foreach (var item in update.Items
                                     .Where(i => !string.IsNullOrWhiteSpace(i.Sku) && i.QuantityShipped > 0)
                                     .GroupBy(i => i.Sku, StringComparer.OrdinalIgnoreCase)
                                     .Select(g => new { Sku = g.Key, Quantity = g.Sum(i => i.QuantityShipped) }))
                        {
                            var lineItem = foundOrder.LineItems?.FirstOrDefault(li =>
                                string.Equals(li.Sku, item.Sku, StringComparison.OrdinalIgnoreCase));

                            if (lineItem != null && IsShippableLineItem(lineItem))
                            {
                                targetShipment.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(lineItem, item.Quantity));
                                if (lineItem.ProductId.HasValue && foundOrder.WarehouseId != Guid.Empty)
                                {
                                    allocations.Add((lineItem.ProductId.Value, foundOrder.WarehouseId, item.Quantity, lineItem.Id));
                                }
                            }
                        }
                    }
                    else if (foundOrder.LineItems != null)
                    {
                        // Full shipment - assign all shippable items
                        foreach (var li in foundOrder.LineItems.Where(IsShippableLineItem))
                        {
                            targetShipment.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(li, li.Quantity));
                            if (li.ProductId.HasValue && foundOrder.WarehouseId != Guid.Empty && li.Quantity > 0)
                            {
                                allocations.Add((li.ProductId.Value, foundOrder.WarehouseId, li.Quantity, li.Id));
                            }
                        }
                    }

                    db.Shipments.Add(targetShipment);
                }

                await db.SaveChangesAsync(cancellationToken);

                // Update order status based on shipments
                await UpdateOrderShipmentStatusInternalAsync(db, foundOrder, cancellationToken);

                return (foundOrder, targetShipment);
            });
            scope.Complete();
        }

        if (order == null || shipment == null)
        {
            result.AddErrorMessage($"Order with provider reference '{update.ProviderReference}' not found.");
            return result;
        }

        // Allocate stock for newly created webhook shipments outside write scope
        if (isNewShipment && inventoryService != null)
        {
            foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
            {
                var allocationResult = await inventoryService.AllocateStockAsync(
                    productId,
                    warehouseId,
                    quantity,
                    cancellationToken);

                if (!allocationResult.ResultObject)
                {
                    logger.LogWarning(
                        "Failed to allocate stock for webhook shipment {ShipmentId} line item {LineItemId}: {Error}",
                        shipment.Id,
                        lineItemId,
                        allocationResult.Messages.FirstOrDefault()?.Message);
                }
            }
        }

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
    public async Task<IReadOnlyList<Order>> GetOrdersReadyForRetryAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var staleCutoff = now - StaleSubmissionLease;

        using var scope = efCoreScopeProvider.CreateScope();
        var orders = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .Where(o => string.IsNullOrEmpty(o.FulfilmentProviderReference))
                .Where(o => o.FulfilmentRetryCount < _settings.MaxRetryAttempts)
                .Where(o => o.FulfilmentProviderConfigurationId != null)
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
        Dictionary<Guid, List<(Guid ComponentId, string Sku, string Name, int QtyPerBundle, decimal ComponentRetailPrice)>> explodedBundles = [];
        if (shippableProductIds.Count > 0)
        {
            var bundleProducts = await db.Products
                .AsNoTracking()
                .Where(p => shippableProductIds.Contains(p.Id) &&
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
                        .Select(p => new { p.Id, p.Sku, p.Name, p.Price })
                        .ToDictionaryAsync(p => p.Id, cancellationToken);

                    explodedBundles[bundleId] = leafQuantities
                        .Where(kvp => leafMeta.ContainsKey(kvp.Key))
                        .Select(kvp => (kvp.Key, leafMeta[kvp.Key].Sku ?? "", leafMeta[kvp.Key].Name ?? "", kvp.Value, leafMeta[kvp.Key].Price))
                        .ToList();
                }
            }
        }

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
            LineItems = fulfilmentLineItems,
            ShippingAddress = shippingAddress,
            BillingAddress = invoice?.BillingAddress != null ? MapToFulfilmentAddress(invoice.BillingAddress) : null,
            CustomerEmail = invoice?.BillingAddress?.Email,
            ShippingServiceCode = shippingServiceCode,
            CurrencyCode = invoice?.CurrencyCode,
            StoreCurrencyCode = invoice?.StoreCurrencyCode,
            RequestedDeliveryDate = order.RequestedDeliveryDate,
            InternalNotes = order.InternalNotes,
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

        return new FulfilmentAddress
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne ?? "",
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity ?? "",
            CountyState = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode ?? "",
            CountryCode = address.CountryCode ?? "",
            Phone = address.Phone
        };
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

        if (totalShipped >= totalOrdered)
        {
            order.Status = OrderStatus.Shipped;
            order.ShippedDate ??= DateTime.UtcNow;
        }
        else if (totalShipped > 0)
        {
            order.Status = OrderStatus.PartiallyShipped;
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
            await scope.ExecuteWithContextAsync<bool>(async db =>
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
        await scope.ExecuteWithContextAsync<bool>(async db =>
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
        await scope.ExecuteWithContextAsync<bool>(async db =>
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
