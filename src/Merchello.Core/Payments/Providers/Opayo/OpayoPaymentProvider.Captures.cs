using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Opayo;

public partial class OpayoPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Opayo takes no key.</remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <remarks>
    /// The transaction does not say whether it was released, so a release without a clear answer is never sent again: staff
    /// check it in MyOpayo.
    /// </remarks>
    public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaymentCaptureLookup.Unknown);
}
