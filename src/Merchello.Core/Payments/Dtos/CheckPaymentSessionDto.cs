namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Asks whether the payment session the shopper is about to confirm still matches their checkout.
/// </summary>
public class CheckPaymentSessionDto
{
    /// <summary>
    /// The invoice the payment session was created for.
    /// </summary>
    public Guid InvoiceId { get; set; }

    /// <summary>
    /// The session's own reference, as returned when the session was created.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// The payment provider the session belongs to.
    /// </summary>
    public string ProviderAlias { get; set; } = string.Empty;

    /// <summary>
    /// The payment method the session belongs to.
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// The order total that the page shows, before gift cards. When the order costs another amount, the
    /// session is not current. Optional: without it the total is not checked.
    /// </summary>
    public decimal? OrderTotalShown { get; set; }

    /// <summary>
    /// The currency of <see cref="OrderTotalShown"/>.
    /// </summary>
    public string? OrderCurrencyShown { get; set; }
}
