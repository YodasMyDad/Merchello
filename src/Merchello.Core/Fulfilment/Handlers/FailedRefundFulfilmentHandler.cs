using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Handlers;

/// <summary>
/// A full refund stops the retries of an order that was not sent yet. When that refund fails later, the customer has paid
/// and waits for the goods, so the order is tried again.
/// </summary>
[NotificationHandlerPriority(1810)]
public class FailedRefundFulfilmentHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    IOptions<FulfilmentSettings> settings,
    ILogger<FailedRefundFulfilmentHandler> logger) : INotificationAsyncHandler<PaymentRefundFailedNotification>
{
    public async Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken cancellationToken)
    {
        var invoiceId = notification.RefundPayment.InvoiceId;
        try
        {
            foreach (var orderId in await GetStoppedOrdersAsync(invoiceId))
            {
                var isResumed = false;
                await TransientDatabaseRetry.ExecuteAsync(
                    async () => isResumed = await UnsentOrder.ResumeAfterFailedRefundAsync(
                        efCoreScopeProvider, paymentService, orderId, settings.Value.MaxRetryAttempts),
                    logger,
                    $"Continuing order {orderId} after a failed refund",
                    CancellationToken.None);
                if (isResumed)
                {
                    logger.LogInformation(
                        "The full refund of order {OrderId} failed, so it can be sent to its fulfilment provider again.", orderId);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Orders of invoice {InvoiceId} may still wait for a refund that failed. Send them by hand.", invoiceId);
        }
    }

    private async Task<List<Guid>> GetStoppedOrdersAsync(Guid invoiceId)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var orders = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders.AsNoTracking().Where(o => o.InvoiceId == invoiceId).ToListAsync());
        scope.Complete();
        return orders.Where(UnsentOrder.IsStoppedByRefund).Select(o => o.Id).ToList();
    }
}
