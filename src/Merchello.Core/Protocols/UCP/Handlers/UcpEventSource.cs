using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// What an order event is about. Known before the order is read, so that an event can be tried again when that read fails.
/// </summary>
internal sealed record UcpEventSource(
    string EventType,
    Guid? InvoiceId = null,
    Guid? OrderId = null,
    Guid? DeliveredShipmentId = null)
{
    public const string OrderCreated = "order.created";

    /// <summary>
    /// The delivery of a shipment and the creation of an order always have the same ID, because more than one
    /// notification can report them.
    /// </summary>
    public Guid CreateEventId() => (DeliveredShipmentId ?? (EventType == OrderCreated ? InvoiceId : null)) is { } id
        ? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"ucp:{EventType}:{id:N}")).AsSpan(0, 16))
        : Guid.NewGuid();
}
