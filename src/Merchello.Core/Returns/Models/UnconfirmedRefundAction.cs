namespace Merchello.Core.Returns.Models;

/// <summary>
/// What to do with a refund of a return whose outcome is unknown.
/// </summary>
public enum UnconfirmedRefundAction
{
    /// <summary>Send the same refund again, with the same idempotency key, so a gateway that has it already does not pay twice.</summary>
    SendAgain = 0,

    /// <summary>Staff saw the refund at the gateway: record it without sending anything.</summary>
    RecordAsRefunded = 10,

    /// <summary>Staff checked the gateway and the refund was not made: a new refund is sent.</summary>
    TreatAsNotRefunded = 20
}
