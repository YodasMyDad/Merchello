namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A line of a <see cref="StripeInvoiceWebhook"/>.
/// </summary>
internal sealed record StripeInvoiceWebhookLine(long Amount, long Quantity = 1, DateTime? Start = null, DateTime? End = null)
{
    /// <summary>The price before a discount, when that is not the amount.</summary>
    public long? Subtotal { get; init; }

    public bool IsProration { get; init; }

    public bool IsExtraItem { get; init; }
}
