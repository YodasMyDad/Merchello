namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// A member of staff has closed a payment link at the gateway.
/// </summary>
public class ConfirmPaymentLinkClosedDto
{
    /// <summary>
    /// The link that the person was shown.
    /// </summary>
    public string LinkId { get; init; } = string.Empty;
}
