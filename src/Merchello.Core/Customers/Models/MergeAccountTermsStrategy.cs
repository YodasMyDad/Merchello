namespace Merchello.Core.Customers.Models;

/// <summary>
/// Strategy for resolving B2B account terms, payment terms days, credit limit, and tax exemption during customer merge.
/// </summary>
public enum MergeAccountTermsStrategy
{
    /// <summary>
    /// Preserves the target customer's account terms and tax exemption settings.
    /// </summary>
    KeepTarget = 0,

    /// <summary>
    /// Adopts the source customer's account terms and tax exemption settings.
    /// </summary>
    TakeSource = 1
}
