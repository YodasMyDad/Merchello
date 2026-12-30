using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.DigitalProducts.Handlers;

/// <summary>
/// Creates download links and auto-completes digital-only orders once the invoice is paid. An order on hold is left
/// alone and handled when its hold ends. When staff change the lines of an order, its links change with them.
/// Runs after payment is recorded but before external sync handlers.
/// </summary>
[NotificationHandlerPriority(1500)]
public class DigitalProductPaymentHandler(
    IDigitalProductService digitalProductService,
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IProductService productService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<DigitalProductPaymentHandler> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<InvoiceAggregateChangedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken ct)
        => HandlePaidInvoiceAsync(notification.Invoice.Id, notification.Invoice.StoreId, ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => HandleHoldEndedAsync(notification, ct);

    public async Task HandleAsync(InvoiceAggregateChangedNotification notification, CancellationToken ct)
    {
        if (notification is
            {
                ChangeType: AggregateChangeType.Updated,
                Source: AggregateChangeSource.Invoice,
                Invoice: { IsCancelled: false, IsDeleted: false } invoice
            })
        {
            await HandlePaidInvoiceAsync(invoice.Id, invoice.StoreId, ct, notification.AddedLineItemIds);
        }
    }

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken ct)
    {
        // Only process successful payment transactions (ignore failed payments and refunds)
        if (payment.PaymentSuccess && payment.PaymentType == PaymentType.Payment)
        {
            await HandlePaidInvoiceAsync(payment.InvoiceId, payment.Invoice?.StoreId, ct);
        }
    }

    private async Task HandleHoldEndedAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        if (notification.OldStatus == OrderStatus.OnHold &&
            notification.NewStatus is not (OrderStatus.OnHold or OrderStatus.Cancelled))
        {
            await HandlePaidInvoiceAsync(notification.Order.InvoiceId, notification.Order.StoreId, ct);
        }
    }

    /// <param name="addedLineItemIds">
    /// The lines that staff added when they changed the order, or null when it was not changed but paid. Only these lines get
    /// links, because the customer can have the rest from elsewhere: an imported order was paid and delivered by another
    /// shop. The order is not completed either: it could not be edited any more.
    /// </param>
    private async Task HandlePaidInvoiceAsync(
        Guid invoiceId,
        Guid? invoiceStoreId,
        CancellationToken ct,
        IReadOnlyCollection<Guid>? addedLineItemIds = null)
    {
        var isEdit = addedLineItemIds != null;
        try
        {
            if (!invoiceStoreId.HasValue && invoiceId != Guid.Empty)
            {
                var preloadedInvoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
                invoiceStoreId = preloadedInvoice?.StoreId;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            if (isEdit)
            {
                // Also when the order is not paid in full any more
                await digitalProductService.DeleteLinksOfRemovedLinesAsync(invoiceId, ct);
                if (addedLineItemIds is { Count: 0 })
                {
                    return;
                }
            }

            // Only process when invoice is fully paid
            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct);
            if (paymentStatus != InvoicePaymentStatus.Paid)
            {
                return;
            }

            // Create download links for digital products and distinguish new vs existing links
            var result = await digitalProductService.CreateDownloadLinksWithStatusAsync(
                new CreateDownloadLinksParameters { InvoiceId = invoiceId, LineItemIds = addedLineItemIds },
                ct);

            if (!result.Success || result.ResultObject == null)
            {
                logger.LogWarning(
                    "Failed to create download links for invoice {InvoiceId}: {Message}",
                    invoiceId,
                    result.Messages.FirstOrDefault()?.Message);
                return;
            }

            var downloadLinks = result.ResultObject.Links;
            if (downloadLinks.Count == 0)
            {
                // No digital products in this invoice
                return;
            }

            var createdNewLinks = result.ResultObject.CreatedNewLinks;
            if (isEdit && !createdNewLinks)
            {
                return;
            }

            if (createdNewLinks)
            {
                logger.LogInformation(
                    "Created {Count} download links for invoice {InvoiceId}",
                    downloadLinks.Count, invoiceId);
            }

            // Get the invoice for auto-completion and notification
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null)
            {
                logger.LogWarning("Invoice {InvoiceId} not found after creating download links", invoiceId);
                return;
            }

            // Check if this is a digital-only invoice
            var isDigitalOnly = !isEdit && await digitalProductService.IsDigitalOnlyInvoiceAsync(invoiceId, ct);

            if (isDigitalOnly)
            {
                // Auto-complete all orders for digital-only invoices via IInvoiceService so notifications fire
                await AutoCompleteOrdersAsync(invoice, ct);
            }

            // Publish delivery notification when links were newly created, or when replaying an interrupted
            // payment so an email/webhook missed before a crash is queued (RepeatedNotifications deduplicates stored deliveries).
            if ((createdNewLinks || RepeatedNotifications.IsRunning) && await ShouldSendDeliveryNotificationAsync(invoice, ct))
            {
                await notificationPublisher.PublishAsync(
                    new DigitalProductDeliveredNotification(invoice, downloadLinks),
                    ct);
            }
        }
        catch (Exception ex)
        {
            // Don't let digital product handling break the payment or the release of a hold
            logger.LogError(ex,
                "Error handling digital products for invoice {InvoiceId}",
                invoiceId);
        }
    }

    /// <summary>
    /// Auto-completes all eligible orders on the invoice via IInvoiceService so order status notifications fire.
    /// </summary>
    private async Task AutoCompleteOrdersAsync(Invoice invoice, CancellationToken ct)
    {
        var orders = invoice.Orders?
            .Where(o => o.Status is not (OrderStatus.Completed or OrderStatus.Cancelled or OrderStatus.OnHold))
            .ToList() ?? [];

        var completedCount = 0;
        foreach (var order in orders)
        {
            var updateResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = order.Id,
                NewStatus = OrderStatus.Completed,
                ExpectedCurrentStatus = order.Status,
                InternalReason = "Digital-only order auto-completed upon payment"
            }, ct);

            if (updateResult.Success && updateResult.ResultObject)
            {
                completedCount++;
            }
            else
            {
                logger.LogWarning(
                    "Failed to auto-complete order {OrderId} for digital-only invoice {InvoiceId}: {Error}",
                    order.Id,
                    invoice.Id,
                    updateResult.Messages.FirstOrDefault()?.Message);
            }
        }

        if (completedCount > 0)
        {
            logger.LogInformation(
                "Auto-completed {Count} order(s) for digital-only invoice {InvoiceId}",
                completedCount, invoice.Id);
        }
    }

    /// <summary>
    /// Determines if we should send a delivery notification email.
    /// EmailDelivered products always get email; InstantDownload products also get email as backup.
    /// </summary>
    private async Task<bool> ShouldSendDeliveryNotificationAsync(Invoice invoice, CancellationToken ct)
    {
        // Check if any digital product has files
        var lineItems = invoice.Orders?.SelectMany(o => o.LineItems ?? []).ToList() ?? [];
        if (lineItems.Any(li => BundleDigitalParts.GetRecordedIds(li) is { Count: > 0 }))
            return true;

        var productIds = lineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0)
            return false;

        // Load products (variants) with their ProductRoot - EFCore scopes are not thread-safe
        var products = new List<Product?>();
        foreach (var id in productIds)
        {
            products.Add(await productService.GetProduct(
                new GetProductParameters { ProductId = id, IncludeProductRoot = true }, ct));
        }

        // New links on an order with a bundle can be those of its digital parts
        return products.Any(p => p != null && (p.IsBundle || p.ProductRoot is { IsDigitalProduct: true } root && root.HasDigitalFiles()));
    }
}
