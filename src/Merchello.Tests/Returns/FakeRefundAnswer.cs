namespace Merchello.Tests.Returns;

internal enum FakeRefundAnswer
{
    Success,

    /// <summary>The gateway reports an error. It does not say whether money moved.</summary>
    Failure,

    /// <summary>The gateway refuses the refund: no money moved.</summary>
    Refused,

    /// <summary>The refund is made, but the answer never arrives.</summary>
    LostAfterRefund,

    /// <summary>The request never reaches the gateway, and the shop cannot tell.</summary>
    LostBeforeRefund
}
