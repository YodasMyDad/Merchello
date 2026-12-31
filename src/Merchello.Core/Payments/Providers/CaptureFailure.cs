using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers;

/// <summary>
/// The result of a capture request that failed: refused, or without a clear answer.
/// </summary>
internal static class CaptureFailure
{
    /// <summary>
    /// Whether this HTTP status says that the request itself was refused. Any other one can be about a capture that is still
    /// running (409, 425, Nets Easy's 406), or says nothing about it (408, 429, 5xx).
    /// </summary>
    internal static bool IsRefusal(int statusCode) => statusCode is 400 or 401 or 403 or 404 or 405 or 410 or 413 or 415 or 422;

    /// <param name="statusCode">The HTTP status. See <see cref="IsRefusal"/>.</param>
    /// <param name="message">For staff.</param>
    /// <param name="errorCode">The gateway's error code, for a clear refusal.</param>
    internal static PaymentCaptureResult FromStatus(int statusCode, string message, string? errorCode = null) =>
        IsRefusal(statusCode) ? PaymentCaptureResult.Failure(message, errorCode) : Unclear(message);

    /// <summary>
    /// Only a connection that was never made proves that nothing was captured.
    /// </summary>
    internal static PaymentCaptureResult FromException(Exception exception, string message) =>
        exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
        }
            ? PaymentCaptureResult.Failure(message)
            : Unclear(message);

    internal static PaymentCaptureResult Unclear(string message) =>
        PaymentCaptureResult.Failure(message, PaymentCaptureErrorCodes.OutcomeUnknown);
}
