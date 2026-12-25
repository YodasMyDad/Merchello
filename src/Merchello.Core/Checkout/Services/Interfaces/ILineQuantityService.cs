using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Changes how many pieces a basket line has, in one place for shoppers and agents.
/// </summary>
internal interface ILineQuantityService
{
    /// <summary>
    /// Sets the quantity, with the price that a price list has for it, and takes the line's add-ons along. A frozen price
    /// holds for the quantity it was given for, and more. Does not calculate or save the basket.
    /// </summary>
    Task SetQuantityAsync(
        Basket basket,
        LineItem line,
        int quantity,
        string? countryCode,
        CancellationToken cancellationToken = default);
}
