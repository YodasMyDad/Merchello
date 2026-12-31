using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Handlers;

/// <summary>
/// Submits paid orders to fulfilment providers when they are released from OnHold to ReadyToFulfill
/// (for example, when a post-purchase upsell hold window ends or is skipped).
/// </summary>
[NotificationHandlerPriority(1800)]
public class FulfilmentHoldReleaseHandler(
    IPaymentService paymentService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    ILogger<FulfilmentHoldReleaseHandler> logger,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : INotificationAsyncHandler<OrderStatusChangedNotification>
{
    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        if (!PaidOrderSubmission.IsEndOfWait(notification.OldStatus, notification.NewStatus))
        {
            return;
        }

        var order = notification.Order;

        // Already submitted to a fulfilment provider
        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            return;
        }

        try
        {
            await SubmitAsync(order, ct);
            await FinishAsync(order);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break hold release
            logger.LogError(
                ex,
                "Error submitting order {OrderId} to fulfilment after OnHold release.",
                order.Id);
        }
    }

    private async Task SubmitAsync(Order order, CancellationToken ct)
    {
        var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(order.InvoiceId, ct);
        // After a partial refund it depends on the amounts, and the submission checks those.
        if (paymentStatus is not (InvoicePaymentStatus.Paid or InvoicePaymentStatus.PartiallyRefunded))
        {
            logger.LogDebug(
                "Skipping fulfilment submission on hold release for order {OrderId}. Payment status: {Status}.",
                order.Id,
                paymentStatus);
            return;
        }

        var result = await fulfilmentSubmissionService.SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters
            {
                OrderId = order.Id,
                Source = FulfilmentSubmissionSource.PaymentCreated,
                RequirePaidInvoice = true
            },
            ct);

        if (!result.Success)
        {
            logger.LogWarning(
                "Fulfilment submission on hold release failed for order {OrderId}: {Error}",
                order.Id,
                result.Messages.FirstOrDefault()?.Message ?? "Unknown error");
        }
    }

    /// <summary>
    /// Removes the mark that was saved with this change of status. A newer one belongs to another payment or order.
    /// </summary>
    private async Task FinishAsync(Order order)
    {
        if (efCoreScopeProvider != null &&
            order.Invoice is { } invoice &&
            UnfinishedWork.Get(invoice.ExtendedData, UnfinishedWork.SubmissionKey) is { } work)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, order.InvoiceId, UnfinishedWork.SubmissionKey, logger, work);
        }
    }
}
