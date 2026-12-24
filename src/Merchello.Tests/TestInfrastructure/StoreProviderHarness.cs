using System.Reflection;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Dtos;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Runs the same multi-store provider scenario against each kind of provider. Every call builds a new manager, as a new
/// request on any server does, and reads the credentials from the provider instance that would call the gateway.
/// </summary>
internal sealed class StoreProviderHarness
{
    public const string Payment = "payment";
    public const string Shipping = "shipping";
    public const string Fulfilment = "fulfilment";
    public const string Tax = "tax";
    public const string ExchangeRate = "exchange-rate";
    public const string AddressLookup = "address-lookup";
    public const string Review = "review";

    private readonly ServiceTestFixture _fixture;
    private readonly string _kind;
    private readonly string? _alias;
    private readonly IServiceScopeFactory _scopeFactory;
    private IEFCoreScopeProvider<MerchelloDbContext> _efScopeProvider;
    private readonly IProviderSettingsProtector _protector;
    private readonly IStoreContext _storeContext;

    /// <param name="alias">The provider to use, or null for the usual one of this kind.</param>
    /// <param name="protector">Encrypts stored settings. The default one leaves them readable.</param>
    public StoreProviderHarness(ServiceTestFixture fixture, string kind, string? alias = null, IProviderSettingsProtector? protector = null)
    {
        _fixture = fixture;
        _kind = kind;
        _alias = alias;
        _efScopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        _protector = protector ?? fixture.ServiceProvider.GetService<IProviderSettingsProtector>() ?? new PassthroughProviderSettingsProtector();
        _storeContext = fixture.GetService<IStoreContext>();

        var extras = new ServiceCollection();
        extras.AddSingleton<IPostcodeMatcher, PostcodeMatcher>();
        extras.AddSingleton(Mock.Of<IFtpClientFactory>());
        extras.AddSingleton<SupplierDirectCsvGenerator>();
        _scopeFactory = new FallbackScopeFactory(
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            extras.BuildServiceProvider());
    }

    /// <summary>Services that every built-in provider can start with.</summary>
    public IServiceScopeFactory ScopeFactory => _scopeFactory;

    /// <summary>Payment, shipping and fulfilment providers have their own on/off switch. The others have one active provider.</summary>
    public bool HasSwitchPerProvider => _kind is Payment or Shipping or Fulfilment;

    public string Alias => _alias ?? _kind switch
    {
        Payment => "paypal",
        Shipping => "fedex",
        Fulfilment => "shipbob",
        Tax => "taxjar",
        ExchangeRate => "frankfurter",
        AddressLookup => "google-places",
        _ => Constants.ReviewProviders.Aliases.ReviewsIo
    };

