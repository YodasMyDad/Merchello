namespace Merchello.Core.Payments.Services;

/// <summary>
/// What is known about a <see cref="RefundAttempt"/>. The numbers are saved.
/// </summary>
internal enum RefundAttemptState
{
    /// <summary>It is being sent, or got no clear answer. It counts as refunded, and staff can answer it.</summary>
    Open = 0,

    /// <summary>
    /// The refund is on record, but the gateway says now that it may not have been made. Its record still counts as
    /// refunded, and staff can answer it.
    /// </summary>
    Questioned = 10,

    /// <summary>Staff recorded it. The gateway has not reported it yet.</summary>
    RecordedByStaff = 20,

    /// <summary>The gateway made it. Kept to know who started it.</summary>
    Made = 30,

    /// <summary>The gateway did not make it. Kept because its event can still come, and must not be taken for another refund.</summary>
    Refused = 40,

    /// <summary>Staff stated that it was not made. It still counts towards the refund limit of the user who started it.</summary>
    StatedNotMade = 50,

    /// <summary>Not a refund, but what the gateway reported last about one. The gateway can send the event again.</summary>
    ReportedEvent = 60
}
