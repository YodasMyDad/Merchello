using System.Net;
using System.Reflection;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Post-audit regressions for C-04 (rate-limited public feed responses must be a real 429 with a retry signal, not a
/// 406 from content negotiation) and C-09 (product-sync upload limits must follow <c>ProductSync:MaxCsvBytes</c>).
/// </summary>
public class PostAuditFeedThrottleAndUploadLimitTests
{
    private const int Mebibyte = 1024 * 1024;

    // =====================================================
    // C-04: public feed throttling
    // =====================================================

    public static TheoryData<string> RateLimitedFeedActions =>
    [
        nameof(ProductFeedsPublicController.GetProductsFeed),
        nameof(ProductFeedsPublicController.GetProductsFeedJsonl),
        nameof(ProductFeedsPublicController.GetProductsFeedJson),
        nameof(ProductFeedsPublicController.GetProductsFeedCsv),
        nameof(ProductFeedsPublicController.GetProductsFeedTsv),
        nameof(ProductFeedsPublicController.GetProductsFeedGzip),
        nameof(ProductFeedsPublicController.GetPromotionsFeed)
    ];

    [Theory]
    [MemberData(nameof(RateLimitedFeedActions))]
    public async Task C04_RateLimitedFeedRequest_ReturnsPlainText429WithRetryAfter(string actionName)
    {
        var rateLimiter = new Mock<IRateLimiter>();
        rateLimiter
            .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.RateLimited(121, 120, TimeSpan.FromSeconds(29.2)));
        var feedService = new Mock<IProductFeedService>(MockBehavior.Strict);
        var (controller, httpContext) = CreateFeedController(feedService.Object, rateLimiter.Object);

        var result = await InvokeFeedActionAsync(controller, actionName);

        // A ContentResult bypasses [Produces("application/xml" | "application/gzip" | "text/csv" ...)] content
        // negotiation, which turns a string ObjectResult into 406 Not Acceptable.
        var content = result.ShouldBeOfType<ContentResult>();
        content.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        content.ContentType.ShouldNotBeNull().ShouldStartWith("text/plain");
        content.Content.ShouldNotBeNullOrWhiteSpace();
        httpContext.Response.Headers.RetryAfter.ToString().ShouldBe("30");
    }

    [Fact]
    public async Task C04_ExhaustedLimiter_WritesA429TextResponseWithRetryAfterHeader()
    {
        using var limiter = new AtomicRateLimiter();
        var feedService = new Mock<IProductFeedService>();
        var (controller, httpContext) = CreateFeedController(feedService.Object, limiter);
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.44");
        httpContext.Request.Headers.Accept = "application/xml";
        httpContext.Response.Body = new MemoryStream();

        for (var i = 0; i < 120; i++)
        {
            (await controller.GetProductsFeed("missing", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        }

        var throttled = await controller.GetProductsFeed("missing", CancellationToken.None);

        // Execute the result the way MVC does: the action's [Produces("application/xml")] result filter runs first.
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var produces = typeof(ProductFeedsPublicController)
            .GetMethod(nameof(ProductFeedsPublicController.GetProductsFeed))
            .ShouldNotBeNull()
            .GetCustomAttribute<ProducesAttribute>()
            .ShouldNotBeNull();
        produces.OnResultExecuting(new ResultExecutingContext(actionContext, [produces], throttled, controller));
        await throttled.ExecuteResultAsync(actionContext);

        httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        httpContext.Response.ContentType.ShouldNotBeNull().ShouldStartWith("text/plain");
        int.Parse(httpContext.Response.Headers.RetryAfter.ToString()).ShouldBeInRange(1, 60);
        httpContext.Response.Body.Position = 0;
        (await new StreamReader(httpContext.Response.Body).ReadToEndAsync()).ShouldContain("Too many feed requests");
        feedService.Verify(
            x => x.GetFeedFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(120));
    }

    // =====================================================
    // C-09: product-sync upload limits follow ProductSync:MaxCsvBytes
    // =====================================================

    [Theory]
    [InlineData(nameof(ProductSyncApiController.ValidateImport))]
    [InlineData(nameof(ProductSyncApiController.StartImport))]
    public async Task C09_ProductSyncUpload_RaisedMaxCsvBytes_IsNotCappedAt20Megabytes(string actionName)
    {
        const int configuredMaxCsvBytes = 24 * Mebibyte;
        const int uploadedCsvBytes = 21 * Mebibyte;

        var feature = new FakeMaxRequestBodySizeFeature { MaxRequestBodySize = 30_000_000 };
        var httpContext = await CreateMultipartUploadContextAsync(configuredMaxCsvBytes, uploadedCsvBytes, feature);

        await ApplyDeclaredRequestFiltersAsync(actionName, httpContext);

        feature.MaxRequestBodySize.ShouldNotBeNull();
        feature.MaxRequestBodySize.Value.ShouldBeGreaterThan(configuredMaxCsvBytes);

        var form = await httpContext.Request.ReadFormAsync();
        form.Files.GetFile("file").ShouldNotBeNull().Length.ShouldBe(uploadedCsvBytes);
    }

    [Theory]
    [InlineData(nameof(ProductSyncApiController.ValidateImport))]
    [InlineData(nameof(ProductSyncApiController.StartImport))]
    public async Task C09_ProductSyncUpload_BodyFarAboveConfiguredMaxCsvBytes_IsStillRejected(string actionName)
    {
        const int configuredMaxCsvBytes = Mebibyte;
        const int uploadedCsvBytes = 4 * Mebibyte;

        var feature = new FakeMaxRequestBodySizeFeature { MaxRequestBodySize = 30_000_000 };
        var httpContext = await CreateMultipartUploadContextAsync(configuredMaxCsvBytes, uploadedCsvBytes, feature);

        await ApplyDeclaredRequestFiltersAsync(actionName, httpContext);

        feature.MaxRequestBodySize.ShouldNotBeNull();
        feature.MaxRequestBodySize.Value.ShouldBeLessThan(uploadedCsvBytes);
        await Should.ThrowAsync<InvalidDataException>(() => httpContext.Request.ReadFormAsync());
    }

    [Theory]
    [InlineData(nameof(ProductSyncApiController.ValidateImport))]
    [InlineData(nameof(ProductSyncApiController.StartImport))]
    public async Task C09_ProductSyncUpload_DefaultSettings_AllowAFullSizeCsvPlusMultipartFraming(string actionName)
    {
        var defaultMaxCsvBytes = new ProductSyncSettings().MaxCsvBytes;

        var feature = new FakeMaxRequestBodySizeFeature { MaxRequestBodySize = 30_000_000 };
        var httpContext = await CreateMultipartUploadContextAsync(defaultMaxCsvBytes, defaultMaxCsvBytes, feature);
        httpContext.Request.ContentLength.ShouldNotBeNull().ShouldBeGreaterThan(defaultMaxCsvBytes);

        await ApplyDeclaredRequestFiltersAsync(actionName, httpContext);

        feature.MaxRequestBodySize.ShouldNotBeNull();
        feature.MaxRequestBodySize.Value.ShouldBeGreaterThanOrEqualTo(httpContext.Request.ContentLength.Value);
        var form = await httpContext.Request.ReadFormAsync();
        form.Files.GetFile("file").ShouldNotBeNull().Length.ShouldBe(defaultMaxCsvBytes);
    }

    // =====================================================
    // Harness
    // =====================================================

    private static (ProductFeedsPublicController Controller, DefaultHttpContext HttpContext) CreateFeedController(
        IProductFeedService feedService,
        IRateLimiter rateLimiter)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore();

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var controller = new ProductFeedsPublicController(feedService, rateLimiter)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
        return (controller, httpContext);
    }

    private static Task<IActionResult> InvokeFeedActionAsync(ProductFeedsPublicController controller, string actionName) =>
        actionName switch
        {
            nameof(ProductFeedsPublicController.GetProductsFeed) => controller.GetProductsFeed("feed", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetProductsFeedJsonl) => controller.GetProductsFeedJsonl("feed", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetProductsFeedJson) => controller.GetProductsFeedJson("feed", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetProductsFeedCsv) => controller.GetProductsFeedCsv("feed", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetProductsFeedTsv) => controller.GetProductsFeedTsv("feed", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetProductsFeedGzip) => controller.GetProductsFeedGzip("feed", "xml", CancellationToken.None),
            nameof(ProductFeedsPublicController.GetPromotionsFeed) => controller.GetPromotionsFeed("feed", CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(actionName), actionName, "Unknown feed action.")
        };

    /// <summary>
    /// Builds a real multipart/form-data upload (one CSV file plus the small form fields the backoffice sends).
    /// </summary>
    private static async Task<DefaultHttpContext> CreateMultipartUploadContextAsync(
        int configuredMaxCsvBytes,
        int uploadedCsvBytes,
        IHttpMaxRequestBodySizeFeature maxRequestBodySizeFeature)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore();
        services.AddSingleton(Options.Create(new ProductSyncSettings { MaxCsvBytes = configuredMaxCsvBytes }));

        using var multipart = new MultipartFormDataContent("----merchello-post-audit-boundary");
        var csv = new ByteArrayContent(new byte[uploadedCsvBytes]);
        csv.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv");
        multipart.Add(csv, "file", "products.csv");
        multipart.Add(new StringContent("ShopifyStrict", Encoding.UTF8), "profile");
        multipart.Add(new StringContent("250", Encoding.UTF8), "maxIssues");

        var body = new MemoryStream();
        await multipart.CopyToAsync(body);
        body.Position = 0;

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        httpContext.Features.Set(maxRequestBodySizeFeature);
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = multipart.Headers.ContentType!.ToString();
        httpContext.Request.ContentLength = body.Length;
        httpContext.Request.Body = body;
        return httpContext;
    }

    /// <summary>
    /// Runs every authorization/resource filter declared on the action (exactly what MVC does before model binding),
    /// so the assertions hold for whichever filter implements the request limits.
    /// </summary>
    private static async Task ApplyDeclaredRequestFiltersAsync(string actionName, HttpContext httpContext)
    {
        var method = typeof(ProductSyncApiController).GetMethod(actionName).ShouldNotBeNull();
        var filters = method.GetCustomAttributes(inherit: true)
            .Select(attribute => attribute switch
            {
                IFilterFactory factory => factory.CreateInstance(httpContext.RequestServices),
                IFilterMetadata filter => filter,
                _ => null
            })
            .OfType<IFilterMetadata>()
            .ToList();

        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

        var authorizationContext = new AuthorizationFilterContext(actionContext, filters);
        foreach (var filter in filters.OfType<IAuthorizationFilter>())
        {
            filter.OnAuthorization(authorizationContext);
        }

        var resourceContext = new ResourceExecutingContext(actionContext, filters, new List<IValueProviderFactory>());
        foreach (var filter in filters.OfType<IResourceFilter>())
        {
            filter.OnResourceExecuting(resourceContext);
        }

        foreach (var filter in filters.OfType<IAsyncResourceFilter>())
        {
            await filter.OnResourceExecutionAsync(
                resourceContext,
                () => Task.FromResult(new ResourceExecutedContext(actionContext, filters)));
        }

        authorizationContext.Result.ShouldBeNull();
        resourceContext.Result.ShouldBeNull();
    }

    private sealed class FakeMaxRequestBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; init; }

        public long? MaxRequestBodySize { get; set; }
    }
}
