using Merchello.Core;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

/// <summary>
/// CC-7: provider-manager cache invalidation runs after the configuration write has committed, so it must
/// not observe the request token. An aborted request would otherwise leave the just-saved configuration
/// stale in this node's in-memory provider cache.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditProviderCacheInvalidationTests : IClassFixture<ServiceTestFixture>
{
    private const string FlatRateKey = "flat-rate";
    private const string UpsKey = "ups";
    private const string ManualTaxAlias = "manual";

    private readonly ServiceTestFixture _fixture;
    private CancellationTokenSource? _abortOnNextSave;

    public PostAuditProviderCacheInvalidationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC7_Shipping_SaveConfiguration_WhenRequestAbortsAfterTheWrite_NextReadReturnsTheNewConfiguration()
    {
        var existing = await SeedShippingConfigurationAsync(FlatRateKey, "Old Flat Rate", sortOrder: 0);
        var cacheService = new Mock<ICacheService>();
        List<CancellationToken> quoteInvalidationTokens = [];
        cacheService
            .Setup(c => c.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken token) =>
            {
                quoteInvalidationTokens.Add(token);
                return Task.CompletedTask;
            });
        using var manager = CreateShippingManager(cacheService.Object);

        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: false))!.DisplayName.ShouldBe("Old Flat Rate");

        using var requestCts = new CancellationTokenSource();
        var exception = await RunWithRequestAbortedAfterSaveAsync(requestCts, () => manager.SaveConfigurationAsync(
            new ShippingProviderConfiguration
            {
                Id = existing.Id,
                ProviderKey = FlatRateKey,
                DisplayName = "New Flat Rate",
                IsEnabled = true,
                SortOrder = 0
            },
            requestCts.Token));

        (await LoadShippingConfigurationAsync(existing.Id))!.DisplayName.ShouldBe("New Flat Rate");
        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: false))!.DisplayName.ShouldBe("New Flat Rate");
        exception.ShouldBeNull();
        quoteInvalidationTokens.Count.ShouldBe(1);
        quoteInvalidationTokens.ShouldAllBe(token => !token.CanBeCanceled);
    }

    [Fact]
    public async Task CC7_Shipping_SetProviderEnabled_WhenRequestAbortsAfterTheWrite_NextReadSeesTheProviderDisabled()
    {
        var existing = await SeedShippingConfigurationAsync(FlatRateKey, "Flat Rate", sortOrder: 0);
        using var manager = CreateShippingManager();

        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: true)).ShouldNotBeNull();

        using var requestCts = new CancellationTokenSource();
        var exception = await RunWithRequestAbortedAfterSaveAsync(
            requestCts,
            () => manager.SetProviderEnabledAsync(existing.Id, enabled: false, requestCts.Token));

        (await LoadShippingConfigurationAsync(existing.Id))!.IsEnabled.ShouldBeFalse();
        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: true)).ShouldBeNull();
        exception.ShouldBeNull();
    }

    [Fact]
    public async Task CC7_Shipping_UpdateSortOrder_WhenRequestAbortsAfterTheWrite_NextReadReturnsTheNewOrder()
    {
        var flatRate = await SeedShippingConfigurationAsync(FlatRateKey, "Flat Rate", sortOrder: 0);
        var ups = await SeedShippingConfigurationAsync(UpsKey, "UPS", sortOrder: 1);
        using var manager = CreateShippingManager();

        (await manager.GetEnabledProvidersAsync()).Select(p => p.Metadata.Key).ShouldBe([FlatRateKey, UpsKey]);

        using var requestCts = new CancellationTokenSource();
        var succeeded = false;
        var exception = await RunWithRequestAbortedAfterSaveAsync(requestCts, async () =>
            succeeded = (await manager.UpdateSortOrderAsync([ups.Id, flatRate.Id], requestCts.Token)).Success);

        (await manager.GetEnabledProvidersAsync()).Select(p => p.Metadata.Key).ShouldBe([UpsKey, FlatRateKey]);
        exception.ShouldBeNull();
        succeeded.ShouldBeTrue("the reorder is committed, so it must not be reported as failed");
    }

    [Fact]
    public async Task CC7_Shipping_DeleteConfiguration_WhenRequestAbortsAfterTheWrite_NextReadNoLongerReturnsTheConfiguration()
    {
        var existing = await SeedShippingConfigurationAsync(FlatRateKey, "Flat Rate", sortOrder: 0);
        using var manager = CreateShippingManager();

        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: false))!.Configuration.ShouldNotBeNull();

        using var requestCts = new CancellationTokenSource();
        var exception = await RunWithRequestAbortedAfterSaveAsync(
            requestCts,
            () => manager.DeleteConfigurationAsync(existing.Id, requestCts.Token));

        (await LoadShippingConfigurationAsync(existing.Id)).ShouldBeNull();
        (await manager.GetProviderAsync(FlatRateKey, requireEnabled: false))!.Configuration.ShouldBeNull();
        exception.ShouldBeNull();
    }

    [Fact]
    public async Task CC7_Tax_SaveProviderSettings_WhenRequestAbortsAfterTheWrite_NextReadReturnsTheNewSettings()
    {
        using var manager = CreateTaxManager();
        (await manager.SaveProviderSettingsAsync(ManualTaxAlias, new Dictionary<string, string> { ["note"] = "old" })).ShouldBeTrue();
        (await GetTaxProviderAsync(manager)).Configuration!.GetValue("note").ShouldBe("old");

        using var requestCts = new CancellationTokenSource();
        var exception = await RunWithRequestAbortedAfterSaveAsync(requestCts, () => manager.SaveProviderSettingsAsync(
            ManualTaxAlias,
            new Dictionary<string, string> { ["note"] = "new" },
            requestCts.Token));

        (await GetTaxProviderAsync(manager)).Configuration!.GetValue("note").ShouldBe("new");
        exception.ShouldBeNull();
    }

    [Fact]
    public async Task CC7_Tax_SetActiveProvider_WhenRequestAbortsAfterTheWrite_NextReadSeesTheProviderActive()
    {
        using var manager = CreateTaxManager();
        (await GetTaxProviderAsync(manager)).IsActive.ShouldBeFalse();

        using var requestCts = new CancellationTokenSource();
        var exception = await RunWithRequestAbortedAfterSaveAsync(
            requestCts,
            () => manager.SetActiveProviderAsync(ManualTaxAlias, requestCts.Token));

        (await GetTaxProviderAsync(manager)).IsActive.ShouldBeTrue();
        exception.ShouldBeNull();
    }

    [Fact]
    public async Task CC7_Tax_GetActiveProvider_WhenRequestAbortsDuringDefaultActivation_NextCallStillResolvesTheActiveProvider()
    {
        using var manager = CreateTaxManager();
        (await GetTaxProviderAsync(manager)).IsActive.ShouldBeFalse();

        // First-ever resolution auto-activates the built-in manual provider; the request dies right after that write.
        // The remaining (cancellable) read may throw - what matters is that the committed activation is not hidden.
        using var requestCts = new CancellationTokenSource();
        await RunWithRequestAbortedAfterSaveAsync(requestCts, () => manager.GetActiveProviderAsync(requestCts.Token));

        var active = await manager.GetActiveProviderAsync();
        active.ShouldNotBeNull("a stale provider cache would hide the persisted active tax provider");
        active!.Metadata.Alias.ShouldBe(ManualTaxAlias);
    }

    /// <summary>
    /// Runs <paramref name="action"/> and cancels <paramref name="requestCts"/> from the DbContext
    /// <c>SavedChanges</c> hook, i.e. after the write succeeded but before the manager's post-commit phase.
    /// </summary>
    private async Task<Exception?> RunWithRequestAbortedAfterSaveAsync(CancellationTokenSource requestCts, Func<Task> action)
    {
        _abortOnNextSave = requestCts;
        try
        {
            var exception = await Record.ExceptionAsync(action);
            requestCts.IsCancellationRequested.ShouldBeTrue("the save under test must have written through the hooked scope provider");
            return exception;
        }
        finally
        {
            _abortOnNextSave = null;
        }
    }

    private IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProviderWithSaveHook() =>
        TestEfCoreScopeProviderProxy.Create(() =>
        {
            var dbContext = _fixture.CreateDbContext();
            dbContext.SavedChanges += (_, _) => _abortOnNextSave?.Cancel();
            return dbContext;
        });

    private ShippingProviderManager CreateShippingManager(ICacheService? cacheService = null)
    {
        var scopeFactory = new PostcodeMatcherScopeFactory(_fixture.GetService<IServiceScopeFactory>());
        return new(
            new ExtensionManager(scopeFactory),
            scopeFactory,
            CreateScopeProviderWithSaveHook(),
            NullLogger<ShippingProviderManager>.Instance,
            cacheService: cacheService);
    }

    private TaxProviderManager CreateTaxManager() =>
        new(
            _fixture.GetService<ExtensionManager>(),
            _fixture.GetService<IServiceScopeFactory>(),
            CreateScopeProviderWithSaveHook(),
            new PassthroughProviderSettingsProtector(),
            NullLogger<TaxProviderManager>.Instance);

    private static async Task<RegisteredTaxProvider> GetTaxProviderAsync(TaxProviderManager manager) =>
        (await manager.GetProvidersAsync()).Single(p =>
            string.Equals(p.Metadata.Alias, ManualTaxAlias, StringComparison.OrdinalIgnoreCase));

    private async Task<ShippingProviderConfiguration> SeedShippingConfigurationAsync(string providerKey, string displayName, int sortOrder)
    {
        var configuration = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = providerKey,
            DisplayName = displayName,
            IsEnabled = true,
            SortOrder = sortOrder
        };
        _fixture.DbContext.ProviderConfigurations.Add(configuration);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return configuration;
    }

    private async Task<ShippingProviderConfiguration?> LoadShippingConfigurationAsync(Guid configurationId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.ProviderConfigurations
            .OfType<ShippingProviderConfiguration>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == configurationId);
    }

    /// <summary>
    /// The shared fixture does not register <see cref="IPostcodeMatcher"/>, which the built-in flat-rate
    /// provider needs; supply it per scope and delegate everything else to the fixture.
    /// </summary>
    private sealed class PostcodeMatcherScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new PostcodeMatcherScope(inner.CreateScope());

        private sealed class PostcodeMatcherScope(IServiceScope innerScope) : IServiceScope, IServiceProvider
        {
            private readonly PostcodeMatcher _postcodeMatcher = new();

            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType) =>
                serviceType == typeof(IPostcodeMatcher)
                    ? _postcodeMatcher
                    : innerScope.ServiceProvider.GetService(serviceType);

            public void Dispose() => innerScope.Dispose();
        }
    }
}
