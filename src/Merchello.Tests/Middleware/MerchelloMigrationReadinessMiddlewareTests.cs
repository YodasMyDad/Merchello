using System.Runtime.CompilerServices;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Factories;
using Merchello.Middleware;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Routing;
using Xunit;

namespace Merchello.Tests.Middleware;

public class MerchelloMigrationReadinessMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_WhenNotMigrating_CallsNextImmediately()
    {
        var startupState = new MerchelloStartupState();
        var nextCalled = false;
        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            startupState,
            new Mock<ILogger<MerchelloMigrationReadinessMiddleware>>().Object);

        var context = new DefaultHttpContext();
        context.Request.Path = "/";

        await middleware.InvokeAsync(context);

        nextCalled.ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WhenMigrationFinishesWithinTimeout_HoldsRequestThenCallsNext()
    {
        var startupState = new MerchelloStartupState();
        var migrationScope = startupState.BeginMigration();
        var nextCalled = false;
        var nextObservedMigrating = true;

        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ =>
            {
                nextCalled = true;
                nextObservedMigrating = startupState.IsMigrating;
                return Task.CompletedTask;
            },
            startupState,
            new Mock<ILogger<MerchelloMigrationReadinessMiddleware>>().Object,
            waitTimeout: TimeSpan.FromSeconds(5));

        var context = new DefaultHttpContext();
        context.Request.Path = "/";

        var requestTask = middleware.InvokeAsync(context);
        await Task.Delay(50);
        nextCalled.ShouldBeFalse();

        startupState.MarkMigrationSucceeded();
        migrationScope.Dispose();

        await requestTask;

        nextCalled.ShouldBeTrue();
        nextObservedMigrating.ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WhenMigrationExceedsTimeout_Returns503WithRetryAfterAndNoRawDbError()
    {
        var startupState = new MerchelloStartupState();
        using var migrationScope = startupState.BeginMigration();
        var nextCalled = false;

        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            startupState,
            new Mock<ILogger<MerchelloMigrationReadinessMiddleware>>().Object,
            waitTimeout: TimeSpan.FromMilliseconds(50));

        var context = new DefaultHttpContext();
        context.Request.Path = "/";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        nextCalled.ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Retry-After"].ToString().ShouldBe("5");

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.ShouldContain("starting up");
        body.ShouldNotContain("SQLite");
        body.ShouldNotContain("no such table");
    }

    [Theory]
    [InlineData("/api/v1/storefront/products")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.png")]
    [InlineData("/api/merchello/storefront/reviews/photos/0f8fad5b.JPG")]
    public async Task InvokeAsync_WhenApiRequestTimesOutDuringMigration_Returns503Json(string path)
    {
        var startupState = new MerchelloStartupState();
        using var migrationScope = startupState.BeginMigration();

        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ => Task.CompletedTask,
            startupState,
            new Mock<ILogger<MerchelloMigrationReadinessMiddleware>>().Object,
            waitTimeout: TimeSpan.FromMilliseconds(50));

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        context.Response.ContentType.ShouldBe("application/json");
        context.Response.Headers["Retry-After"].ToString().ShouldBe("5");
    }

    [Theory]
    [InlineData("/App_Plugins/Merchello/js/app.js")]
    [InlineData("/umbraco/management/api/v1/install/setup")]
    [InlineData("/install")]
    [InlineData("/favicon.ico")]
    public async Task InvokeAsync_WhenBypassPathDuringMigration_DoesNotBlock(string path)
    {
        var startupState = new MerchelloStartupState();
        using var migrationScope = startupState.BeginMigration();
        var nextCalled = false;

        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            startupState,
            new Mock<ILogger<MerchelloMigrationReadinessMiddleware>>().Object,
            waitTimeout: TimeSpan.FromSeconds(5));

        var context = new DefaultHttpContext();
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        nextCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task ProductContentFinder_WhenMerchelloTablesDoNotExistYet_ReturnsFalseInsteadOfThrowing500()
    {
        var productService = new Mock<IProductService>();
        productService
            .Setup(x => x.GetByRootUrlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("SQLite Error 1: 'no such table: merchelloProductRoots'.", 1));

        var multiStoreService = new Mock<IMerchelloMultiStoreService>();
        multiStoreService
            .Setup(x => x.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("SQLite Error 1: 'no such table: merchelloStores'.", 1));

        var services = new ServiceCollection();
        services.AddSingleton(productService.Object);
        services.AddSingleton(multiStoreService.Object);
        services.AddSingleton((MerchelloPublishedElementFactory)RuntimeHelpers.GetUninitializedObject(typeof(MerchelloPublishedElementFactory)));
        using var provider = services.BuildServiceProvider();

        var finder = new ProductContentFinder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new Mock<ILogger<ProductContentFinder>>().Object);

        var requestBuilder = new Mock<IPublishedRequestBuilder>();
        requestBuilder.SetupGet(r => r.AbsolutePathDecoded).Returns("/some-product");

        var found = await finder.TryFindContent(requestBuilder.Object);
        found.ShouldBeFalse();
    }

    [Fact]
    public async Task UrlRedirectContentFinder_WhenMerchelloTablesDoNotExistYet_ReturnsFalseInsteadOfThrowing500()
    {
        var redirectService = new Mock<IUrlRedirectService>();
        redirectService
            .Setup(x => x.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("SQLite Error 1: 'no such table: merchelloUrlRedirects'.", 1));

        var multiStoreService = new Mock<IMerchelloMultiStoreService>();
        multiStoreService
            .Setup(x => x.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("SQLite Error 1: 'no such table: merchelloStores'.", 1));

        var services = new ServiceCollection();
        services.AddSingleton(redirectService.Object);
        services.AddSingleton(multiStoreService.Object);
        using var provider = services.BuildServiceProvider();

        var finder = new UrlRedirectContentFinder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new Mock<ILogger<UrlRedirectContentFinder>>().Object);

        var requestBuilder = new Mock<IPublishedRequestBuilder>();
        requestBuilder.SetupGet(r => r.AbsolutePathDecoded).Returns("/old-path");

        var found = await finder.TryFindContent(requestBuilder.Object);
        found.ShouldBeFalse();
    }
}
