using System.Net;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Middleware;

public class DiscountLinkMiddlewareTests
{
    private readonly Mock<IPendingDiscountCodeService> _pendingCodes = new();
    private readonly Mock<IRateLimiter> _rateLimiter = new();
    private int _pageRuns;

    [Fact]
    public async Task InvokeAsync_WhenTheRateLimitIsReachedAndThePageFails_RunsThePageOnce()
    {
        SetupRateLimit(isAllowed: false);

        await Should.ThrowAsync<InvalidOperationException>(() => InvokeAsync(pageFails: true));

        _pageRuns.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeAsync_WhenTheRateLimitIsReached_ShowsThePageWithoutTheCode()
    {
        SetupRateLimit(isAllowed: false);

        await InvokeAsync(pageFails: false);

        _pageRuns.ShouldBe(1);
        _pendingCodes.Verify(x => x.SetPendingCode(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task InvokeAsync_WhenTheCodeCannotBeStored_RunsThePageOnce()
    {
        SetupRateLimit(isAllowed: true);
        _pendingCodes.Setup(x => x.SetPendingCode(It.IsAny<string>())).Throws(new InvalidOperationException("The code cannot be stored."));

        await InvokeAsync(pageFails: false);

        _pageRuns.ShouldBe(1);
    }

    private void SetupRateLimit(bool isAllowed) =>
        _rateLimiter.Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>())).Returns(new RateLimitResult { IsAllowed = isAllowed });

    private async Task InvokeAsync(bool pageFails)
    {
        var middleware = new DiscountLinkMiddleware(
            _ =>
            {
                _pageRuns++;
                return pageFails ? throw new InvalidOperationException("The page fails.") : Task.CompletedTask;
            },
            NullLogger<DiscountLinkMiddleware>.Instance,
            rateLimiter: _rateLimiter.Object);
        await using var services = new ServiceCollection().AddSingleton(_pendingCodes.Object).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/products/boots";
        context.Request.QueryString = new QueryString("?discount=VIP20");
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        await middleware.InvokeAsync(context);
    }
}
