using Merchello.Core.Shared.Models;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// The time one carrier gets to answer while a shopper waits.
/// </summary>
internal static class CarrierDeadline
{
    public static CancellationTokenSource Start(MerchelloSettings settings, CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(GetSeconds(settings)));
        return deadline;
    }

    public static int GetSeconds(MerchelloSettings settings) => Math.Clamp(settings.CarrierQuoteTimeoutSeconds, 1, 30);
}