    public async Task<MerchelloStore> CreateStoreAsync(string storeKey)
    {
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var result = await stores.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = storeKey,
            StoreKey = storeKey,
            StoreCurrencyCode = "GBP"
        });
        result.Success.ShouldBeTrue();
        return result.ResultObject!;
    }

    public IDisposable Enter(MerchelloStore store) =>
        _storeContext.BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

    /// <summary>Runs the managers' database commands through an interceptor until the result is disposed.</summary>
    public IDisposable Intercept(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor)
    {
        var previous = _efScopeProvider;
        _efScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, interceptor);
        return new Restore(() => _efScopeProvider = previous);
    }

    public async Task<List<ProviderConfigurationField>> GetFieldsAsync() =>
        (await UseAsync(async m => ((IEnumerable<ProviderConfigurationField>)await Describe(await FindAsync(m)).GetFields()).ToList()));

    public async Task<string> GetSecretKeyAsync() =>
        (await GetFieldsAsync()).First(f => f.IsRequired && f.IsSensitive).Key;

    /// <summary>Made-up values for every required field. Each one starts with <paramref name="owner"/>.</summary>
    public async Task<Dictionary<string, string>> CreateValuesAsync(string owner) =>
        (await GetFieldsAsync())
            .Where(f => f.IsRequired && string.IsNullOrWhiteSpace(f.DefaultValue))
            .ToDictionary(f => f.Key, f => f.FieldType == ConfigurationFieldType.Number ? "42" : $"{owner}-{f.Key}");

    public async Task<Guid> SeedRowAsync(
        Guid? storeId,
        Dictionary<string, string>? values,
        bool isEnabled = true,
        bool isTestMode = false)
    {
        ProviderConfiguration row = _kind switch
        {
            Payment => new PaymentProviderSetting { IsTestMode = isTestMode },
            Shipping => new ShippingProviderConfiguration(),
            Fulfilment => new FulfilmentProviderConfiguration(),
            Tax => new TaxProviderSetting(),
            ExchangeRate => new ExchangeRateProviderSetting(),
            AddressLookup => new AddressLookupProviderSetting(),
            _ => new ReviewProviderSetting()
        };
        row.StoreId = storeId;
        row.ProviderKey = Alias;
        row.DisplayName = Alias;
        row.IsEnabled = isEnabled;
        row.SettingsJson = values == null ? null : _protector.Protect(JsonSerializer.Serialize(values));

        await using var db = _fixture.CreateDbContext();
        db.ProviderConfigurations.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    public async Task ChangeRowAsync(Guid id, Action<ProviderConfiguration> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.ProviderConfigurations.SingleAsync(c => c.Id == id));
        await db.SaveChangesAsync();
    }

    public async Task DeleteRowAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        db.ProviderConfigurations.Remove(await db.ProviderConfigurations.SingleAsync(c => c.Id == id));
        await db.SaveChangesAsync();
    }

    public IProviderSettingsProtector Protector => _protector;

    public string Protect(Dictionary<string, string> values) => _protector.Protect(JsonSerializer.Serialize(values))!;

    /// <summary>The setting values that are really stored on a store's row, or null when it only says whose it uses.</summary>
    public async Task<string?> ReadStoredSettingsAsync(Guid storeId) =>
        await ReadStoredTextAsync(storeId) is { } text && !text.Contains("\"$use\"") ? text : null;

    /// <summary>Everything that is stored on a store's row in the place of its settings, decrypted.</summary>
    public async Task<string?> ReadStoredTextAsync(Guid storeId)
    {
        await using var db = _fixture.CreateDbContext();
        var stored = (await db.ProviderConfigurations.AsNoTracking().SingleAsync(c => c.StoreId == storeId && c.ProviderKey == Alias)).SettingsJson;
        return string.IsNullOrWhiteSpace(stored) ? null : _protector.Unprotect(stored);
    }

    /// <summary>The provider's row as the current store sees it.</summary>
    public Task<ProviderConfiguration?> GetRowAsync() => UseAsync(async m => Describe(await FindAsync(m)).Row);

    /// <summary>A setting as the provider instance of the current store would use it for a gateway call.</summary>
    public Task<string?> GetInstanceValueAsync(string key) =>
        UseAsync(async m => ReadInstanceValue(Describe(await FindAsync(m)).Instance, key));

    public Task<bool> IsOnAsync() => UseAsync(async m => m switch
    {
        PaymentProviderManager p => await p.GetProviderAsync(Alias, requireEnabled: true) != null,
        ShippingProviderManager s => await s.GetProviderAsync(Alias, requireEnabled: true) != null,
        FulfilmentProviderManager f => await f.GetProviderAsync(Alias, requireEnabled: true) != null,
        TaxProviderManager t => (await t.GetActiveProviderAsync())?.Metadata.Alias == Alias,
        ExchangeRateProviderManager e => (await e.GetActiveProviderAsync())?.Metadata.Alias == Alias,
        AddressLookupProviderManager a => (await a.GetActiveProviderAsync())?.Metadata.Alias == Alias,
        _ => (await ((ReviewProviderManager)m).GetActiveProviderAsync())?.Metadata.Alias == Alias
    });

    public async Task SwitchAsync(bool isOn)
    {
        var id = (await GetRowAsync())!.Id;
        var succeeded = await UseAsync(async m => m switch
        {
            PaymentProviderManager p => (await p.SetProviderEnabledAsync(id, isOn)).Success,
            ShippingProviderManager s => await s.SetProviderEnabledAsync(id, isOn),
            FulfilmentProviderManager f => await f.SetProviderEnabledAsync(id, isOn),
            TaxProviderManager t => await t.SetActiveProviderAsync(isOn ? Alias : "manual"),
            ExchangeRateProviderManager e => await e.SetActiveProviderAsync(Alias),
            AddressLookupProviderManager a => isOn ? await a.SetActiveProviderAsync(Alias) : await a.DeactivateAllProvidersAsync(),
            _ => await ((ReviewProviderManager)m).SetActiveProviderAsync(isOn ? Alias : Constants.ReviewProviders.Aliases.Merchello)
        });
        succeeded.ShouldBeTrue();
    }

    public Task ReorderAsync(params Guid[] ids) => UseAsync(async m =>
    {
        switch (m)
        {
            case PaymentProviderManager p:
                (await p.UpdateProviderSortOrderAsync(ids)).Success.ShouldBeTrue();
                break;
            case ShippingProviderManager s:
                (await s.UpdateSortOrderAsync(ids)).Success.ShouldBeTrue();
                break;
            case FulfilmentProviderManager f:
                await f.UpdateSortOrderAsync(ids);
                break;
        }

        return true;
    });

    /// <summary>Saves provider settings through the backoffice endpoint.</summary>
    public async Task<IActionResult> PutAsync(
        Dictionary<string, string>? values = null,
        bool? useGlobal = null,
        string? displayName = null,
        bool? isTestMode = null)
    {
        var id = (await GetRowAsync())?.Id ?? Guid.Empty;
        return await UseAsync(async m => m switch
        {
            PaymentProviderManager p => await PaymentController(p).UpdateProviderSetting(id, new UpdatePaymentProviderDto
            {
                DisplayName = displayName,
                IsTestMode = isTestMode,
                Configuration = values,
                UseGlobalConfiguration = useGlobal
            }),
            ShippingProviderManager s => await ShippingController(s).UpdateProviderConfiguration(id, new UpdateShippingProviderDto
            {
                DisplayName = displayName,
                Configuration = values,
                UseGlobalConfiguration = useGlobal
            }),
            FulfilmentProviderManager f => await FulfilmentController(f).UpdateProviderConfiguration(id, new UpdateFulfilmentProviderDto
            {
                DisplayName = displayName,
                Configuration = values,
                UseGlobalConfiguration = useGlobal
            }),
            TaxProviderManager t => await new TaxProvidersApiController(t, _storeContext).SaveProviderSettings(
                Alias, new SaveTaxProviderSettingsDto { Configuration = values ?? [], UseGlobalConfiguration = useGlobal }),
            AddressLookupProviderManager a => await new AddressLookupProvidersApiController(a, _storeContext).SaveProviderSettings(
                Alias, new SaveAddressLookupProviderSettingsDto { Configuration = values ?? [], UseGlobalConfiguration = useGlobal }),
            _ => await new ReviewProvidersApiController((ReviewProviderManager)m, _storeContext).SaveProviderSettings(
                Alias, new SaveReviewProviderSettingsDto { Configuration = values ?? [], UseGlobalConfiguration = useGlobal })
        });
    }

    /// <summary>What the backoffice receives about the provider, as JSON.</summary>
    public async Task<JsonElement> GetDtoAsync()
    {
        var id = (await GetRowAsync())!.Id;
        object dto = await UseAsync<object>(async m => m switch
        {
            PaymentProviderManager p => ((OkObjectResult)await PaymentController(p).GetProviderSetting(id)).Value!,
            ShippingProviderManager s => ((OkObjectResult)await ShippingController(s).GetProviderConfiguration(id)).Value!,
            FulfilmentProviderManager f => ((OkObjectResult)await FulfilmentController(f).GetProviderConfiguration(id)).Value!,
            TaxProviderManager t => (await new TaxProvidersApiController(t, _storeContext).GetProviders()).Single(d => d.Alias == Alias),
            AddressLookupProviderManager a => (await new AddressLookupProvidersApiController(a, _storeContext).GetProviders()).Single(d => d.Alias == Alias),
            _ => (await new ReviewProvidersApiController((ReviewProviderManager)m, _storeContext).GetProviders()).Single(d => d.Alias == Alias)
        });
        return JsonSerializer.SerializeToElement(dto);
    }

    /// <summary>Runs the "test this provider" endpoint as a user without rights on the global settings.</summary>
    public async Task<IActionResult> TestAsStoreUserAsync()
    {
        var id = (await GetRowAsync())!.Id;
        return await UseAsync(async m => m switch
        {
            PaymentProviderManager p => await PaymentController(p).TestProvider(id, new TestPaymentProviderDto { Amount = 1m }),
            ShippingProviderManager s => await ShippingController(s).TestProvider(id, new TestShippingProviderDto { WarehouseId = Guid.NewGuid(), CountryCode = "GB" }),
            FulfilmentProviderManager f => await FulfilmentController(f).TestProvider(id),
            TaxProviderManager t => await new TaxProvidersApiController(t, _storeContext).TestProvider(Alias),
            AddressLookupProviderManager a => await new AddressLookupProvidersApiController(a, _storeContext).TestProvider(Alias),
            _ => await new ReviewProvidersApiController((ReviewProviderManager)m, _storeContext).TestProvider(Alias)
        });
    }

    public Task<T> UsePaymentManagerAsync<T>(Func<PaymentProviderManager, Task<T>> action) =>
        UseAsync(m => action((PaymentProviderManager)m));

    public Task<T> UseFulfilmentManagerAsync<T>(Func<FulfilmentProviderManager, Task<T>> action) =>
        UseAsync(m => action((FulfilmentProviderManager)m));

    /// <summary>Runs an action with this kind's manager, the settings protector and the store context registered.</summary>
    public Task<T> UseServicesAsync<T>(Func<IServiceProvider, Task<T>> action, Action<IServiceCollection>? addServices = null) => UseAsync(async m =>
    {
        var managerInterface = m.GetType().GetInterfaces().Single(i => i.Name == "I" + m.GetType().Name);
        var collection = new ServiceCollection()
            .AddSingleton(_protector)
            .AddSingleton(_storeContext)
            .AddSingleton(managerInterface, m);
        addServices?.Invoke(collection);
        await using var services = collection.BuildServiceProvider();
        return await action(services);
    });

    private async Task<T> UseAsync<T>(Func<object, Task<T>> action)
    {
        var extensions = new ExtensionManager(_scopeFactory);
        using var manager = (IDisposable)(object)(_kind switch
        {
            Payment => (object)new PaymentProviderManager(extensions, _scopeFactory, _efScopeProvider, NullLogger<PaymentProviderManager>.Instance, _protector, _storeContext),
            Shipping => new ShippingProviderManager(extensions, _scopeFactory, _efScopeProvider, NullLogger<ShippingProviderManager>.Instance, _protector, null, _storeContext),
            Fulfilment => new FulfilmentProviderManager(extensions, _scopeFactory, _efScopeProvider, Options.Create(new FulfilmentSettings()), NullLogger<FulfilmentProviderManager>.Instance, _protector, _storeContext),
            Tax => new TaxProviderManager(extensions, _scopeFactory, _efScopeProvider, _protector, NullLogger<TaxProviderManager>.Instance, _storeContext),
            ExchangeRate => new ExchangeRateProviderManager(extensions, _scopeFactory, _efScopeProvider, NullLogger<ExchangeRateProviderManager>.Instance, _protector, _storeContext),
            AddressLookup => new AddressLookupProviderManager(extensions, _scopeFactory, _efScopeProvider, NullLogger<AddressLookupProviderManager>.Instance, _protector, _storeContext),
            _ => new ReviewProviderManager(extensions, _scopeFactory, _efScopeProvider, _protector, NullLogger<ReviewProviderManager>.Instance, _storeContext)
        });
        return await action(manager);
    }

    private async Task<object> FindAsync(object manager) => manager switch
    {
        PaymentProviderManager p => (await p.GetProviderAsync(Alias, requireEnabled: false))!,
        ShippingProviderManager s => (await s.GetProviderAsync(Alias, requireEnabled: false))!,
        FulfilmentProviderManager f => (await f.GetProviderAsync(Alias, requireEnabled: false))!,
        TaxProviderManager t => (await t.GetProvidersAsync()).Single(p => p.Metadata.Alias == Alias),
        ExchangeRateProviderManager e => (await e.GetProvidersAsync()).Single(p => p.Metadata.Alias == Alias),
        AddressLookupProviderManager a => (await a.GetProvidersAsync()).Single(p => p.Metadata.Alias == Alias),
        _ => (await ((ReviewProviderManager)manager).GetProvidersAsync()).Single(p => p.Metadata.Alias == Alias)
    };

    private static (object Instance, ProviderConfiguration? Row, Func<ValueTask<IEnumerable<ProviderConfigurationField>>> GetFields) Describe(object registered) =>
        registered switch
        {
            RegisteredPaymentProvider p => (p.Provider, p.Setting, () => p.Provider.GetConfigurationFieldsAsync()),
            RegisteredShippingProvider s => (s.Provider, s.Configuration, () => s.Provider.GetConfigurationFieldsAsync()),
            RegisteredFulfilmentProvider f => (f.Provider, f.Configuration, () => f.Provider.GetConfigurationFieldsAsync()),
            RegisteredTaxProvider t => (t.Provider, t.Setting, () => t.Provider.GetConfigurationFieldsAsync()),
            RegisteredExchangeRateProvider e => (e.Provider, e.Setting, () => e.Provider.GetConfigurationFieldsAsync()),
            RegisteredAddressLookupProvider a => (a.Provider, a.Setting, () => a.Provider.GetConfigurationFieldsAsync()),
            _ => DescribeReview((Merchello.Core.Reviews.Providers.Models.RegisteredReviewProvider)registered)
        };

    private static (object, ProviderConfiguration?, Func<ValueTask<IEnumerable<ProviderConfigurationField>>>) DescribeReview(
        Merchello.Core.Reviews.Providers.Models.RegisteredReviewProvider registered) =>
        (registered.Provider, registered.Setting, () => registered.Provider.GetConfigurationFieldsAsync());

    private static string? ReadInstanceValue(object instance, string key)
    {
        var configuration = FindConfigurationProperty(instance.GetType())!.GetValue(instance);
        if (configuration is ProviderConfiguration row)
        {
            return ProviderSettingsMaskingHelper.ParseSettingsAsStrings(row.SettingsJson).GetValueOrDefault(key);
        }

        return configuration?.GetType().GetMethod("GetValue", [typeof(string)])!.Invoke(configuration, [key]) as string;
    }

    private static PropertyInfo? FindConfigurationProperty(Type? type)
    {
        while (type != null)
        {
            var property = type.GetProperty(
                "Configuration",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (property != null)
            {
                return property;
            }

            type = type.BaseType;
        }

        return null;
    }

    private PaymentProvidersApiController PaymentController(PaymentProviderManager manager) => new(
        manager,
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        Mock.Of<IMediaService>(),
        new MediaUrlGeneratorCollection(() => []),
        storeContext: _storeContext);

    private ShippingProvidersApiController ShippingController(ShippingProviderManager manager) => new(
        manager,
        Mock.Of<IWarehouseService>(),
        Mock.Of<IShippingOptionService>(),
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        storeContext: _storeContext);

    private FulfilmentProvidersApiController FulfilmentController(FulfilmentProviderManager manager) => new(
        manager,
        Mock.Of<IFulfilmentService>(),
        Mock.Of<IFulfilmentSyncService>(),
        _storeContext);

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class FallbackScopeFactory(IServiceScopeFactory inner, ServiceProvider extras) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new FallbackScope(inner.CreateScope(), extras);
    }

    private sealed class FallbackScope(IServiceScope inner, IServiceProvider extras) : IServiceScope, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) => inner.ServiceProvider.GetService(serviceType) ?? extras.GetService(serviceType);

        public void Dispose() => inner.Dispose();
    }
}
