using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Products.Handlers;

/// <summary>
/// Automatically promotes <see cref="OrderStatus.AwaitingStock"/> orders in FIFO order when
/// tracked stock is replenished, existing reservations are released, payment settles on an
/// order whose stock arrived before payment completed, or staff edit an order that a late payment reopened.
/// </summary>
[NotificationHandlerPriority(1500)]
public class BackorderPromotionHandler(
    IBackorderPromotionService backorderPromotionService,
    ILogger<BackorderPromotionHandler> logger,
    IInvoiceService? invoiceService = null)
    : INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<StockReleasedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<InvoiceAggregateChangedNotification>
{
    public async Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.NewStock <= notification.PreviousStock && !notification.TrackStockDisabled)
        {
            return;
        }

        try
        {
            await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                notification.ProductId,
                notification.WarehouseId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break stock adjustments
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after stock adjustment for product {ProductId} at warehouse {WarehouseId}.",
                notification.ProductId,
                notification.WarehouseId);
        }
    }

    public async Task HandleAsync(StockReleasedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.Quantity <= 0)
        {
            return;
        }

        try
        {
            await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                notification.ProductId,
                notification.WarehouseId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break stock releases
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after reservation release for product {ProductId} at warehouse {WarehouseId}.",
                notification.ProductId,
                notification.WarehouseId);
        }
    }

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken) =>
        HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    /// <summary>
    /// Removing what is missing from a late paid order changes no stock, so nothing else would let the order go on.
    /// </summary>
    public async Task HandleAsync(InvoiceAggregateChangedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.Source != AggregateChangeSource.Invoice || notification.ChangeType != AggregateChangeType.Updated)
        {
            return;
        }

        try
        {
            await PromoteAsync((notification.Invoice.Orders ?? []).Where(LatePaymentHandler.WasHeldForLatePayment), cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break the edit
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after a change to invoice {InvoiceId}.",
                notification.Invoice.Id);
        }
    }

    private async Task PromoteAsync(IEnumerable<Order> orders, CancellationToken cancellationToken)
    {
        var awaitingWarehouseIds = orders
            .Where(o => o.Status == OrderStatus.AwaitingStock && o.WarehouseId != Guid.Empty)
            .Select(o => o.WarehouseId)
            .Distinct()
            .ToList();

        foreach (var warehouseId in awaitingWarehouseIds)
        {
            await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                Guid.Empty,
                warehouseId,
                cancellationToken);
        }
    }

    private async Task HandlePaymentSettledAsync(Payment? payment, CancellationToken cancellationToken)
    {
        if (invoiceService == null || payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
        {
            return;
        }

        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken);
            if (invoice?.Orders == null || invoice.Orders.Count == 0)
            {
                return;
            }

            await PromoteAsync(invoice.Orders, cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break payment processing
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after payment {PaymentId} for invoice {InvoiceId}.",
                payment.Id,
                payment.InvoiceId);
        }
    }
}
