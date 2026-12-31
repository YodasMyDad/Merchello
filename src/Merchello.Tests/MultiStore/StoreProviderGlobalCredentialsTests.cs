using System.Reflection;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Dtos;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks.BuiltIn;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// A store that changes a shared provider without entering its own credentials keeps using the global ones, and never
/// gets a copy of them.
/// </summary>
[Collection("Integration Tests")]
public class StoreProviderGlobalCredentialsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StoreProviderGlobalCredentialsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    public static TheoryData<string> AllKinds =>
    [
        StoreProviderHarness.Payment,
        StoreProviderHarness.Shipping,
        StoreProviderHarness.Fulfilment,
        StoreProviderHarness.Tax,
        StoreProviderHarness.AddressLookup,
        StoreProviderHarness.Review
    ];

    public static TheoryData<string> KindsWithSwitch =>
        [StoreProviderHarness.Payment, StoreProviderHarness.Shipping, StoreProviderHarness.Fulfilment];

    public static TheoryData<string> SettingsOnlyKinds =>
        [StoreProviderHarness.Tax, StoreProviderHarness.AddressLookup, StoreProviderHarness.Review];

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task ProviderSwitchedOffAndOnInAStore_KeepsTheGlobalCredentials_WithoutACopy(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));

        using (harness.Enter(store))
        {
            await harness.SwitchAsync(false);
            (await harness.IsOnAsync()).ShouldBeFalse();
            await harness.SwitchAsync(true);

            (await harness.IsOnAsync()).ShouldBeTrue();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
            var row = (await harness.GetRowAsync())!;
            row.StoreId.ShouldBe(store.Id);
            row.CredentialsStoreId.ShouldBeNull();
            row.SettingsJson.ShouldBeNull();
        }

        (await harness.ReadStoredSettingsAsync(store.Id)).ShouldBeNull();
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
    }

    [Theory]
    [MemberData(nameof(KindsWithSwitch))]
    public async Task ProviderRenamedOrReorderedInAStore_KeepsTheGlobalCredentials(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);

        using (harness.Enter(store))
        {
            await harness.ReorderAsync(globalId);
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");

            (await harness.PutAsync(displayName: "UK name")).ShouldBeOfType<OkObjectResult>();
            (await harness.GetRowAsync())!.DisplayName.ShouldBe("UK name");
            (await harness.IsOnAsync()).ShouldBeTrue();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        }

        (await harness.ReadStoredSettingsAsync(store.Id)).ShouldBeNull();
        (await harness.GetRowAsync())!.DisplayName.ShouldBe(harness.Alias);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task StoreRowSavedWithoutCredentialsByAnOlderVersion_WorksAgain_AndASwitchedOffRowStaysOff(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var damaged = await harness.CreateStoreAsync("uk");
        var switchedOff = await harness.CreateStoreAsync("fr");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(damaged.Id, values: null);
        await harness.SeedRowAsync(switchedOff.Id, values: null, isEnabled: false);

        using (harness.Enter(damaged))
        {
            (await harness.IsOnAsync()).ShouldBeTrue();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        }

        using (harness.Enter(switchedOff))
        {
            (await harness.IsOnAsync()).ShouldBeFalse();
        }
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task ChangedOrRemovedGlobalCredentials_ReachTheStoreAtOnce(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("OLD"));
        await harness.SeedRowAsync(store.Id, values: null);
        using var scope = harness.Enter(store);
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"OLD-{secretKey}");

        var changed = harness.Protect(await harness.CreateValuesAsync("NEW"));
        await harness.ChangeRowAsync(globalId, r => r.SettingsJson = changed);
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"NEW-{secretKey}");

        await harness.DeleteRowAsync(globalId);
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBeNull();
        (await harness.GetDtoAsync()).GetProperty("HasGlobalConfiguration").GetBoolean().ShouldBeFalse();
        if (harness.HasSwitchPerProvider)
        {
            (await harness.IsOnAsync()).ShouldBeFalse("an enabled provider without any credentials would fail at checkout");
        }
    }

    // One manager lives as long as the site and keeps the providers of every store.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GlobalChangeThroughTheSameManager_ReachesStoresThatAreCached(bool isSwitchedOff)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);
        await harness.SeedRowAsync(store.Id, values: null);

        await harness.UsePaymentManagerAsync(async m =>
        {
            using (harness.Enter(store))
            {
                (await m.GetProviderAsync(harness.Alias))!.Setting!.IsTestMode.ShouldBeTrue();
            }

            var isChanged = isSwitchedOff
                ? (await m.SetProviderEnabledAsync(globalId, false)).Success
                : (await m.DeleteProviderSettingAsync(globalId)).Success;
            isChanged.ShouldBeTrue();

            using (harness.Enter(store))
            {
                (await m.GetProviderAsync(harness.Alias)).ShouldBeNull();
            }

            return true;
        });
    }

    [Theory]
    [MemberData(nameof(KindsWithSwitch))]
    public async Task GlobalProviderSwitchedOff_IsOffInTheStore_UntilStaffSwitchItOnThere(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isEnabled: false);
        await harness.SeedRowAsync(store.Id, values: null);

        using (harness.Enter(store))
        {
            (await harness.IsOnAsync()).ShouldBeFalse();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}", "refunds still need the credentials");

            await harness.SwitchAsync(true);
            (await harness.IsOnAsync()).ShouldBeTrue();
            (await harness.PutAsync(displayName: "UK name")).ShouldBeOfType<OkObjectResult>();
            (await harness.IsOnAsync()).ShouldBeTrue();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        }

        (await harness.ReadStoredTextAsync(store.Id)).ShouldBe("""{"$use":"global","$on":"store"}""");
        (await harness.IsOnAsync()).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task StoreWithItsOwnCredentials_UsesOnlyThose_AndOtherStoresKeepTheGlobalOnes(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var own = await harness.CreateStoreAsync("uk");
        var shared = await harness.CreateStoreAsync("fr");
        var secretKey = await harness.GetSecretKeyAsync();
        var globalValues = await harness.CreateValuesAsync("GLOBAL");
        await harness.SeedRowAsync(null, globalValues);
        await harness.SeedRowAsync(shared.Id, values: null);

        using (harness.Enter(own))
        {
            (await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false)).ShouldBeOfType<OkObjectResult>();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
            (await harness.GetRowAsync())!.CredentialsStoreId.ShouldBe(own.Id);

            var dto = await harness.GetDtoAsync();
            dto.GetProperty("UsesGlobalConfiguration").GetBoolean().ShouldBeFalse();
            dto.GetProperty("Configuration").GetProperty(secretKey).GetString().ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);
            dto.GetRawText().ShouldNotContain("GLOBAL-");
        }

        (await harness.ReadStoredSettingsAsync(own.Id))!.ShouldNotContain("GLOBAL");
        using (harness.Enter(shared))
        {
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        }

        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task IncompleteOwnCredentials_AreNotMixedWithTheGlobalOnes(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var fields = await harness.GetFieldsAsync();
        var secretKey = await harness.GetSecretKeyAsync();
        var secret = fields.Single(f => f.Key == secretKey);
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(store.Id, values: null);
        var incomplete = await harness.CreateValuesAsync("UK");
        var onlyAnOptionalField = fields.FirstOrDefault(f => !f.IsRequired && !f.IsSensitive && f.FieldType == ConfigurationFieldType.Text);
        incomplete[secretKey] = "";
        if (onlyAnOptionalField != null)
        {
            incomplete[onlyAnOptionalField.Key] = "GB";
        }

        using (harness.Enter(store))
        {
            var refused = (await harness.PutAsync(incomplete)).ShouldBeOfType<BadRequestObjectResult>();
            refused.Value!.ToString()!.ShouldContain(secret.Label);

            // A mask that the page sends back is not a credential.
            incomplete[secretKey] = ProviderSettingsMaskingHelper.SensitiveMask;
            refused = (await harness.PutAsync(incomplete)).ShouldBeOfType<BadRequestObjectResult>();
            refused.Value!.ToString()!.ShouldContain(secret.Label);

            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}", "a refused save changes nothing");
        }

        (await harness.ReadStoredSettingsAsync(store.Id)).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task IncompleteOwnCredentialsFromAnOlderVersion_StayAlone_AndAreReported(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var fields = await harness.GetFieldsAsync();
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(store.Id, new Dictionary<string, string>
        {
            [fields.First(f => f.Key != secretKey && !IsDefault(f)).Key] = "UK-VALUE"
        });

        using var scope = harness.Enter(store);
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBeNull("the global secret must never complete a store's own set");
        var dto = await harness.GetDtoAsync();
        dto.GetProperty("UsesGlobalConfiguration").GetBoolean().ShouldBeFalse();
        dto.GetProperty("MissingConfigurationFields").EnumerateArray().Select(e => e.GetString())
            .ShouldContain(fields.Single(f => f.Key == secretKey).Label);

        static bool IsDefault(ProviderConfigurationField f) => f.DefaultValue != null && f.DefaultValue == "UK-VALUE";
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task StoreGoesBackToTheGlobalCredentials_WhenItAsksTo(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"));

        using (harness.Enter(store))
        {
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
            (await harness.PutAsync(useGlobal: true)).ShouldBeOfType<OkObjectResult>();
            (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        }

        (await harness.ReadStoredSettingsAsync(store.Id)).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task StoreCannotAskForGlobalCredentialsThatDoNotExist(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"));

        using var scope = harness.Enter(store);
        (await harness.PutAsync(useGlobal: true)).ShouldBeOfType<BadRequestObjectResult>();
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task StoreStaff_SeeWhichFieldsAreGlobal_ButNoValue_AndCannotTestWithThem(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var untouched = await harness.CreateStoreAsync("fr");
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);
        await harness.SeedRowAsync(store.Id, values: null);

        foreach (var current in new[] { store, untouched })
        {
            using var scope = harness.Enter(current);
            var dto = await harness.GetDtoAsync();
            dto.GetProperty("UsesGlobalConfiguration").GetBoolean().ShouldBeTrue();
            dto.GetProperty("HasGlobalConfiguration").GetBoolean().ShouldBeTrue();
            dto.GetProperty("Configuration").ValueKind.ShouldBe(JsonValueKind.Null);
            dto.GetProperty("GlobalConfigurationKeys").EnumerateArray().Select(e => e.GetString()).ShouldContain(secretKey);
            dto.GetRawText().ShouldNotContain("GLOBAL-");

            (await harness.TestAsStoreUserAsync()).ShouldBeOfType<ForbidResult>();
        }
    }

    [Theory]
    [MemberData(nameof(KindsWithSwitch))]
    public async Task EmptyConfiguration_FromAPageThatDidNotLoad_LeavesTheSettingsAsTheyWere(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var values = await harness.CreateValuesAsync("UK");
        await harness.SeedRowAsync(store.Id, values);
        using var scope = harness.Enter(store);

        (await harness.PutAsync([], displayName: "New name")).ShouldBeOfType<OkObjectResult>();

        foreach (var (key, value) in values)
        {
            (await harness.GetInstanceValueAsync(key)).ShouldBe(value);
        }
    }

    [Theory]
    [MemberData(nameof(SettingsOnlyKinds))]
    public async Task EmptySettings_FromAPageThatDidNotLoad_AreRefused(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var values = await harness.CreateValuesAsync("UK");
        await harness.SeedRowAsync(store.Id, values);
        using var scope = harness.Enter(store);

        (await harness.PutAsync([])).ShouldBeOfType<BadRequestObjectResult>();

        foreach (var (key, value) in values)
        {
            (await harness.GetInstanceValueAsync(key)).ShouldBe(value);
        }
    }

    [Fact]
    public async Task ExchangeRateProvider_ChosenInAStore_KeepsTheGlobalAddress_UntilTheStoreSavesItsOwn()
    {
        const string alias = "frankfurter";
        var store = await new StoreProviderHarness(_fixture, StoreProviderHarness.Tax).CreateStoreAsync("uk");
        var storeContext = _fixture.GetService<IStoreContext>();
        using var manager = new ExchangeRateProviderManager(
            _fixture.GetService<ExtensionManager>(),
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<ExchangeRateProviderManager>.Instance,
            storeContext: storeContext);
        var controller = new ExchangeRateProvidersApiController(
            manager,
            Mock.Of<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            storeContext: storeContext);
        (await manager.SaveProviderSettingsAsync(alias, new() { ["baseUrl"] = "https://rates.example.com" })).ShouldBeTrue();

        using var scope = storeContext.BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
        (await manager.SetActiveProviderAsync(alias)).ShouldBeTrue();
        var active = (await manager.GetActiveProviderAsync())!;
        active.Setting!.StoreId.ShouldBe(store.Id);
        active.Setting.UsesGlobalConfiguration.ShouldBeTrue();
        BaseUrlOf(active.Provider).ShouldStartWith("https://rates.example.com");

        (await controller.SaveProviderSettings(alias, new SaveExchangeRateProviderSettingsDto
        {
            Configuration = new() { ["baseUrl"] = "" },
            UseGlobalConfiguration = false
        })).ShouldBeOfType<OkObjectResult>();
        active = (await manager.GetActiveProviderAsync())!;
        active.Setting!.UsesGlobalConfiguration.ShouldBeFalse();
        BaseUrlOf(active.Provider).ShouldNotContain("rates.example.com");

        (await controller.SaveProviderSettings(alias, new SaveExchangeRateProviderSettingsDto { UseGlobalConfiguration = true }))
            .ShouldBeOfType<OkObjectResult>();
        BaseUrlOf((await manager.GetActiveProviderAsync())!.Provider).ShouldStartWith("https://rates.example.com");

        static string BaseUrlOf(IExchangeRateProvider provider) =>
            (string)provider.GetType().GetField("_baseUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider)!;
    }

    [Fact]
    public async Task PaymentTestMode_FollowsTheCredentials()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);
        await harness.SeedRowAsync(store.Id, values: null, isTestMode: false);

        using var scope = harness.Enter(store);
        (await IsTestModeAsync()).ShouldBeTrue("the shared credentials are test credentials");

        await harness.ChangeRowAsync(globalId, r => ((Core.Payments.Models.PaymentProviderSetting)r).IsTestMode = false);
        (await IsTestModeAsync()).ShouldBeFalse();

        (await harness.PutAsync(isTestMode: true)).ShouldBeOfType<BadRequestObjectResult>();
        (await IsTestModeAsync()).ShouldBeFalse();

        (await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false, isTestMode: true)).ShouldBeOfType<OkObjectResult>();
        (await IsTestModeAsync()).ShouldBeTrue();

        async Task<bool> IsTestModeAsync() => (await harness.GetDtoAsync()).GetProperty("IsTestMode").GetBoolean();
    }

    [Fact]
    public async Task FulfilmentOrder_StaysLinkedToTheAccountThatReceivedIt()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var storeRowId = await harness.SeedRowAsync(store.Id, values: null);
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        invoice.StoreId = store.Id;
        var order = builder.CreateOrder(invoice, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = storeRowId;
        await builder.SaveChangesAsync();

        using var scope = harness.Enter(store);
        var forOlderOrder = await harness.UseFulfilmentManagerAsync(m => m.GetConfiguredProviderAsync(globalId));
        forOlderOrder.ShouldNotBeNull("an order sent before the store had a row points at the global row");
        forOlderOrder.Configuration!.Id.ShouldBe(storeRowId);

        (await harness.UseFulfilmentManagerAsync(m => m.DeleteConfigurationAsync(storeRowId))).ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).FulfilmentProviderConfigurationId.ShouldBe(globalId);
    }

    [Fact]
    public async Task FulfilmentOrder_OfAStoreWithItsOwnAccount_IsNotSentToTheGlobalAccount()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"));

        using var scope = harness.Enter(store);
        (await harness.UseFulfilmentManagerAsync(m => m.GetConfiguredProviderAsync(globalId))).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(KindsWithSwitch))]
    public async Task ProvidersReorderedInAStore_ChangeOnlyThatStoresOrder_AndKeepFollowingTheGlobalSwitch(string kind)
    {
        var first = new StoreProviderHarness(_fixture, kind);
        var second = new StoreProviderHarness(_fixture, kind, SecondAlias(kind));
        var uk = await first.CreateStoreAsync("uk");
        var fr = await first.CreateStoreAsync("fr");
        var firstId = await first.SeedRowAsync(null, await first.CreateValuesAsync("GLOBAL"));
        var secondId = await second.SeedRowAsync(null, await second.CreateValuesAsync("GLOBAL"), isEnabled: false);
        await first.ChangeRowAsync(firstId, r => r.SortOrder = 5);
        await second.ChangeRowAsync(secondId, r => r.SortOrder = 6);
        var secret = await first.GetSecretKeyAsync();

        using (first.Enter(uk))
        {
            await first.ReorderAsync(secondId, firstId);
            await first.ReorderAsync(secondId, firstId);

            (await second.GetRowAsync())!.SortOrder.ShouldBe(0);
            (await first.GetRowAsync())!.SortOrder.ShouldBe(1);
            (await first.GetInstanceValueAsync(secret)).ShouldBe($"GLOBAL-{secret}");
            (await first.IsOnAsync()).ShouldBeTrue();
            (await second.IsOnAsync()).ShouldBeFalse("it is off for every store");
        }

        (await first.ReadStoredSettingsAsync(uk.Id)).ShouldBeNull();
        (await second.ReadStoredSettingsAsync(uk.Id)).ShouldBeNull();
        (await first.GetRowAsync())!.SortOrder.ShouldBe(5);
        (await second.GetRowAsync())!.SortOrder.ShouldBe(6);
        using (first.Enter(fr))
        {
            (await first.GetRowAsync())!.SortOrder.ShouldBe(5);
            (await first.GetRowAsync())!.StoreId.ShouldBeNull();
        }

        await second.ChangeRowAsync(secondId, r => r.IsEnabled = true);
        using (first.Enter(uk))
        {
            // Supplier Direct needs no credentials: only the store's own switch counts, and it recorded "off".
            (await second.IsOnAsync()).ShouldBe(kind != StoreProviderHarness.Fulfilment, "changing the order is not a choice to keep it off");
        }
    }

    [Fact]
    public async Task PaymentProvidersOfAnotherStore_CannotBeReordered()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var uk = await harness.CreateStoreAsync("uk");
        var fr = await harness.CreateStoreAsync("fr");
        var frenchId = await harness.SeedRowAsync(fr.Id, await harness.CreateValuesAsync("FR"));

        using var scope = harness.Enter(uk);
        (await harness.UsePaymentManagerAsync(m => m.UpdateProviderSortOrderAsync([frenchId]))).Success.ShouldBeFalse();

        await using var db = _fixture.CreateDbContext();
        (await db.ProviderConfigurations.CountAsync(c => c.StoreId == uk.Id)).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(KindsWithSwitch))]
    public async Task StoreProviderOverview_ShowsWhetherTheProviderIsReallyOnInTheStore(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(store.Id, values: null);
        (await IsShownAsOnAsync()).ShouldBeTrue();

        await harness.ChangeRowAsync(globalId, r => r.IsEnabled = false);
        (await IsShownAsOnAsync()).ShouldBeFalse();

        using (harness.Enter(store))
        {
            await harness.SwitchAsync(true);
            (await harness.IsOnAsync()).ShouldBeTrue();
        }

        (await IsShownAsOnAsync()).ShouldBeTrue();

        async Task<bool> IsShownAsOnAsync() =>
            (await UseStoreServiceAsync(harness, s => s.GetStoreProviderOverridesAsync(store.Id)))
            .Single(o => o.ProviderKey == harness.Alias)
            .EffectiveIsEnabled;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingAFulfilmentOverride_LinksItsOrdersToTheGlobalAccountThatHoldsThem(bool isSwitchedOnOnlyInTheStore)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isEnabled: !isSwitchedOnOnlyInTheStore);
        var storeRowId = await harness.SeedRowAsync(store.Id, values: isSwitchedOnOnlyInTheStore ? [] : null);
        var orderId = await CreateFulfilmentOrderAsync(store.Id, storeRowId, OrderStatus.Processing);

        (await RevertFulfilmentAsync(harness, store.Id)).Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).FulfilmentProviderConfigurationId.ShouldBe(globalId);
        (await db.ProviderConfigurations.AnyAsync(c => c.Id == storeRowId)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(OrderStatus.Processing, false)]
    [InlineData(OrderStatus.PartiallyShipped, false)]
    [InlineData(OrderStatus.OnHold, false)]
    [InlineData(OrderStatus.Completed, true)]
    [InlineData(OrderStatus.Cancelled, true)]
    public async Task RemovingAStoresOwnFulfilmentAccount_IsRefusedWhileItHoldsOpenOrders(OrderStatus status, bool isRemoved)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var storeRowId = await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"));
        var orderId = await CreateFulfilmentOrderAsync(store.Id, storeRowId, status);

        var result = await RevertFulfilmentAsync(harness, store.Id);

        result.Success.ShouldBe(isRemoved);
        await using var db = _fixture.CreateDbContext();
        (await db.ProviderConfigurations.AnyAsync(c => c.Id == storeRowId)).ShouldBe(!isRemoved);
        var linkedTo = (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).FulfilmentProviderConfigurationId;
        linkedTo.ShouldBe(isRemoved ? null : storeRowId);
        if (!isRemoved)
        {
            result.Messages.ShouldContain(m => m.Message!.Contains("open orders"));
        }
    }

    [Fact]
    public async Task TestModeHealthCheck_ReportsTheCredentialsAStoreReallyUses()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var globalId = await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);
        var storeRowId = await harness.SeedRowAsync(store.Id, values: null, isTestMode: false);

        (await ReportsTestModeAsync(store)).ShouldBeTrue("the shared credentials are test credentials");

        // The store's own flag is left over from before and has no effect.
        await harness.ChangeRowAsync(globalId, r => ((PaymentProviderSetting)r).IsTestMode = false);
        await harness.ChangeRowAsync(storeRowId, r => ((PaymentProviderSetting)r).IsTestMode = true);
        (await ReportsTestModeAsync(store)).ShouldBeFalse();
        (await ReportsTestModeAsync(null)).ShouldBeFalse();

        var ownValues = harness.Protect(await harness.CreateValuesAsync("UK"));
        await harness.ChangeRowAsync(storeRowId, r => r.SettingsJson = ownValues);
        (await ReportsTestModeAsync(store)).ShouldBeTrue();
        (await ReportsTestModeAsync(null)).ShouldBeTrue("the view of all stores includes the store's own test credentials");

        // Test credentials that are off everywhere are no risk.
        await harness.ChangeRowAsync(globalId, r => { ((PaymentProviderSetting)r).IsTestMode = true; r.IsEnabled = false; });
        await harness.ChangeRowAsync(storeRowId, r => r.SettingsJson = null);
        (await ReportsTestModeAsync(store)).ShouldBeFalse();
        (await ReportsTestModeAsync(null)).ShouldBeFalse();

        async Task<bool> ReportsTestModeAsync(MerchelloStore? viewedStore)
        {
            using var scope = viewedStore == null
                ? _fixture.GetService<IStoreContext>().BeginAllStoresScope()
                : harness.Enter(viewedStore);
            var environment = new Mock<IHostEnvironment>();
            environment.SetupGet(e => e.EnvironmentName).Returns(Environments.Production);
            return await harness.UsePaymentManagerAsync(async m =>
            {
                var arguments = new ServiceCollection()
                    .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
                    .AddSingleton(Options.Create(new MerchelloSettings()))
                    .AddSingleton(environment.Object)
                    .AddSingleton(_fixture.GetService<IStoreContext>())
                    .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
                    .AddSingleton<IPaymentProviderManager>(m)
                    .AddSingleton(harness.Protector)
                    .BuildServiceProvider();
                var check = ActivatorUtilities.CreateInstance<StoreConfigurationHealthCheck>(arguments);
                return (await check.GetDetailPageAsync(1, 20)).Items.Any(i => i.Id == "payment-providers-in-test-mode");
            });
        }
    }

    private static string SecondAlias(string kind) => kind switch
    {
        StoreProviderHarness.Payment => "stripe",
        StoreProviderHarness.Shipping => "ups",
        _ => "supplier-direct"
    };

    private async Task<Guid> CreateFulfilmentOrderAsync(Guid storeId, Guid providerRowId, OrderStatus status)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        invoice.StoreId = storeId;
        var order = builder.CreateOrder(invoice, status: status);
        order.FulfilmentProviderConfigurationId = providerRowId;
        await builder.SaveChangesAsync();
        return order.Id;
    }

    /// <summary>Removes the store's row as the Stores page does.</summary>
    private Task<CrudResult<bool>> RevertFulfilmentAsync(StoreProviderHarness harness, Guid storeId) =>
        UseStoreServiceAsync(harness, s => s.RevertProviderOverrideAsync(storeId, ProviderConfigurationTypes.Fulfilment, harness.Alias));

    private Task<T> UseStoreServiceAsync<T>(StoreProviderHarness harness, Func<MerchelloMultiStoreService, Task<T>> action) =>
        harness.UseServicesAsync(services => action(new MerchelloMultiStoreService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<MerchelloStoreFactory>(),
            _fixture.GetService<ICacheService>(),
            _fixture.GetService<IOptionsMonitor<MerchelloSettings>>(),
            NullLogger<MerchelloMultiStoreService>.Instance,
            services)));
}
