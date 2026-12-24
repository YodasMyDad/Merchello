namespace Merchello.Core.Returns.Models;

/// <summary>
/// What is known about one refund that a return sent.
/// </summary>
public enum ReturnRefundPartStatus
{
    /// <summary>It was sent, or may have been, and nobody knows whether the money went back. It counts as refunded.</summary>
    Unconfirmed = 0,

    Refunded = 10,

    Failed = 20,

    /// <summary>No gateway can make it, and staff did not say yet that they paid it back by hand. It is still owed.</summary>
    AwaitingManualPayment = 30
}
