using Merchello.Core.Accounting;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.Settings;

/// <summary>
/// The real settings service with a cache of its own, like one web server on the fixture's database. Its appsettings
/// say USD without tax, so a test sees at once when they are used by mistake.
/// </summary>
internal sealed class StoreSettingsTestServer
{
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;
    private readonly IStoreContext _storeContext;

    public StoreSettingsTestServer(ServiceTestFixture fixture, string storeKey, params IInterceptor[] interceptors)
    {
        _scopeProvider = InterceptedScopeProviderFactory.Create(fixture, interceptors);
        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(x => x.CurrentStoreKey).Returns(storeKey);
        _storeContext = storeContext.Object;
    }

    public CacheService Cache { get; } = new(
        new AppCaches(new ObjectCacheAppCache(), NoAppCache.Instance, new IsolatedCaches(_ => NoAppCache.Instance)),
        Options.Create(new CacheOptions()));

    /// <summary>A new service, as each request gets.</summary>
    public MerchelloStoreSettingsService Service => new(
        _scopeProvider,
        Cache,
        Monitor(new MerchelloSettings { StoreCurrencyCode = "USD" }),
        Monitor(new CheckoutSettings()),
        Monitor(new AbandonedCheckoutSettings()),
        Monitor(new InvoiceReminderSettings()),
        Monitor(new EmailSettings()),
        Mock.Of<IHttpContextAccessor>(),
        Mock.Of<IMediaUrlResolver>(),
        NullLogger<MerchelloStoreSettingsService>.Instance,
        storeContext: _storeContext);

    private static IOptionsMonitor<T> Monitor<T>(T value) where T : class =>
        Mock.Of<IOptionsMonitor<T>>(x => x.CurrentValue == value);
}
