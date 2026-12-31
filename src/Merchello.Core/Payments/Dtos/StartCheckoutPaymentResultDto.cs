namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Whether the buyer of an agent's checkout can go on to pay it.
/// </summary>
public class StartCheckoutPaymentResultDto
{
    /// <summary>
    /// False when the checkout must not be paid now. Show <see cref="ErrorMessage"/>.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// True when the buyer has to pay another amount than the page showed, because of their prices, tax or discounts.
    /// Show the new total and let them press Pay again.
    /// </summary>
    public bool IsTotalChanged { get; set; }

    /// <summary>
    /// Why the checkout must not be paid now.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Checkout translation key for <see cref="ErrorMessage"/>, when there is one.
    /// </summary>
    public string? ErrorMessageKey { get; set; }
}
