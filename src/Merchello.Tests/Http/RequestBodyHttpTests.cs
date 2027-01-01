using System.Net;
using System.Text;
using Merchello.Core.ProductSync;
using Merchello.Core.Authorization;
using Merchello.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Umbraco looks for one of its own fields in every form that is posted, while it still decides which endpoint gets the
/// request. The endpoints of Merchello read the body themselves: after the sign-in check, and within their own limits.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class RequestBodyHttpTests(MerchelloHttpFixture site)
{
    private const string Boundary = "test-boundary";
    private const long ServerLimit = 1_000_000_000;

    /// <summary>Mollie posts the ID of a payment as a form. Without the body nobody can tell what was paid.</summary>
    [Fact]
    public async Task WebhookSentAsAForm_ReachesTheProvider()
    {
        using var client = site.CreateClient();

        using var response = await client.PostAsync(
            "/umbraco/merchello/webhooks/payments/mollie",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = "tr_test" }));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).ShouldBe("Invalid webhook signature.", "the shop has no Mollie account, so it cannot look up the payment");
    }

    [Theory]
    [InlineData("/api/merchello/storefront/reviews/photos", 22_020_096)]
    [InlineData("/api/merchello/storefront/custom-uploads", 26_214_400)]
    public async Task Upload_IsReadWithTheLimitOfItsEndpoint(string url, long limit)
    {
        var body = await UploadAsync(url);

        body.LimitWhenRead.ShouldBe(limit);
    }

    [Theory]
    [InlineData("/umbraco/api/v1/data-sync/sessions/upload")]
    [InlineData("/umbraco/api/v1/product-sync/imports/validate")]
    [InlineData("/umbraco/api/v1/products/redirects/import")]
    public async Task UploadOfSomebodyWhoIsNotSignedIn_IsNotRead(string url)
    {
        var body = await UploadAsync(url);

        body.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        body.LimitWhenRead.ShouldBeNull("nothing was read");
    }

    /// <summary>The limit comes from the settings, and can be more than the server allows for other requests.</summary>
    [Fact]
    public async Task UploadOfAProductFile_IsReadWithTheLimitFromTheSettings()
    {
        using var client = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Catalog.Write, MerchelloPermissions.Catalog.Read);
        var limit = site.Services.GetRequiredService<IOptions<ProductSyncSettings>>().Value.MaxCsvBytes + ProductSyncUploadLimitsAttribute.MultipartOverheadBytes;

        var body = await UploadAsync("/umbraco/api/v1/product-sync/imports/validate", client.DefaultRequestHeaders.Authorization!.ToString());

        body.StatusCode.ShouldNotBe(StatusCodes.Status401Unauthorized);
        body.LimitWhenRead.ShouldBe(limit);
    }

    private async Task<RecordedBody> UploadAsync(string url, string? authorization = null)
    {
        RecordedBody? body = null;
        var answer = await site.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = url;
            context.Request.ContentType = $"multipart/form-data; boundary={Boundary}";
            context.Request.Headers["X-Requested-With"] = "fetch";
            if (authorization != null)
            {
                context.Request.Headers.Authorization = authorization;
            }

            context.Features.Set<IHttpMaxRequestBodySizeFeature>(new BodySizeLimit { MaxRequestBodySize = ServerLimit });
            body = new RecordedBody(context, $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.csv\"\r\nContent-Type: text/csv\r\n\r\nHandle\r\n--{Boundary}--\r\n");
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
        });
        body!.StatusCode = answer.Response.StatusCode;
        return body;
    }

    private sealed class BodySizeLimit : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }

    /// <summary>Remembers which limits applied when the site began to read it.</summary>
    private sealed class RecordedBody(HttpContext context, string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public int StatusCode { get; set; }

        public long? LimitWhenRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Record();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Record();
            return base.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Record();
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Record();
            return base.ReadAsync(buffer, cancellationToken);
        }

        private void Record()
        {
            LimitWhenRead ??= context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        }
    }
}
