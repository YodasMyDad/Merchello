using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Handlers;

/// <summary>
/// Creates a preparing shipment when a fulfilment provider that creates shipments on submission
/// successfully submits an order. Runs after fulfilment submission but before timeline logging.
/// </summary>
[NotificationHandlerPriority(1900)]
public class FulfilmentAutoShipmentHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IShipmentService shipmentService,
    IFulfilmentProviderManager providerManager,
    ILogger<FulfilmentAutoShipmentHandler> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<FulfilmentSubmittedNotification>
{
    public async Task HandleAsync(FulfilmentSubmittedNotification notification, CancellationToken ct)
    {
        var order = notification.Order;
        var providerConfig = notification.ProviderConfiguration;

        try
        {
            // Bind IStoreContext to the order's owning store before resolving provider config or creating shipments
            var resolvedScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                order.StoreId ?? order.Invoice?.StoreId,
                multiStoreService,
                ct);
            using var orderStoreScope = storeContext.BeginResolvedStoreScope(resolvedScopeTarget);

            // Get provider metadata to check CreatesShipmentOnSubmission.
            // Prefer the effective store-override config ID persisted on the order, falling back to
            // notification.ProviderConfiguration.Id and ProviderKey resolution when a store override shadows a Global config.
            var targetConfigId = order.FulfilmentProviderConfigurationId ?? providerConfig.Id;
            var registeredProvider = await providerManager.GetConfiguredProviderAsync(targetConfigId, ct);
            if (registeredProvider == null && targetConfigId != providerConfig.Id)
            {
                registeredProvider = await providerManager.GetConfiguredProviderAsync(providerConfig.Id, ct);
            }

            if (registeredProvider == null && !string.IsNullOrWhiteSpace(providerConfig.ProviderKey))
            {
                registeredProvider = await providerManager.GetProviderAsync(
                    providerConfig.ProviderKey,
                    requireEnabled: false,
                    ct);
            }

            if (registeredProvider == null)
            {
                logger.LogWarning(
                    "Could not resolve provider for config {ConfigId} (provider key '{ProviderKey}'). Skipping auto-shipment for order {OrderId}.",
                    targetConfigId, providerConfig.ProviderKey, order.Id);
                return;
            }

            // Only create shipment if provider metadata indicates it creates shipments on submission
            if (!registeredProvider.Metadata.CreatesShipmentOnSubmission)
            {
                logger.LogDebug(
                    "Provider {ProviderKey} does not create shipments on submission. Skipping auto-shipment for order {OrderId}.",
                    registeredProvider.Metadata.Key, order.Id);
                return;
            }

            // Idempotency check + load order with line items in a single braced scope before CreateShipmentAsync
            bool existingShipments;
            Order? orderWithItems;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (existingShipments, orderWithItems) = await scope.ExecuteWithContextAsync(async db =>
                {
                    var hasShipments = await db.Shipments
                        .AsNoTracking()
                        .AnyAsync(s => s.OrderId == order.Id && s.Status != ShipmentStatus.Cancelled, ct);

                    if (hasShipments)
                    {
                        return (true, (Order?)null);
                    }

                    var loadedOrder = await db.Orders
                        .AsNoTracking()
                        .Include(o => o.LineItems)
                        .FirstOrDefaultAsync(o => o.Id == order.Id, ct);

                    return (false, loadedOrder);
                });
                scope.Complete();
            }

            if (existingShipments)
            {
                logger.LogDebug(
                    "Order {OrderId} already has shipments. Skipping auto-shipment creation.",
                    order.Id);
                return;
            }

            if (orderWithItems?.LineItems == null || orderWithItems.LineItems.Count == 0)
            {
                logger.LogWarning(
                    "Order {OrderId} has no line items. Cannot create auto-shipment.",
                    order.Id);
                return;
            }

            // Build line items to ship (physical product and custom line items only)
            var lineItemsToShip = orderWithItems.LineItems
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigitalLineItem(li))
                .ToDictionary(li => li.Id, li => li.Quantity);

            if (lineItemsToShip.Count == 0)
            {
                logger.LogWarning(
                    "Order {OrderId} has no product line items. Cannot create auto-shipment.",
                    order.Id);
                return;
            }

            var parameters = new CreateShipmentParameters
            {
                OrderId = order.Id,
                LineItems = lineItemsToShip
                // No tracking info yet - shipment is Preparing
            };

            // Use CreateShipmentAsync which publishes ShipmentCreatedNotification
            var result = await shipmentService.CreateShipmentAsync(parameters, ct);

            if (result.Success && result.ResultObject != null)
            {
                logger.LogInformation(
                    "Auto-created preparing shipment {ShipmentId} for order {OrderId} via {ProviderKey}",
                    result.ResultObject.Id, order.Id, registeredProvider.Metadata.Key);
            }
            else
            {
                logger.LogWarning(
                    "Failed to auto-create shipment for order {OrderId}: {Error}",
                    order.Id, result.Messages.FirstOrDefault()?.Message ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            // Don't let auto-shipment failures break the fulfilment flow
            logger.LogError(ex, "Error creating auto-shipment for order {OrderId}", order.Id);
        }
    }

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var val) &&
        val.UnwrapJsonElement() is true or "true" or "True";
}
