namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Controls the column layout of Express Checkout wallet buttons on the checkout page.
/// </summary>
public enum ExpressCheckoutLayout
{
    /// <summary>
    /// Automatically adapts to visible wallet buttons: full width when one button is visible,
    /// two columns on desktop/tablet when two or more are visible, and full-width span for an odd trailing button.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Always stacks Express Checkout buttons vertically in a single full-width column.
    /// </summary>
    SingleColumn = 1,

    /// <summary>
    /// Displays two columns on desktop/tablet when two or more buttons are visible,
    /// collapsing to full width when only a single button is available in the shopper's browser.
    /// </summary>
    TwoColumns = 2
}
