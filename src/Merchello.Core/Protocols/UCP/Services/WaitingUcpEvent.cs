using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// What is needed to decide which stored events of an order can be sent, without their bodies.
/// </summary>
internal sealed record WaitingUcpEvent(
    Guid Id,
    Guid? InvoiceId,
    DateTime Position,
    OutboundDeliveryStatus Status,
    int AttemptNumber,
    DateTime? NextRetryUtc,
    DateTime? DateSent);
