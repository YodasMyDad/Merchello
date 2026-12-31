using System.Net;

namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Tells a carrier with a problem apart from one that refused a request.
/// </summary>
internal static class CarrierFailure
{
    public static CarrierOutageKind? ReadOutage(HttpStatusCode statusCode) => (int)statusCode switch
    {
        408 => CarrierOutageKind.TimedOut,
        429 => CarrierOutageKind.RateLimited,
        >= 500 => CarrierOutageKind.Unavailable,
        _ => null
    };

    public static CarrierOutageKind? ReadOutage(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } statusCode } => ReadOutage(statusCode),
        HttpRequestException or HttpIOException => CarrierOutageKind.Unavailable,
        OperationCanceledException or TimeoutException => CarrierOutageKind.TimedOut,
        _ => null
    };
}
