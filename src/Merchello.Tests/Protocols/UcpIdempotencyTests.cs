using System.Text;
using System.Text.Json;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for durable UCP Idempotency-Key enforcement in AgentAuthenticationMiddleware.
/// </summary>
[Collection("Integration Tests")]
public class UcpIdempotencyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IUcpIdempotencyStore _idempotencyStore;
    private readonly Mock<IMerchelloNotificationPublisher> _notificationPublisher = new();
    private readonly Mock<IAgentAuthenticator> _authenticator = new();

    public UcpIdempotencyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _idempotencyStore = fixture.GetService<IUcpIdempotencyStore>();

        _notificationPublisher
            .Setup(x => x.PublishCancelableAsync(It.IsAny<AgentAuthenticatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _notificationPublisher
            .Setup(x => x.PublishAsync(It.IsAny<AgentAuthenticatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _authenticator.SetupGet(x => x.Alias).Returns(ProtocolAliases.Ucp);
        _authenticator
            .Setup(x => x.AuthenticateAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentAuthenticationResult.Success(new AgentIdentity
            {
                AgentId = "https://agent.example.com/profile",
                ProfileUri = "https://agent.example.com/profile",
                Protocol = ProtocolAliases.Ucp,
                ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
                Capabilities = [UcpCapabilityNames.Checkout]
            }));
    }

    [Fact]
    public async Task SameIdempotencyKeyAndPayload_ReplaysCachedResponseWithoutReExecutingHandler()
    {
        var executionCount = 0;
        var middleware = CreateMiddleware(async ctx =>
        {
            executionCount++;
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"id":"sess-123","status":"incomplete"}""");
        });

        const string idempotencyKey = "idem-replay-001";
        const string payload = """{"currency":"USD","line_items":[]}""";

        var ctx1 = CreateSignedWriteContext("/api/v1/checkout-sessions", HttpMethods.Post, idempotencyKey, payload);
        await middleware.InvokeAsync(ctx1, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);

        ctx1.Response.StatusCode.ShouldBe(StatusCodes.Status201Created);
        executionCount.ShouldBe(1);

        // Replay with identical key & payload (and trailing slash normalized!)
        var ctx2 = CreateSignedWriteContext("/api/v1/checkout-sessions/", HttpMethods.Post, idempotencyKey, payload);
        await middleware.InvokeAsync(ctx2, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);

        ctx2.Response.StatusCode.ShouldBe(StatusCodes.Status201Created);
        executionCount.ShouldBe(1); // handler NOT re-executed
        (await ReadBodyStringAsync(ctx2)).ShouldContain("sess-123");
    }

    [Fact]
    public async Task SameIdempotencyKeyWithDifferentPayload_Returns409IdempotencyConflict()
    {
        var middleware = CreateMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"id":"sess-456"}""");
        });

        const string idempotencyKey = "idem-conflict-001";

        var ctx1 = CreateSignedWriteContext("/api/v1/checkout-sessions", HttpMethods.Post, idempotencyKey, """{"currency":"USD"}""");
        await middleware.InvokeAsync(ctx1, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);
        ctx1.Response.StatusCode.ShouldBe(StatusCodes.Status201Created);

        var ctx2 = CreateSignedWriteContext("/api/v1/checkout-sessions", HttpMethods.Post, idempotencyKey, """{"currency":"EUR"}""");
        await middleware.InvokeAsync(ctx2, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);

        ctx2.Response.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        using var doc = JsonDocument.Parse(await ReadBodyStringAsync(ctx2));
        doc.RootElement.GetProperty("code").GetString().ShouldBe(ProtocolErrorCodes.IdempotencyConflict);
    }

    [Fact]
    public async Task CancelRoute_EnforcesIdempotencyKeyAndReplaysCleanly()
    {
        var executionCount = 0;
        var middleware = CreateMiddleware(async ctx =>
        {
            executionCount++;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"id":"sess-cancel","status":"canceled"}""");
        });

        var path = $"/api/v1/checkout-sessions/{Guid.NewGuid()}/cancel";
        const string key = "idem-cancel-001";

        var ctx1 = CreateSignedWriteContext(path, HttpMethods.Post, key, string.Empty);
        await middleware.InvokeAsync(ctx1, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);
        ctx1.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        executionCount.ShouldBe(1);

        var ctx2 = CreateSignedWriteContext(path, HttpMethods.Post, key, string.Empty);
        await middleware.InvokeAsync(ctx2, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: _idempotencyStore);
        ctx2.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        executionCount.ShouldBe(1);
    }

    [Fact]
    public async Task StoreFailure_FailsClosedWith503ServiceUnavailable()
    {
        var brokenStore = new Mock<IUcpIdempotencyStore>();
        brokenStore
            .Setup(x => x.AcquireAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB offline"));

        var nextCalled = false;
        var middleware = CreateMiddleware(_ => { nextCalled = true; return Task.CompletedTask; });

        var ctx = CreateSignedWriteContext("/api/v1/checkout-sessions", HttpMethods.Post, "idem-fail-001", """{"currency":"USD"}""");
        await middleware.InvokeAsync(ctx, _notificationPublisher.Object, [_authenticator.Object], idempotencyStore: brokenStore.Object);

        nextCalled.ShouldBeFalse();
        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        using var doc = JsonDocument.Parse(await ReadBodyStringAsync(ctx));
        doc.RootElement.GetProperty("code").GetString().ShouldBe(ProtocolErrorCodes.ServiceUnavailable);
    }

    private static AgentAuthenticationMiddleware CreateMiddleware(RequestDelegate next)
    {
        var settings = Options.Create(new ProtocolSettings
        {
            RequireHttps = false,
            Ucp = new UcpSettings
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                AllowedAgents = ["*"]
            }
        });

        return new AgentAuthenticationMiddleware(next, Mock.Of<ILogger<AgentAuthenticationMiddleware>>(), settings);
    }

    private static DefaultHttpContext CreateSignedWriteContext(string path, string method, string idempotencyKey, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.Headers[ProtocolHeaders.UcpAgent] = $"profile=\"https://agent.example.com/profile\", version=\"{ProtocolVersions.CurrentUcpVersion}\"";
        context.Request.Headers[ProtocolHeaders.SignatureInput] = "sig1=(\"@method\");keyid=\"k1\";alg=\"ecdsa-p256-sha256\"";
        context.Request.Headers[ProtocolHeaders.Signature] = "sig1=:AAAA:";
        context.Request.Headers[ProtocolHeaders.IdempotencyKey] = idempotencyKey;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyStringAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }
}
