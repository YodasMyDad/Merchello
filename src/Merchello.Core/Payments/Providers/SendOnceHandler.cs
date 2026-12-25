namespace Merchello.Core.Payments.Providers;

/// <summary>
/// Stops .NET from sending a payment request twice. When a kept-alive connection closes before the answer, HttpClient sends
/// a request without content again by itself, also a POST. The gateway may have done what the first one asked, so the
/// answer to the second can be a refusal of a payment that was made. HttpClient never repeats a request with content, and
/// empty content looks the same to the gateway.
/// </summary>
internal sealed class SendOnceHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content == null && request.Method == HttpMethod.Post)
        {
            request.Content = new ByteArrayContent([]);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
