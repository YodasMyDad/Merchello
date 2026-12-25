using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers;

/// <summary>
/// The result of a refund request that failed: refused, or without a clear answer.
/// </summary>
internal static class RefundFailure
{
    /// <param name="statusCode">The HTTP status. See <see cref="CaptureFailure.IsRefusal"/>.</param>
    /// <param name="message">For staff.</param>
    /// <param name="errorCode">The gateway's error code.</param>
    internal static RefundResult FromStatus(int statusCode, string message, string? errorCode = null) =>
        CaptureFailure.IsRefusal(statusCode) ? RefundResult.Refused(message, errorCode) : RefundResult.Failure(message, errorCode);

    /// <summary>
    /// Only a connection that was never made proves that nothing was refunded.
    /// </summary>
    /// <param name="exception">What went wrong.</param>
    /// <param name="message">For staff.</param>
    /// <param name="isSent">Whether the refund itself was being sent. False while the payment was still looked up.</param>
    internal static RefundResult FromException(Exception exception, string message, bool isSent) =>
        !isSent || exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
        }
            ? RefundResult.Refused(message)
            : RefundResult.Failure(message);
}
