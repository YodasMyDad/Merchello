namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// A member of staff has closed a payment link at the gateway.
/// </summary>
public class ConfirmPaymentLinkClosedParameters
{
    /// <summary>The invoice of the link.</summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>The link that the person was shown. See <see cref="Models.LivePaymentLink.LinkId"/>.</summary>
    public required string LinkId { get; init; }

    /// <summary>The key of the person.</summary>
    public Guid? StaffId { get; init; }

    /// <summary>The name of the person, for the timeline.</summary>
    public required string StaffName { get; init; }
}
