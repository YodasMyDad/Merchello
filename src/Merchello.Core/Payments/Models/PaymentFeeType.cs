namespace Merchello.Core.Payments.Models;

/// <summary>
/// Fee / surcharge type applied when a specific payment method is selected.
/// </summary>
public enum PaymentFeeType
{
    /// <summary>
    /// No payment method fee.
    /// </summary>
    None = 0,

    /// <summary>
    /// Fixed surcharge amount in store currency.
    /// </summary>
    FixedAmount = 1,

    /// <summary>
    /// Percentage surcharge applied to the payable order total (e.g., 2.5 = 2.5%).
    /// </summary>
    Percentage = 2
}
