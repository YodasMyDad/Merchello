using System.Text;
using Microsoft.AspNetCore.Http;

namespace Merchello.Tests.Fulfilment;

internal static class ShipBobRequests
{
    public static HttpRequest Create(string body, IEnumerable<KeyValuePair<string, string>> headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context.Request;
    }
}
