namespace Merchello.Core.Payments.Providers.Interfaces;

/// <summary>
/// For a gateway that repeats its callback until the shop says that it has the payment (Kustom). Implement it next to
/// <see cref="IPaymentProvider"/>. Never acknowledge a payment in <see cref="IPaymentProvider.ProcessPaymentAsync"/> or
/// <see cref="IPaymentProvider.ProcessWebhookAsync"/>: it is not on record yet, and the gateway would not send it again.
/// </summary>
public interface IPaymentAcknowledgementProvider
{
    /// <summary>
    /// Called after the payment, or its end, is on record. It can be called more than once for the same payment. When it
    /// fails, only log it: the gateway repeats its callback and Merchello acknowledges it then.
    /// </summary>
    /// <param name="transactionId">The transaction ID from the provider's payment or webhook result.</param>
    Task AcknowledgePaymentAsync(string transactionId, CancellationToken cancellationToken = default);
}
