using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Payments.Handlers;

/// <summary>
/// Automatically places unshipped orders OnHold when a chargeback/dispute is opened on a payment,
/// preventing further fulfilment until the dispute is reviewed. Only staff see why.
/// </summary>
[NotificationHandlerPriority(1600)]
public class PaymentDisputeOrderHoldHandler(
    IInvoiceService invoiceService,
    ILogger<PaymentDisputeOrderHoldHandler> logger)
    : INotificationAsyncHandler<PaymentDisputeOpenedNotification>
{
    public async Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(notification.Payment.InvoiceId, cancellationToken);
            if (invoice?.Orders == null || invoice.Orders.Count == 0)
            {
                return;
            }

            var reason = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Payment disputed ({notification.DisputeId})"
                : $"Payment disputed ({notification.DisputeId}): {notification.Reason}";

            foreach (var order in invoice.Orders)
            {
                // A hold that would end by itself becomes a lasting one.
                if (order.Status is not (OrderStatus.Pending or OrderStatus.AwaitingStock or OrderStatus.ReadyToFulfill or OrderStatus.Processing) &&
                    !order.IsOnTemporaryHold())
                {
                    continue;
                }

                var result = await invoiceService.UpdateOrderStatusAsync(
                    new UpdateOrderStatusParameters
                    {
                        OrderId = order.Id,
                        NewStatus = OrderStatus.OnHold,
                        // Shown with the hold. The timeline already says that a dispute was opened.
                        HoldDetails = new OrderHoldDetails(reason, StaffName: null)
                    },
                    cancellationToken);

                if (result.Success)
                {
                    logger.LogWarning(
                        "Placed order {OrderId} (Invoice {InvoiceId}) OnHold due to opened payment dispute {DisputeId}.",
                        order.Id,
                        invoice.Id,
                        notification.DisputeId);
                }
                else
                {
                    logger.LogWarning(
                        "Failed to place order {OrderId} OnHold for payment dispute {DisputeId}: {Error}",
                        order.Id,
                        notification.DisputeId,
                        result.Messages.FirstOrDefault()?.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error placing orders OnHold for payment dispute {DisputeId} on invoice {InvoiceId}.",
                notification.DisputeId,
                notification.Payment.InvoiceId);
        }
    }
}
