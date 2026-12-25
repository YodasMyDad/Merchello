using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// Completes the session of an agent when its order is placed without the agent: the buyer paid on the checkout page, or
/// the gateway confirmed the payment later. The agent hears of it, so it does not buy the same again.
/// </summary>
[NotificationHandlerPriority(3000)]
public class UcpOrderPlacedHandler(
    IProtocolSessionStore sessionStore,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<UcpOrderPlacedHandler> logger,
    ICurrencyService? currencyService = null) : INotificationAsyncHandler<InvoiceAggregateChangedNotification>
{
    /// <inheritdoc />
    public async Task HandleAsync(InvoiceAggregateChangedNotification notification, CancellationToken cancellationToken)
    {
        // A request of the agent that announces the order completes the session by itself, and tells who the agent is
        if (ProtocolExecutionContext.IsProtocolExecution ||
            notification.ChangeType != AggregateChangeType.Created ||
            notification.Source != AggregateChangeSource.Invoice ||
            !string.Equals(notification.Invoice.Source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(notification.Invoice.Source!.SessionId, out var sessionId) ||
            !UcpCompletedCheckout.IsPlaced(notification.Invoice))
        {
            return;
        }

        await CompleteSessionAsync(sessionId, notification.Invoice, cancellationToken);
    }

    private async Task CompleteSessionAsync(Guid sessionId, Invoice invoice, CancellationToken cancellationToken)
    {
        try
        {
            if (await sessionStore.GetByIdAsync(sessionId, cancellationToken) is { } session)
            {
                await UcpCompletedCheckout.CompleteAsync(
                    sessionStore, notificationPublisher, currencyService, session, invoice, agent: null, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // The agent's next request completes the session.
            logger.LogError(ex, "Failed to complete the UCP session {SessionId} of invoice {InvoiceId}.", sessionId, invoice.Id);
        }
    }
}
