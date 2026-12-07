using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks.Services;

public class WebhookDispatcherTests
{
    private static (WebhookDispatcher Dispatcher, RecordingHttpHandler Handler) CreateDispatcher(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var handler = new RecordingHttpHandler(responder);
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(x => x.CreateClient("Webhooks")).Returns(client);

        var dispatcher = new WebhookDispatcher(factoryMock.Object, NullLogger<WebhookDispatcher>.Instance);
        return (dispatcher, handler);
    }

    private static OutboundDelivery CreateDelivery(string body = """{"id":"1","topic":"order.created","data":{"total":42}}""") =>
        new()
        {
            Id = Guid.NewGuid(),
            Topic = "order.created",
            TargetUrl = "https://93.184.216.34/webhook",
            RequestBody = body
        };

    private static WebhookSubscription CreateSubscription(WebhookAuthType authType = WebhookAuthType.HmacSha256) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Test Hook",
            Topic = "order.created",
            TargetUrl = "https://93.184.216.34/webhook",
            AuthType = authType,
            Secret = "super-secret-key-1234567890",
            TimeoutSeconds = 30
        };

    [Fact]
    public async Task SendAsync_HmacSha256_SignsExactUtf8BodyAndCapturesRedactedRequestHeaders()
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            };
            response.Headers.Add("X-Receiver-Trace", "trace-123");
            return Task.FromResult(response);
        });

        var delivery = CreateDelivery();
        var subscription = CreateSubscription(WebhookAuthType.HmacSha256);
        subscription.Headers["X-Custom-Secret"] = "my-secret-header-value";
        subscription.Headers["X-Merchello-Hmac-SHA256"] = "spoofed-signature";
        subscription.Headers["Host"] = "evil.example.com";

        var result = await dispatcher.SendAsync(delivery, subscription);

        result.Success.ShouldBeTrue();
        result.StatusCode.ShouldBe(200);
        result.ErrorMessage.ShouldBeNull();
        handler.CapturedRequests.Count.ShouldBe(1);

        var sent = handler.CapturedRequests[0];
        var expectedSignature = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(subscription.Secret), Encoding.UTF8.GetBytes(delivery.RequestBody!)));

        sent.Headers.GetValues("X-Merchello-Hmac-SHA256").Single().ShouldBe(expectedSignature);
        sent.Headers.GetValues("X-Merchello-Topic").Single().ShouldBe("order.created");
        sent.Headers.GetValues("X-Merchello-Delivery-Id").Single().ShouldBe(delivery.Id.ToString());
        sent.Headers.Contains("X-Merchello-Timestamp").ShouldBeTrue();
        sent.Headers.GetValues("X-Custom-Secret").Single().ShouldBe("my-secret-header-value");
        sent.Headers.Host.ShouldBeNull();

        // RequestHeaders must record standard headers + HMAC signature, and redact custom header values
        result.RequestHeaders.ShouldNotBeNullOrWhiteSpace();
        var loggedReqHeaders = JsonSerializer.Deserialize<Dictionary<string, string>>(result.RequestHeaders!)!;
        loggedReqHeaders["X-Merchello-Hmac-SHA256"].ShouldBe(expectedSignature);
        loggedReqHeaders["X-Custom-Secret"].ShouldBe("[REDACTED]");
        loggedReqHeaders.ShouldContainKey("Content-Type");

        // ResponseHeaders must include both response and content headers
        result.ResponseHeaders.ShouldNotBeNullOrWhiteSpace();
        var loggedResHeaders = JsonSerializer.Deserialize<Dictionary<string, string>>(result.ResponseHeaders!)!;
        loggedResHeaders["X-Receiver-Trace"].ShouldBe("trace-123");
        loggedResHeaders.ShouldContainKey("Content-Type");
    }

    [Fact]
    public async Task SendAsync_HmacSha512_MissingSecret_FailsClosedWithoutSendingHttp()
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var delivery = CreateDelivery();
        var subscription = CreateSubscription(WebhookAuthType.HmacSha512);
        subscription.Secret = string.Empty;

        var result = await dispatcher.SendAsync(delivery, subscription);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("signing secret");
        handler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task SendAsync_ApiKeyWithBlankHeaderName_FallsBackToXApiKeyAndRedactsInLogs()
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var delivery = CreateDelivery();
        var subscription = CreateSubscription(WebhookAuthType.ApiKey);
        subscription.AuthHeaderName = "   ";
        subscription.AuthHeaderValue = "api-key-secret";

        var result = await dispatcher.SendAsync(delivery, subscription);

        result.Success.ShouldBeTrue();
        var sent = handler.CapturedRequests.Single();
        sent.Headers.GetValues("X-Api-Key").Single().ShouldBe("api-key-secret");

        var loggedReqHeaders = JsonSerializer.Deserialize<Dictionary<string, string>>(result.RequestHeaders!)!;
        loggedReqHeaders["X-Api-Key"].ShouldBe("[REDACTED]");
    }

    [Theory]
    [InlineData(WebhookAuthType.BearerToken)]
    [InlineData(WebhookAuthType.ApiKey)]
    [InlineData(WebhookAuthType.BasicAuth)]
    public async Task SendAsync_CredentialAuthWithMissingValue_FailsClosedWithoutSendingHttp(WebhookAuthType authType)
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var delivery = CreateDelivery();
        var subscription = CreateSubscription(authType);
        subscription.AuthHeaderValue = null;

        var result = await dispatcher.SendAsync(delivery, subscription);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        handler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task SendAsync_BearerAndBasicAuth_SendExpectedAuthorizationAndRedactInLogs()
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        var bearerSub = CreateSubscription(WebhookAuthType.BearerToken);
        bearerSub.AuthHeaderValue = "tok_live_123";
        var bearerResult = await dispatcher.SendAsync(CreateDelivery(), bearerSub);

        bearerResult.Success.ShouldBeTrue();
        handler.CapturedRequests[0].Headers.Authorization!.Scheme.ShouldBe("Bearer");
        handler.CapturedRequests[0].Headers.Authorization!.Parameter.ShouldBe("tok_live_123");
        var bearerLogged = JsonSerializer.Deserialize<Dictionary<string, string>>(bearerResult.RequestHeaders!)!;
        bearerLogged["Authorization"].ShouldBe("[REDACTED]");

        var basicSub = CreateSubscription(WebhookAuthType.BasicAuth);
        basicSub.AuthHeaderValue = "alice:secret";
        var basicResult = await dispatcher.SendAsync(CreateDelivery(), basicSub);

        basicResult.Success.ShouldBeTrue();
        handler.CapturedRequests[1].Headers.Authorization!.Scheme.ShouldBe("Basic");
        handler.CapturedRequests[1].Headers.Authorization!.Parameter.ShouldBe(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")));
        var basicLogged = JsonSerializer.Deserialize<Dictionary<string, string>>(basicResult.RequestHeaders!)!;
        basicLogged["Authorization"].ShouldBe("[REDACTED]");
    }

    [Fact]
    public async Task SendAsync_Non2xxAndRedirectAnd429_PopulatesErrorMessageAndRetryAfter()
    {
        var (dispatcher, _) = CreateDispatcher((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("redirect"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MovedPermanently));
            }

            if (req.RequestUri.AbsolutePath.EndsWith("ratelimit"))
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(180));
                return Task.FromResult(tooMany);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var sub = CreateSubscription();

        sub.TargetUrl = "https://93.184.216.34/redirect";
        var redirectRes = await dispatcher.SendAsync(CreateDelivery(), sub);
        redirectRes.Success.ShouldBeFalse();
        redirectRes.StatusCode.ShouldBe(301);
        redirectRes.ErrorMessage.ShouldNotBeNull();
        redirectRes.ErrorMessage.ShouldContain("redirects are not followed");

        sub.TargetUrl = "https://93.184.216.34/ratelimit";
        var rateLimitRes = await dispatcher.SendAsync(CreateDelivery(), sub);
        rateLimitRes.Success.ShouldBeFalse();
        rateLimitRes.StatusCode.ShouldBe(429);
        rateLimitRes.RetryAfterSeconds.ShouldBe(180);
        rateLimitRes.ErrorMessage.ShouldNotBeNull();
        rateLimitRes.ErrorMessage.ShouldContain("429");

        sub.TargetUrl = "https://93.184.216.34/error";
        var errorRes = await dispatcher.SendAsync(CreateDelivery(), sub);
        errorRes.Success.ShouldBeFalse();
        errorRes.StatusCode.ShouldBe(500);
        errorRes.ErrorMessage.ShouldNotBeNull();
        errorRes.ErrorMessage.ShouldContain("500");
    }

    [Fact]
    public async Task SendAsync_FormUrlEncoded_SignsTransmittedFormBytes()
    {
        byte[]? capturedBytes = null;
        var (dispatcher, handler) = CreateDispatcher(async (req, ct) =>
        {
            capturedBytes = await req.Content!.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var delivery = CreateDelivery("""{"topic":"order.created","total":99.99}""");
        var sub = CreateSubscription(WebhookAuthType.HmacSha256);
        sub.Format = WebhookFormat.FormUrlEncoded;

        var result = await dispatcher.SendAsync(delivery, sub);

        result.Success.ShouldBeTrue();
        capturedBytes.ShouldNotBeNull();
        var expectedSig = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(sub.Secret), capturedBytes!));
        handler.CapturedRequests.Single().Headers.GetValues("X-Merchello-Hmac-SHA256").Single().ShouldBe(expectedSig);
    }

    [Fact]
    public async Task PingAsync_Non2xxReturnsFormattedErrorAndBlocksLocalhost()
    {
        var (dispatcher, handler) = CreateDispatcher((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

        var blocked = await dispatcher.PingAsync("http://127.0.0.1/webhook");
        blocked.Success.ShouldBeFalse();
        blocked.ErrorMessage.ShouldNotBeNull();
        handler.CapturedRequests.ShouldBeEmpty();

        var notFound = await dispatcher.PingAsync("https://93.184.216.34/ping");
        notFound.Success.ShouldBeFalse();
        notFound.StatusCode.ShouldBe(404);
        notFound.ErrorMessage.ShouldNotBeNull();
        notFound.ErrorMessage.ShouldContain("404");
        handler.CapturedRequests.Single().Headers.Contains("X-Merchello-Timestamp").ShouldBeTrue();
    }

    private sealed class RecordingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> CapturedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequests.Add(request);
            return responder(request, cancellationToken);
        }
    }
}
