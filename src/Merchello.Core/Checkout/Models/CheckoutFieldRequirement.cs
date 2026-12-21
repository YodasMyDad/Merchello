namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Controls visibility and requirement state for configurable checkout address fields.
/// </summary>
public enum CheckoutFieldRequirement
{
    /// <summary>
    /// Field is hidden from the checkout form.
    /// </summary>
    Hidden = 0,

    /// <summary>
    /// Field is shown and optional (default for Company).
    /// </summary>
    Optional = 1,

    /// <summary>
    /// Field is shown and required.
    /// </summary>
    Required = 2
}
