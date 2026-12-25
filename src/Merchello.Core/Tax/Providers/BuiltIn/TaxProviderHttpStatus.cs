using System.Net;

namespace Merchello.Core.Tax.Providers.BuiltIn;

internal static class TaxProviderHttpStatus
{
    /// <summary>
    /// Whether a provider that answers with this status has certainly recorded nothing. After a time-out, a conflict or a
    /// server error it can have.
    /// </summary>
    public static bool IsRefusal(HttpStatusCode status) =>
        (int)status is >= 400 and < 500 &&
        status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests);
}
