namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// A member of staff allows another payment, although an earlier one was never confirmed.
/// </summary>
public class AllowAnotherPaymentParameters
{
    /// <summary>The invoice to be paid.</summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>The hold that the person was shown. See <see cref="Models.PaymentLinkHold.HoldId"/>.</summary>
    public required string HoldId { get; init; }

    /// <summary>The key of the person.</summary>
    public Guid? StaffId { get; init; }

    /// <summary>The name of the person, for the timeline.</summary>
    public required string StaffName { get; init; }
}
