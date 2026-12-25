using System.Net;

namespace Merchello.Tests.Http;

/// <summary>
/// Keeps cookies between requests, which <c>TestServer</c>'s own handler does not do.
/// </summary>
internal sealed class CookieContainerHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    private readonly CookieContainer _cookies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var header = _cookies.GetCookieHeader(request.RequestUri!);
        if (header.Length > 0)
        {
            request.Headers.Add("Cookie", header);
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var setCookie in setCookies)
            {
                _cookies.SetCookies(request.RequestUri!, setCookie);
            }
        }

        return response;
    }
}
