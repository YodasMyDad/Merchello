using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// S14-06: Multi-store credential & stateful instance isolation tests across
/// TaxProviderManager, ShippingProviderManager, FulfilmentProviderManager,
/// ExchangeRateProviderManager, AddressLookupProviderManager, and CommerceProtocolManager.
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB20ProviderIsolationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB20ProviderIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private async Task<(Core.Settings.Models.MerchelloStore DefaultStore, Core.Settings.Models.MerchelloStore UkStore)> CreateTwoStoresAsync()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue(ukRes.Messages.FirstOrDefault()?.Message);
        return (defaultStore, ukRes.ResultObject!);
    }

    [Fact]
    public async Task S14_06_TaxProviderManager_IsolatesInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var extensionManager = _fixture.GetService<ExtensionManager>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var protector = _fixture.ServiceProvider.GetService<IProviderSettingsProtector>()
            ?? new PassthroughProviderSettingsProtector();

        using var manager = new TaxProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            protector,
            NullLogger<TaxProviderManager>.Instance,
            storeContext);

        var discovered = await manager.GetProvidersAsync();
        discovered.ShouldNotBeEmpty();
        var alias = discovered.First().Metadata.Alias;

        // Global configuration
        (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
        {
            ["apiKey"] = "GLOBAL-TAX-KEY"
        })).ShouldBeTrue();

        // UK store override
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
            {
                ["apiKey"] = "UK-TAX-OVERRIDE-KEY"
            })).ShouldBeTrue();
        }

        RegisteredTaxProvider? defaultProv;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        RegisteredTaxProvider? ukProv;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        defaultProv.ShouldNotBeNull();
        ukProv.ShouldNotBeNull();
        ReferenceEquals(defaultProv.Provider, ukProv.Provider).ShouldBeFalse();
        defaultProv.Setting!.StoreId.ShouldBeNull();
        defaultProv.Configuration!.GetValue("apiKey").ShouldBe("GLOBAL-TAX-KEY");
        ukProv.Setting!.StoreId.ShouldBe(ukStore.Id);
        ukProv.Configuration!.GetValue("apiKey").ShouldBe("UK-TAX-OVERRIDE-KEY");

        // Revert UK override -> inherits Global config
        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.Tax, alias);
        revert.Success.ShouldBeTrue();
        manager.RefreshCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = (await manager.GetProvidersAsync()).First(p => p.Metadata.Alias == alias);
            ukAfterRevert.Setting!.StoreId.ShouldBeNull();
            ukAfterRevert.Configuration!.GetValue("apiKey").ShouldBe("GLOBAL-TAX-KEY");
        }
    }

    [Fact]
    public async Task S14_06_ShippingProviderManager_IsolatesInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var scopeFactory = CreateAugmentedScopeFactory(s => s.AddSingleton<IPostcodeMatcher, PostcodeMatcher>());
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new ShippingProviderManager(
            new ExtensionManager(scopeFactory),
            scopeFactory,
            efScopeProvider,
            NullLogger<ShippingProviderManager>.Instance,
            providerSettingsProtector: null,
            cacheService: null,
            storeContext: storeContext);

        var discovered = await manager.GetProvidersAsync();
        discovered.ShouldNotBeEmpty();
        var providerKey = discovered.First().Metadata.Key;

        await manager.SaveConfigurationAsync(new ShippingProviderConfiguration
        {
            ProviderKey = providerKey,
            DisplayName = "Global Shipping",
            IsEnabled = true,
            SettingsJson = """{"accountNumber":"GLOBAL-SHIP-001"}"""
        });

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            await manager.SaveConfigurationAsync(new ShippingProviderConfiguration
            {
                ProviderKey = providerKey,
                DisplayName = "UK Shipping",
                IsEnabled = true,
                SettingsJson = """{"accountNumber":"UK-SHIP-999"}"""
            });
        }

        RegisteredShippingProvider? defaultProv;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultProv = await manager.GetProviderAsync(providerKey, requireEnabled: false);
        }

        RegisteredShippingProvider? ukProv;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukProv = await manager.GetProviderAsync(providerKey, requireEnabled: false);
        }

        defaultProv.ShouldNotBeNull();
        ukProv.ShouldNotBeNull();
        ReferenceEquals(defaultProv.Provider, ukProv.Provider).ShouldBeFalse();
        defaultProv.Configuration!.StoreId.ShouldBeNull();
        defaultProv.Configuration.SettingsJson!.ShouldContain("GLOBAL-SHIP-001");
        ukProv.Configuration!.StoreId.ShouldBe(ukStore.Id);
        ukProv.Configuration.SettingsJson!.ShouldContain("UK-SHIP-999");

        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.Shipping, providerKey);
        revert.Success.ShouldBeTrue();
        manager.ClearCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = await manager.GetProviderAsync(providerKey, requireEnabled: false);
            ukAfterRevert.ShouldNotBeNull();
            ukAfterRevert.Configuration!.StoreId.ShouldBeNull();
            ukAfterRevert.Configuration.SettingsJson!.ShouldContain("GLOBAL-SHIP-001");
        }
    }

    [Fact]
    public async Task S14_06_FulfilmentProviderManager_IsolatesInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var scopeFactory = CreateAugmentedScopeFactory(s =>
        {
            s.AddSingleton(Mock.Of<IFtpClientFactory>());
            s.AddSingleton<SupplierDirectCsvGenerator>();
        });
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new FulfilmentProviderManager(
            new ExtensionManager(scopeFactory),
            scopeFactory,
            efScopeProvider,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentProviderManager>.Instance,
            providerSettingsProtector: null,
            storeContext: storeContext);

        var discovered = await manager.GetProvidersAsync();
        discovered.ShouldNotBeEmpty();
        var providerKey = discovered.First().Metadata.Key;

        await manager.SaveConfigurationAsync(new FulfilmentProviderConfiguration
        {
            ProviderKey = providerKey,
            DisplayName = "Global 3PL",
            IsEnabled = true,
            SettingsJson = """{"apiToken":"GLOBAL-3PL-TOKEN"}"""
        });

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            await manager.SaveConfigurationAsync(new FulfilmentProviderConfiguration
            {
                ProviderKey = providerKey,
                DisplayName = "UK 3PL",
                IsEnabled = true,
                SettingsJson = """{"apiToken":"UK-3PL-TOKEN"}"""
            });
        }

        RegisteredFulfilmentProvider? defaultProv;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultProv = await manager.GetProviderAsync(providerKey, requireEnabled: false);
        }

        RegisteredFulfilmentProvider? ukProv;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukProv = await manager.GetProviderAsync(providerKey, requireEnabled: false);
        }

        defaultProv.ShouldNotBeNull();
        ukProv.ShouldNotBeNull();
        ReferenceEquals(defaultProv.Provider, ukProv.Provider).ShouldBeFalse();
        defaultProv.Configuration!.StoreId.ShouldBeNull();
        defaultProv.Configuration.SettingsJson!.ShouldContain("GLOBAL-3PL-TOKEN");
        ukProv.Configuration!.StoreId.ShouldBe(ukStore.Id);
        ukProv.Configuration.SettingsJson!.ShouldContain("UK-3PL-TOKEN");

        // The revert goes through the provider manager, which guards the store's open orders.
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.DeleteConfigurationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken token) => manager.DeleteConfigurationAsync(id, token));
        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.Fulfilment, providerKey);
        _fixture.ResetMocks();
        revert.Success.ShouldBeTrue();
        manager.ClearCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = await manager.GetProviderAsync(providerKey, requireEnabled: false);
            ukAfterRevert.ShouldNotBeNull();
            ukAfterRevert.Configuration!.StoreId.ShouldBeNull();
            ukAfterRevert.Configuration.SettingsJson!.ShouldContain("GLOBAL-3PL-TOKEN");
        }
    }

    [Fact]
    public async Task S14_06_ExchangeRateProviderManager_IsolatesInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var extensionManager = _fixture.GetService<ExtensionManager>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new ExchangeRateProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<ExchangeRateProviderManager>.Instance,
            providerSettingsProtector: null,
            storeContext: storeContext);

        var discovered = await manager.GetProvidersAsync();
        discovered.ShouldNotBeEmpty();
        var alias = discovered.First().Metadata.Alias;

        (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
        {
            ["apiKey"] = "GLOBAL-FX-KEY"
        })).ShouldBeTrue();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
            {
                ["apiKey"] = "UK-FX-KEY"
            })).ShouldBeTrue();
        }

        RegisteredExchangeRateProvider? defaultProv;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        RegisteredExchangeRateProvider? ukProv;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        defaultProv.ShouldNotBeNull();
        ukProv.ShouldNotBeNull();
        ReferenceEquals(defaultProv.Provider, ukProv.Provider).ShouldBeFalse();
        defaultProv.Setting!.StoreId.ShouldBeNull();
        defaultProv.Setting.SettingsJson!.ShouldContain("GLOBAL-FX-KEY");
        ukProv.Setting!.StoreId.ShouldBe(ukStore.Id);
        ukProv.Setting.SettingsJson!.ShouldContain("UK-FX-KEY");

        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.ExchangeRate, alias);
        revert.Success.ShouldBeTrue();
        manager.RefreshCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = (await manager.GetProvidersAsync()).First(p => p.Metadata.Alias == alias);
            ukAfterRevert.Setting!.StoreId.ShouldBeNull();
            ukAfterRevert.Setting.SettingsJson!.ShouldContain("GLOBAL-FX-KEY");
        }
    }

    [Fact]
    public async Task S14_06_AddressLookupProviderManager_IsolatesInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var extensionManager = _fixture.GetService<ExtensionManager>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new AddressLookupProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<AddressLookupProviderManager>.Instance,
            providerSettingsProtector: null,
            storeContext: storeContext);

        var discovered = await manager.GetProvidersAsync();
        discovered.ShouldNotBeEmpty();
        var alias = discovered.First().Metadata.Alias;

        (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
        {
            ["apiKey"] = "GLOBAL-ADDR-KEY"
        })).ShouldBeTrue();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            (await manager.SaveProviderSettingsAsync(alias, new Dictionary<string, string>
            {
                ["apiKey"] = "UK-ADDR-KEY"
            })).ShouldBeTrue();
        }

        RegisteredAddressLookupProvider? defaultProv;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        RegisteredAddressLookupProvider? ukProv;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukProv = (await manager.GetProvidersAsync()).FirstOrDefault(p => p.Metadata.Alias == alias);
        }

        defaultProv.ShouldNotBeNull();
        ukProv.ShouldNotBeNull();
        ReferenceEquals(defaultProv.Provider, ukProv.Provider).ShouldBeFalse();
        defaultProv.Setting!.StoreId.ShouldBeNull();
        defaultProv.Setting.SettingsJson!.ShouldContain("GLOBAL-ADDR-KEY");
        ukProv.Setting!.StoreId.ShouldBe(ukStore.Id);
        ukProv.Setting.SettingsJson!.ShouldContain("UK-ADDR-KEY");

        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.AddressLookup, alias);
        revert.Success.ShouldBeTrue();
        manager.RefreshCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = (await manager.GetProvidersAsync()).First(p => p.Metadata.Alias == alias);
            ukAfterRevert.Setting!.StoreId.ShouldBeNull();
            ukAfterRevert.Setting.SettingsJson!.ShouldContain("GLOBAL-ADDR-KEY");
        }
    }

    [Fact]
    public async Task S14_06_CommerceProtocolManager_IsolatesManifestCachePerStore()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var storeContext = _fixture.GetService<IStoreContext>();
        var cacheService = _fixture.GetService<ICacheService>();

        var adapterMock = new Mock<ICommerceProtocolAdapter>();
        adapterMock.SetupGet(a => a.Metadata).Returns(new CommerceProtocolAdapterMetadata(
            Alias: "ucp",
            DisplayName: "UCP",
            Version: "1.0",
            Icon: null,
            Description: null,
            SupportsIdentityLinking: false,
            SupportsOrderWebhooks: true));
        adapterMock.SetupGet(a => a.IsEnabled).Returns(true);
        adapterMock
            .Setup(a => a.GenerateManifestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new { storeKey = storeContext.CurrentStoreKey, storeId = storeContext.CurrentStoreId });

        using var protocolManager = new CommerceProtocolManager(
            [adapterMock.Object],
            cacheService,
            NullLogger<CommerceProtocolManager>.Instance,
            storeContext);

        object? defaultManifest;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultManifest = await protocolManager.GetCachedManifestAsync("ucp");
        }

        object? ukManifest;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukManifest = await protocolManager.GetCachedManifestAsync("ucp");
        }

        defaultManifest.ShouldNotBeNull();
        ukManifest.ShouldNotBeNull();
        ReferenceEquals(defaultManifest, ukManifest).ShouldBeFalse();
        defaultManifest.ToString()!.ShouldContain(defaultStore.StoreKey);
        ukManifest.ToString()!.ShouldContain(ukStore.StoreKey);
        adapterMock.Verify(a => a.GenerateManifestAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task S14_05_SearchProviderManager_ActiveDatabaseProvider_EnforcesMultiStoreProductIsolation()
    {
        var (defaultStore, ukStore) = await CreateTwoStoresAsync();
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var defaultRoot = dataBuilder.CreateProductRoot("US Exclusive Jacket", taxGroup);
        var defaultProd = dataBuilder.CreateProduct("US Exclusive Jacket", defaultRoot, price: 80m);
        defaultProd.Sku = "US-JACKET-1";

        var ukRoot = dataBuilder.CreateProductRoot("UK Exclusive Coat", taxGroup);
        var ukProd = dataBuilder.CreateProduct("UK Exclusive Coat", ukRoot, price: 95m);
        ukProd.Sku = "UK-COAT-1";
        await dataBuilder.SaveChangesAsync();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        (await multiStoreService.SetStoreProductsAsync(defaultStore.Id, restrictCatalogToAssignedProducts: true, [defaultRoot.Id])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreProductsAsync(ukStore.Id, restrictCatalogToAssignedProducts: true, [ukRoot.Id])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = _fixture.GetService<IStoreContext>();
        var extensionManager = _fixture.GetService<ExtensionManager>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new SearchProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<SearchProviderManager>.Instance,
            new PassthroughProviderSettingsProtector(),
            _fixture.CacheServiceMock.Object);

        var activeProvider = await manager.GetActiveProviderAsync();
        activeProvider.ShouldNotBeNull();
        activeProvider!.Metadata.Key.ShouldBe("database");

        // Verify DatabaseSearchProvider strictly isolates each store's assigned catalog
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var ukResults = await activeProvider.SearchAsync(new SearchQuery
            {
                Query = "Exclusive",
                StoreId = ukStore.Id,
                Page = 1,
                PageSize = 20
            });
            ukResults.TotalCount.ShouldBe(1);
            ukResults.Hits.Select(i => i.ProductRootId).ShouldBe([ukRoot.Id]);
        }

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var defaultResults = await activeProvider.SearchAsync(new SearchQuery
            {
                Query = "Exclusive",
                StoreId = defaultStore.Id,
                Page = 1,
                PageSize = 20
            });
            defaultResults.TotalCount.ShouldBe(1);
            defaultResults.Hits.Select(i => i.ProductRootId).ShouldBe([defaultRoot.Id]);
        }
    }

    private IServiceScopeFactory CreateAugmentedScopeFactory(Action<IServiceCollection> configure)
    {
        var extras = new ServiceCollection();
        configure(extras);
        var extraProvider = extras.BuildServiceProvider();
        var innerFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        return new CompositeServiceScopeFactory(innerFactory, extraProvider);
    }

    private sealed class CompositeServiceScopeFactory(
        IServiceScopeFactory innerFactory,
        ServiceProvider extraProvider) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var innerScope = innerFactory.CreateScope();
            var extraScope = extraProvider.CreateScope();
            return new CompositeServiceScope(innerScope, extraScope);
        }
    }

    private sealed class CompositeServiceScope(IServiceScope innerScope, IServiceScope extraScope) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new CompositeServiceProvider(innerScope.ServiceProvider, extraScope.ServiceProvider);

        public void Dispose()
        {
            extraScope.Dispose();
            innerScope.Dispose();
        }
    }

    private sealed class CompositeServiceProvider(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => primary.GetService(serviceType) ?? fallback.GetService(serviceType);
    }
}
