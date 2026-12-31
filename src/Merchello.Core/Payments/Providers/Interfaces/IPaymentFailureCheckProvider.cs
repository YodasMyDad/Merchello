namespace Merchello.Core.Payments.Providers.Interfaces;

/// <summary>
/// For a gateway that can report a failure of a transaction that is paid, because its events arrive late or in the wrong
/// order. Implement it next to <see cref="IPaymentProvider"/>. Without it Merchello takes the reported failure as the final
/// state of the payment.
/// </summary>
public interface IPaymentFailureCheckProvider
{
    /// <summary>
    /// Asked when a failure or cancellation is reported for a payment that is on record. True when the gateway still has the
    /// money, or still holds it for the shop. Throw when the gateway gives no clear answer: the event is then sent again.
    /// </summary>
    Task<bool> IsStillPaidAsync(string transactionId, CancellationToken cancellationToken = default);
}
