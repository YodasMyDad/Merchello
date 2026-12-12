using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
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
/// Handles payment notifications for digital products.
/// Creates download links and auto-completes digital-only orders.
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
      INotificationAsyncHandler<PaymentCapturedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken ct)
    {
        // Only process successful payment transactions (ignore failed payments and refunds)
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        try
        {
            var invoiceId = payment.InvoiceId;

            var invoiceStoreId = payment.Invoice?.StoreId;
            if (!invoiceStoreId.HasValue && invoiceId != Guid.Empty)
            {
                var preloadedInvoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
                invoiceStoreId = preloadedInvoice?.StoreId;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            // Only process when invoice is fully paid
            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct);
            if (paymentStatus != InvoicePaymentStatus.Paid)
            {
                return;
            }

            // Create download links for digital products and distinguish new vs existing links
            var result = await digitalProductService.CreateDownloadLinksWithStatusAsync(
                new CreateDownloadLinksParameters { InvoiceId = invoiceId },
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
            var isDigitalOnly = await digitalProductService.IsDigitalOnlyInvoiceAsync(invoiceId, ct);

            if (isDigitalOnly)
            {
                // Auto-complete all orders for digital-only invoices via IInvoiceService so notifications fire
                await AutoCompleteOrdersAsync(invoice, ct);
            }

            // Only publish delivery notification when links were newly created (avoids duplicates on subsequent payments)
            if (createdNewLinks && await ShouldSendDeliveryNotificationAsync(invoice, ct))
            {
                await notificationPublisher.PublishAsync(
                    new DigitalProductDeliveredNotification(invoice, downloadLinks),
                    ct);
            }
        }
        catch (Exception ex)
        {
            // Don't let digital product handling break the payment flow
            logger.LogError(ex,
                "Error handling digital products for payment {PaymentId}",
                payment.Id);
        }
    }

    /// <summary>
    /// Auto-completes all eligible orders on the invoice via IInvoiceService so order status notifications fire.
    /// </summary>
    private async Task AutoCompleteOrdersAsync(Invoice invoice, CancellationToken ct)
    {
        var orders = invoice.Orders?
            .Where(o => o.Status != OrderStatus.Completed && o.Status != OrderStatus.Cancelled)
            .ToList() ?? [];

        var completedCount = 0;
        foreach (var order in orders)
        {
            var updateResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = order.Id,
                NewStatus = OrderStatus.Completed,
                Reason = "Digital-only order auto-completed upon payment"
            }, ct);

            if (updateResult.Success)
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
        var lineItems = invoice.Orders?.SelectMany(o => o.LineItems ?? []) ?? [];
        var productIds = lineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0)
            return false;

        // Load products (variants) with their ProductRoot - EFCore scopes are not thread-safe
        var productRoots = new List<ProductRoot?>();
        foreach (var id in productIds)
        {
            var product = await productService.GetProduct(
                new GetProductParameters { ProductId = id, IncludeProductRoot = true }, ct);
            productRoots.Add(product?.ProductRoot);
        }

        return productRoots.Any(p => p != null && p.IsDigitalProduct && p.HasDigitalFiles());
    }
}
