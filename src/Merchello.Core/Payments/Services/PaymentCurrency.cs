namespace Merchello.Core.Payments.Services;

/// <summary>
/// The currency of a payment is the currency of its invoice. It is never guessed: a gateway that gets none would charge
/// the amount in the currency of its own default account.
/// </summary>
internal static class PaymentCurrency
{
    /// <summary>
    /// Works out what a gateway must be told.
    /// </summary>
    /// <param name="requested">The currency that the caller gave. Code that was compiled against an older version may give none.</param>
    /// <param name="invoiceCurrency">The currency of the invoice.</param>
    /// <param name="hasInvoice">False for a payment that is not about a saved invoice.</param>
    /// <returns>The currency, or why the payment must be refused.</returns>
    public static (string? Currency, string? Error) Resolve(string? requested, string? invoiceCurrency, bool hasInvoice)
    {
        requested = requested?.Trim();
        invoiceCurrency = invoiceCurrency?.Trim();
        if (!hasInvoice)
        {
            return string.IsNullOrEmpty(requested)
                ? (null, "The payment has no currency, so it was not sent to the payment provider.")
                : (requested, null);
        }

        if (string.IsNullOrEmpty(invoiceCurrency))
        {
            return (null, "The invoice has no currency, so its payment was not sent to the payment provider.");
        }

        return string.IsNullOrEmpty(requested) || string.Equals(requested, invoiceCurrency, StringComparison.OrdinalIgnoreCase)
            ? (invoiceCurrency, null)
            : (null, $"The payment is in {requested} but the invoice is in {invoiceCurrency}, so it was not sent to the payment provider.");
    }
}
