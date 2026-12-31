using Merchello.Core;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Middleware;

/// <summary>
/// A shopper never gets the prices, currency and cart of another store because the database did not answer.
/// </summary>
public class StoreLookupFailureTests
{
    private readonly MerchelloStore _default = new() { StoreKey = "default", IsDefault = true, IsActive = true };
    private readonly MerchelloStore _uk = new() { StoreKey = "uk", IsActive = true };
    private readonly Mock<IMerchelloMultiStoreService> _stores = new();
    private readonly Mock<ILogger<MerchelloStoreContextMiddleware>> _logger = new();
    private readonly StoreContext _storeContext = new();
    private readonly MerchelloStoreContextMiddleware _middleware;
    private bool _isNextInvoked;

    public StoreLookupFailureTests() =>
        _middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                _isNextInvoked = true;
                return Task.CompletedTask;
            },
            _logger.Object);

    [Theory]
    [InlineData("/uk/products/blue-shirt")]
    [InlineData("/products/blue-shirt")]
    [InlineData("/")]
    [InlineData("/api/merchello/storefront/basket/add")]
    [InlineData("/umbraco/surface/basket/add")]
    public async Task ShopRequest_IsNotServedAsTheDefaultStore(string path)
    {
        LookupThrows(new TimeoutException("The connection to the database was lost."));

        var response = await SendAsync(path);

        _isNextInvoked.ShouldBeFalse();
        response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        response.Headers.RetryAfter.ToString().ShouldNotBeEmpty();
        response.Headers.CacheControl.ToString().ShouldBe("no-store");
        ShouldHaveLogged(LogLevel.Error);
    }

    [Fact]
    public async Task ShopRequest_AfterTheStoresCouldBeReadOnce_IsStillNotServedAsTheDefaultStore()
    {
        LookupReturns(_uk, isMultiStoreActive: true);
        (await SendAsync("/uk/")).StatusCode.ShouldBe(StatusCodes.Status200OK);

        LookupThrows(new TimeoutException("The connection to the database was lost."));
        _isNextInvoked = false;

        (await SendAsync("/uk/")).StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        _isNextInvoked.ShouldBeFalse();
    }

    [Fact]
    public async Task ShopWithOneStore_StaysOnline_WhenTheStoresCannotBeReadAgain()
    {
        LookupReturns(_default, isMultiStoreActive: false);
        await SendAsync("/");

        LookupThrows(new TimeoutException("The connection to the database was lost."));
        _isNextInvoked = false;
        var response = await SendAsync("/products/blue-shirt");

        _isNextInvoked.ShouldBeTrue();
        response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        ShouldHaveLogged(LogLevel.Warning);

        // The caller named a store, and nobody can tell whether it is the only one
        _isNextInvoked = false;
        (await SendAsync("/products/blue-shirt", "uk")).StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        _isNextInvoked.ShouldBeFalse();
    }

    [Theory]
    [InlineData("SQLite Error 1: 'no such table: merchelloStores'.")]
    [InlineData("SQLite Error 1: 'no such column: m.StoreMode'.")]
    public async Task ShopRequest_BeforeTheMigrationsHaveRun_IsServed(string message)
    {
        LookupThrows(new InvalidOperationException("Failed", new SqliteException(message, 1)));

        var response = await SendAsync("/");

        _isNextInvoked.ShouldBeTrue();
        response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        ShouldHaveLogged(LogLevel.Warning);
    }

    [Theory]
    [InlineData("/umbraco")]
    [InlineData("/umbraco/management/api/v1/user/current")]
    public async Task UmbracoItself_StaysReachable(string path)
    {
        LookupThrows(new TimeoutException("The connection to the database was lost."));

        (await SendAsync(path)).StatusCode.ShouldBe(StatusCodes.Status200OK);
        _isNextInvoked.ShouldBeTrue();
    }

    private void LookupThrows(Exception exception) => Lookup().ThrowsAsync(exception);

    private void LookupReturns(MerchelloStore store, bool isMultiStoreActive) => Lookup().ReturnsAsync((store, isMultiStoreActive));

    private Moq.Language.Flow.ISetup<IMerchelloMultiStoreService, Task<(MerchelloStore? Store, bool IsMultiStoreActive)>> Lookup() =>
        _stores.Setup(s => s.ResolveStoreAsync(
            It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))!;

    private async Task<HttpResponse> SendAsync(string path, string? storeHeader = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (storeHeader != null)
        {
            context.Request.Headers[Constants.MultiStore.StoreHeaderName] = storeHeader;
        }

        await _middleware.InvokeAsync(context, _storeContext, _stores.Object, Mock.Of<IMerchelloPermissionEvaluator>());
        return context.Response;
    }

    private void ShouldHaveLogged(LogLevel level) =>
        _logger.Verify(l => l.Log(
            level,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.AtLeastOnce);
}
