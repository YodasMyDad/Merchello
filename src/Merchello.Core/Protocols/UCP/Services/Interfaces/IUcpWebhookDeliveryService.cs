using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Protocols.UCP.Services.Interfaces;

/// <summary>
/// Stores and sends the order events that go to the agent that placed a UCP order.
/// </summary>
public interface IUcpWebhookDeliveryService
{
    /// <summary>
    /// The position of the last stored event of an order, or the default when it has none. Take it before reading the
    /// order, and pass it to <see cref="QueueAsync"/>.
    /// </summary>
    /// <param name="invoiceId">The invoice of the UCP order.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<DateTime> GetPositionAsync(Guid invoiceId, CancellationToken ct = default);

    /// <summary>
    /// Stores an event and tries to send it straight away, within the time limit of the current request.
    /// </summary>
    /// <param name="deliveryId">The event ID. The agent sees the same ID on every attempt. An ID that is already stored is not stored again.</param>
    /// <param name="invoice">The invoice of the UCP order.</param>
    /// <param name="eventType">The event type, e.g. order.shipped.</param>
    /// <param name="targetUrl">The agent's webhook URL.</param>
    /// <param name="payload">The exact JSON body to send.</param>
    /// <param name="readAtPosition">The position before the order was read. Leave it out to store the event in any case.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// False when another event was stored after <paramref name="readAtPosition"/>. Nothing is stored then: the payload may
    /// be older than that event, so the order must be read again.
    /// </returns>
    Task<bool> QueueAsync(
        Guid deliveryId,
        Invoice invoice,
        string eventType,
        string targetUrl,
        string payload,
        DateTime? readAtPosition = null,
        CancellationToken ct = default);

    /// <summary>
    /// Sends one stored event, when it is due and no earlier event of the same order is still waiting.
    /// </summary>
    /// <param name="deliveryId">The event ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the agent accepted the event.</returns>
    Task<bool> DeliverAsync(Guid deliveryId, CancellationToken ct = default);

    /// <summary>
    /// Sends the stored events that are due for the current store.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task ProcessPendingAsync(CancellationToken ct = default);
}
