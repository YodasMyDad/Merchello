using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Services;
using Xunit;
using Constants = Merchello.Core.Constants;

namespace Merchello.Tests.Mcp;

/// <summary>An MCP user of one store cannot read or use the settings every store shares.</summary>
[Collection("Integration Tests")]
public class McpStoreProviderSettingsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpStoreProviderSettingsTests(ServiceTestFixture fixture)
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
        StoreProviderHarness.AddressLookup
    ];

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task PaymentTestTools_AreForbidden_WhenAStoreUserWouldUseTheGlobalCredentials(
        bool usesGlobalCredentials,
        bool isAdministrator,
        bool isForbidden)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var groupKey = Guid.NewGuid();
        var stores = new Mock<IMerchelloMultiStoreService>();
        stores.Setup(m => m.GetAllStoresAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new MerchelloStore { StoreKey = "default", IsDefault = true, AllowedUserGroupKeys = [Guid.NewGuid()] },
            new MerchelloStore { Id = store.Id, StoreKey = store.StoreKey, AllowedUserGroupKeys = [groupKey] }
        ]);
        var user = CreateUser(isAdministrator, groupKey);
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetAsync(user.Key)).ReturnsAsync(user);

        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        var setting = new PaymentProviderSetting
        {
            ProviderKey = "stripe",
            StoreId = store.Id,
            IsEnabled = true,
            IsTestMode = true,
            UsesGlobalConfiguration = usesGlobalCredentials
        };
        var providers = new Mock<IPaymentProviderManager>();
        providers.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(gateway.Object, setting));

        var storeContext = _fixture.GetService<IStoreContext>();
        var settings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var evaluator = CreatePermissionEvaluator();
        (IMcpTool Tool, string Arguments)[] calls =
        [
            (new TestPaymentProviderMcpTool(providers.Object, settings, storeContext, stores.Object, users.Object, evaluator),
                """{"alias":"stripe"}"""),
            (new SimulatePaymentWebhookMcpTool(providers.Object, settings, storeContext, stores.Object, users.Object, evaluator),
                """{"alias":"stripe","eventType":"payment.completed"}""")
        ];

        using var scope = harness.Enter(store);
        foreach (var (tool, arguments) in calls)
        {
            var result = await tool.ExecuteAsync(
                CreateContext(user),
                JsonDocument.Parse(arguments).RootElement);

            var response = JsonSerializer.Serialize(result.Data);
            response.ShouldNotContain("invalid_params");
            response.Contains("\"forbidden\"").ShouldBe(isForbidden, $"{tool.Name}: {response}");
            if (isForbidden)
            {
                response.ShouldContain("Global provider configuration");
            }
        }

        if (isForbidden)
        {
            gateway.Verify(
                p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task ConfiguredProviders_ShowNoGlobalValueInAStore_OnlyWhichFieldsAreFilledIn(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        var values = await harness.CreateValuesAsync("GLOBAL");
        values["environment"] = "GLOBAL-environment";
        await harness.SeedRowAsync(null, values);

        using (harness.Enter(store))
        {
            await AssertHidesGlobalValuesAsync(harness, secretKey);
        }

        var storeRowId = await harness.SeedRowAsync(store.Id, values: null);
        using (harness.Enter(store))
        {
            await AssertHidesGlobalValuesAsync(harness, secretKey);

            var ownValues = await harness.CreateValuesAsync("UK");
            ownValues["environment"] = "UK-environment";
            var ownSettings = harness.Protect(ownValues);
            await harness.ChangeRowAsync(storeRowId, r => r.SettingsJson = ownSettings);
            var own = await InspectAsync(harness);
            own.ShouldContain("UK-environment");
            own.ShouldNotContain($"UK-{secretKey}");
            own.ShouldNotContain("GLOBAL-");
        }

        (await InspectAsync(harness)).ShouldContain("GLOBAL-environment", Case.Sensitive, "the default store owns the global settings");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task ViewOfAllStores_ShowsNoGlobalValueToAUserOfSomeStores(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        var secretKey = await harness.GetSecretKeyAsync();
        var values = await harness.CreateValuesAsync("GLOBAL");
        values["environment"] = "GLOBAL-environment";
        await harness.SeedRowAsync(null, values);
        var storeContext = _fixture.GetService<IStoreContext>();

        using (storeContext.BeginAllStoresScope())
        {
            (await InspectAsync(harness)).ShouldContain("GLOBAL-environment");

            storeContext.SetAllowedStores([store.Id]);
            await AssertHidesGlobalValuesAsync(harness, secretKey);
            (await harness.GetDtoAsync()).GetRawText().ShouldNotContain("GLOBAL-");
        }
    }

    // The handoff saves a store's own set too. It must not disconnect a working store or mix two sets.
    [Theory]
    [InlineData(StoreProviderHarness.Payment, null, true)]
    [InlineData(StoreProviderHarness.Payment, null, false)]
    [InlineData(StoreProviderHarness.Shipping, null, true)]
    [InlineData(StoreProviderHarness.Shipping, null, false)]
    [InlineData(StoreProviderHarness.Tax, "avalara", true)]
    [InlineData(StoreProviderHarness.Tax, "avalara", false)]
    public async Task HandoffInAStore_WithOnlyTheSecrets_IsRefused_AndACompleteSetIsTheStoresOwn(string kind, string? alias, bool hasRow)
    {
        var harness = new StoreProviderHarness(_fixture, kind, alias);
        var store = await harness.CreateStoreAsync("uk");
        var fields = await harness.GetFieldsAsync();
        var secretKey = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isTestMode: true);
        if (hasRow)
        {
            await harness.SeedRowAsync(store.Id, values: null, isTestMode: true);
        }

        var complete = await harness.CreateValuesAsync("UK");
        var secretsOnly = complete
            .Where(kvp => fields.Single(f => f.Key == kvp.Key).IsSensitive)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        secretsOnly.Count.ShouldBeLessThan(complete.Count);

        using var scope = harness.Enter(store);
        var refused = await HandOffAsync(secretsOnly);
        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldContain(m => m.Message!.Contains("never a mix of both"));
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"GLOBAL-{secretKey}");
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeTrue();

        (await HandOffAsync(complete)).Success.ShouldBeTrue();
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
        (await harness.ReadStoredSettingsAsync(store.Id))!.ShouldNotContain("GLOBAL-", Case.Sensitive);

        Task<CrudResult<object>> HandOffAsync(Dictionary<string, string> entered) => harness.UseServicesAsync(services =>
            new ProviderHandoffProposalHandler(new McpProviderInspectorService(services), services).CompleteHandoffAsync(
                new McpActionProposal
                {
                    PayloadJson = JsonSerializer.Serialize(new { category = kind, alias = harness.Alias, configuration = new { } })
                },
                entered,
                enableAfterSave: true,
                isTestModeOverride: null,
                new McpProposalExecuteContext
                {
                    UserKey = Guid.NewGuid(),
                    UserName = "editor",
                    CurrentUser = Mock.Of<IUser>(),
                    BaseUrl = "https://shop.example"
                }));
    }

    // All seven kinds of provider with store settings: these six, and reviews, which cannot be handed over.
    [Theory]
    [InlineData(StoreProviderHarness.Payment, "braintree", "merchantAccountId", true)]
    [InlineData(StoreProviderHarness.Payment, "braintree", "merchantAccountId", false)]
    [InlineData(StoreProviderHarness.Shipping, null, "environment", true)]
    [InlineData(StoreProviderHarness.Shipping, null, "environment", false)]
    [InlineData(StoreProviderHarness.Fulfilment, null, null, true)]
    [InlineData(StoreProviderHarness.Fulfilment, null, null, false)]
    [InlineData(StoreProviderHarness.Tax, "avalara", "companyCode", true)]
    [InlineData(StoreProviderHarness.Tax, "avalara", "companyCode", false)]
    [InlineData(StoreProviderHarness.AddressLookup, null, "allowedCountries", true)]
    [InlineData(StoreProviderHarness.AddressLookup, null, "allowedCountries", false)]
    public async Task HandoffInAStoreWithTheGlobalSettings_SaysWhatTheStoreLoses_AndShowsNoGlobalValue(
        string kind,
        string? alias,
        string? optionalKey,
        bool hasRow)
    {
        var harness = new StoreProviderHarness(_fixture, kind, alias);
        var store = await harness.CreateStoreAsync("uk");
        var fields = await harness.GetFieldsAsync();
        var secretKey = await harness.GetSecretKeyAsync();
        var global = await harness.CreateValuesAsync("GLOBAL");
        optionalKey ??= fields.First(f => !f.IsRequired && !f.IsSensitive && !global.ContainsKey(f.Key)).Key;
        fields.ShouldContain(f => f.Key == optionalKey && !f.IsSensitive);
        global[optionalKey] = $"GLOBAL-{optionalKey}";
        var globalRowId = await harness.SeedRowAsync(null, global);
        var globalText = harness.Protect(global);
        if (hasRow)
        {
            await harness.SeedRowAsync(store.Id, values: null);
        }

        using var scope = harness.Enter(store);
        var (staged, changes) = await StageAsync(harness, new { category = kind, alias = harness.Alias });

        // The answer to the assistant and the window have the names of the global settings, and no value
        JsonSerializer.Serialize(new { staged, changes }).ShouldNotContain("GLOBAL-");
        staged.Preview.Warnings[0].ShouldBe("This store uses the global settings of this provider now. After you save, it uses only its own settings. The two are never mixed.");
        var switched = changes.Single(c => c.Field == "SettingsInUse");
        foreach (var key in global.Keys)
        {
            switched.OldValue!.ShouldContain(key);
        }

        switched.NewValue.ShouldBe("only this store's own settings");
        switched.Note!.ShouldContain($"this store gets none: {optionalKey}.");

        // The window asks for everything that a complete set needs
        var asked = JsonSerializer.SerializeToElement(staged.Preview.Metadata!["sensitiveFields"]).EnumerateArray()
            .Select(f => f.GetProperty("key").GetString()!)
            .ToList();
        var own = await harness.CreateValuesAsync("UK");
        own.Keys.ShouldBeSubsetOf(asked);
        (await CompleteAsync(harness, staged, [])).Success.ShouldBeFalse();
        (await CompleteAsync(harness, staged, own)).Success.ShouldBeTrue();

        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeFalse();
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
        var saved = (await harness.ReadStoredSettingsAsync(store.Id))!;
        saved.ShouldNotContain("GLOBAL-", Case.Sensitive);
        saved.ShouldNotContain(optionalKey, Case.Sensitive);
        await using var db = _fixture.CreateDbContext();
        (await db.ProviderConfigurations.FindAsync(globalRowId))!.SettingsJson.ShouldBe(globalText);

        // From now on it is the store's own set: only what is sent changes, and what the store has is shown
        var (again, ownChanges) = await StageAsync(harness, new
        {
            category = kind,
            alias = harness.Alias,
            configuration = new Dictionary<string, string> { [optionalKey] = "UK2" }
        });
        again.Preview.Warnings[0].ShouldContain("keeps using them");
        ownChanges.Single().Field.ShouldBe(optionalKey);
        (await CompleteAsync(harness, again, [])).Success.ShouldBeTrue();
        (await harness.GetInstanceValueAsync(secretKey)).ShouldBe($"UK-{secretKey}");
        (await harness.GetInstanceValueAsync(optionalKey)).ShouldBe("UK2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandoffOfAnExchangeRateProviderInAStore_SaysWhichSettingsItUses(bool hasRow)
    {
        const string globalAddress = "https://rates.global.example";
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.ExchangeRate);
        var store = await harness.CreateStoreAsync("uk");
        var addressKey = (await harness.GetFieldsAsync()).Single().Key;
        await harness.SeedRowAsync(null, new Dictionary<string, string> { [addressKey] = globalAddress }, isEnabled: false);
        if (hasRow)
        {
            var row = await harness.SeedRowAsync(store.Id, values: null, isEnabled: false);
            await harness.ChangeRowAsync(row, r => r.SettingsJson = harness.Protector.Protect("""{"$use":"global"}"""));
        }

        using var scope = harness.Enter(store);

        // Nothing sent: the store keeps the global settings, and its row says so
        var (keeps, changes) = await StageAsync(harness, new { category = "exchange-rate", alias = harness.Alias, enableAfterSave = true });
        keeps.Preview.Warnings[0].ShouldBe("This store uses the global settings of this provider, and keeps using them.");
        changes.ShouldNotContain(c => c.Field == "SettingsInUse");
        (await CompleteAsync(harness, keeps, [])).Success.ShouldBeTrue();
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeTrue();
        (await harness.ReadStoredTextAsync(store.Id))!.ShouldContain("\"global\"");
        (await harness.IsOnAsync()).ShouldBeTrue();

        // An empty address is a choice of the store's own: the public service
        var (own, ownChanges) = await StageAsync(harness, new
        {
            category = "exchange-rate",
            alias = harness.Alias,
            configuration = new Dictionary<string, string> { [addressKey] = "" }
        });
        JsonSerializer.Serialize(new { own, ownChanges }).ShouldNotContain(globalAddress);
        ownChanges.Single().Note!.ShouldContain($"this store gets none: {addressKey}.");
        (await CompleteAsync(harness, own, [])).Success.ShouldBeTrue();
        (await harness.GetRowAsync())!.UsesGlobalConfiguration.ShouldBeFalse();
        (await harness.ReadStoredTextAsync(store.Id)).ShouldBe("""{"baseUrl":""}""");
    }

    /// <summary>A name does not make a store leave the global settings, and the global test mode cannot be changed there.</summary>
    [Fact]
    public async Task HandoffOfAPaymentProviderWithoutCredentials_KeepsTheGlobalSettings()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment, "manual");
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, new Dictionary<string, string>(), isTestMode: true);
        using var scope = harness.Enter(store);

        var (staged, changes) = await StageAsync(harness, new { category = "payment", alias = "manual", displayName = "Bank transfer" });
        changes.Single().Field.ShouldBe("DisplayName");
        (await CompleteAsync(harness, staged, [], isTestMode: false)).Messages.ShouldContain(m => m.Message!.Contains("Test mode belongs to the credentials"));
        (await CompleteAsync(harness, staged, [], isTestMode: true)).Success.ShouldBeTrue();

        var row = (await harness.GetRowAsync())!;
        row.DisplayName.ShouldBe("Bank transfer");
        row.StoreId.ShouldBe(store.Id);
        (await harness.ReadStoredTextAsync(store.Id))!.ShouldContain("\"global\"");
    }

    /// <summary>In test mode shoppers see the same payment methods, but no real card is charged. That has to be said in words.</summary>
    [Theory]
    [InlineData("braintree", "global", false, true, true)]
    [InlineData("braintree", "own", false, true, true)]
    [InlineData("braintree", "default store", false, true, true)]
    [InlineData("braintree", "global", true, true, false)]
    [InlineData("braintree", "own", true, true, false)]
    [InlineData("braintree", "global", false, false, false)]
    [InlineData("braintree", "none", false, true, false)]
    [InlineData("braintree", "unreadable", false, true, false)]
    [InlineData("manual", "default store", false, true, false)]
    public async Task HandoffThatPutsLivePaymentsInTestMode_SaysThatRealPaymentsStop(
        string alias,
        string inUse,
        bool isTestMode,
        bool isEnabled,
        bool isTold)
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment, alias);
        var store = await harness.CreateStoreAsync("uk");
        var values = alias == "manual" ? [] : await harness.CreateValuesAsync("GLOBAL");
        if (inUse != "none")
        {
            await harness.SeedRowAsync(null, values, isEnabled, isTestMode);
        }

        if (inUse is "own" or "unreadable")
        {
            var row = await harness.SeedRowAsync(store.Id, await harness.CreateValuesAsync("UK"), isEnabled, isTestMode);
            if (inUse == "unreadable")
            {
                await harness.ChangeRowAsync(row, r => r.SettingsJson = "not JSON");
            }
        }

        using var scope = inUse == "default store" ? null : harness.Enter(store);
        var (staged, changes) = await StageAsync(harness, new { category = "payment", alias, isTestMode = true });

        // The assistant and the list of changes get the note, the window gets the fact and follows its own switch
        var note = changes.SingleOrDefault(c => c.Field == "IsTestMode")?.Note ?? string.Empty;
        note.Contains("takes real payments with this provider now").ShouldBe(isTold);
        staged.Preview.Metadata!["takesRealPayments"].ShouldBe(isTold);
        JsonSerializer.Serialize(new { staged, note }).ShouldNotContain("GLOBAL-");
    }

    [Fact]
    public async Task HandoffOfALiveStore_StaysLive_WhenThePersonSwitchesToLiveMode()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment, "braintree");
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        using var scope = harness.Enter(store);

        var (staged, _) = await StageAsync(harness, new { category = "payment", alias = harness.Alias });
        (await CompleteAsync(harness, staged, await harness.CreateValuesAsync("UK"), isTestMode: false)).Success.ShouldBeTrue();

        ((PaymentProviderSetting)(await harness.GetRowAsync())!).IsTestMode.ShouldBeFalse();
    }

    [Theory]
    [InlineData(StoreProviderHarness.Shipping)]
    [InlineData(StoreProviderHarness.Fulfilment)]
    public async Task HandoffOfAProviderWithoutTestMode_SaysNothingAboutRealPayments(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        using var scope = harness.Enter(store);

        var (staged, changes) = await StageAsync(harness, new { category = kind, alias = harness.Alias });

        staged.Preview.Metadata!["takesRealPayments"].ShouldBe(false);
        JsonSerializer.Serialize(new { staged, changes }).ShouldNotContain("real payments");
    }

    [Fact]
    public async Task HandoffInAStore_OverSettingsThatCannotBeRead_SaysThatTheyAreReplaced()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var row = await harness.SeedRowAsync(store.Id, values: null);
        await harness.ChangeRowAsync(row, r => r.SettingsJson = "not JSON");
        using var scope = harness.Enter(store);

        var (staged, changes) = await StageAsync(harness, new { category = "payment", alias = harness.Alias });

        staged.Preview.Warnings[0].ShouldContain("cannot be read");
        changes.Single(c => c.Field == "SettingsInUse").OldValue.ShouldBe("this store's own settings (they cannot be read)");
        (await CompleteAsync(harness, staged, await harness.CreateValuesAsync("UK"))).Success.ShouldBeTrue();
        (await harness.ReadStoredSettingsAsync(store.Id))!.ShouldNotContain("GLOBAL-", Case.Sensitive);
    }

    [Fact]
    public async Task HandoffOfTheGlobalSettings_SaysThatOtherStoresUseThem()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        (await StageAsync(harness, Arguments())).Staged.Preview.Warnings.ShouldNotContain(w => w.Contains("Every store"));
        await harness.CreateStoreAsync("uk");
        (await StageAsync(harness, Arguments())).Staged.Preview.Warnings[0].ShouldContain("Every store without its own settings uses them too.");

        object Arguments() => new { category = "payment", alias = harness.Alias };
    }

    [Fact]
    public async Task AReviewProvider_CannotBeHandedOver()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Review);
        foreach (var category in new[] { "review", "reviews" })
        {
            var refused = await harness.UseServicesAsync(services => CreateHandler(services).StageAsync(
                CreateStageContext(),
                JsonSerializer.SerializeToElement(new { category, alias = harness.Alias })));
            refused.Success.ShouldBeFalse();
            refused.Messages.Single().Message!.ShouldContain("category must be one of");
        }
    }

    [Fact]
    public async Task SearchProviders_ShowNoValueInAStore()
    {
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment);
        var store = await harness.CreateStoreAsync("uk");
        var search = new Mock<ISearchProviderManager>();
        search.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new SearchProviderInfoDto
            {
                Key = "made-up",
                DisplayName = "Made up",
                IsActive = true,
                Configuration = new Dictionary<string, string?> { ["endpoint"] = "GLOBAL-endpoint", ["indexName"] = "" }
            }
        ]);
        await using var services = new ServiceCollection()
            .AddSingleton(search.Object)
            .AddSingleton(_fixture.GetService<IStoreContext>())
            .BuildServiceProvider();
        var inspector = new McpProviderInspectorService(services);

        using (harness.Enter(store))
        {
            var shown = JsonSerializer.Serialize(await inspector.ListConfiguredProvidersAsync("search"));
            shown.ShouldNotContain("GLOBAL-");
            shown.ShouldContain("\"globalSettingKeys\":[\"endpoint\"]");
        }

        JsonSerializer.Serialize(await inspector.ListConfiguredProvidersAsync("search")).ShouldContain("GLOBAL-endpoint");
    }

    private Task<(McpStagedProposalData Staged, List<McpProposalChangeItem> Changes)> StageAsync(StoreProviderHarness harness, object arguments) =>
        harness.UseServicesAsync(
            async services =>
            {
                var handler = CreateHandler(services);
                var result = await handler.StageAsync(CreateStageContext(), JsonSerializer.SerializeToElement(arguments));
                result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
                using var payload = JsonDocument.Parse(result.ResultObject!.PayloadJson);
                var state = await handler.ReadCurrentStateAsync(payload.RootElement);
                return (result.ResultObject, McpProposalChangeListBuilder.Build(
                    JsonObject.Create(payload.RootElement)!,
                    state.ShouldNotBeNull(),
                    new Dictionary<string, string>()));
            },
            services => services.AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>()));

    private static Task<CrudResult<object>> CompleteAsync(
        StoreProviderHarness harness,
        McpStagedProposalData staged,
        Dictionary<string, string> entered,
        bool? isTestMode = null) =>
        harness.UseServicesAsync(services => CreateHandler(services).CompleteHandoffAsync(
            new McpActionProposal { PayloadJson = staged.PayloadJson },
            entered,
            enableAfterSave: null,
            isTestMode,
            new McpProposalExecuteContext
            {
                UserKey = Guid.NewGuid(),
                UserName = "editor",
                CurrentUser = Mock.Of<IUser>(),
                BaseUrl = "https://shop.example"
            }));

    private static ProviderHandoffProposalHandler CreateHandler(IServiceProvider services) =>
        new(new McpProviderInspectorService(services), services);

    private static McpProposalStageContext CreateStageContext() => new()
    {
        CredentialKind = "oauth",
        CredentialId = "made-up",
        UserKey = Guid.NewGuid(),
        UserName = "editor",
        CurrentUser = Mock.Of<IUser>(),
        BaseUrl = "https://shop.example"
    };

    private static async Task AssertHidesGlobalValuesAsync(StoreProviderHarness harness, string secretKey)
    {
        var shown = await InspectAsync(harness);
        shown.ShouldNotContain("GLOBAL-");
        shown.ShouldContain("\"usesGlobalSettings\":true");
        shown.ShouldContain($"\"{secretKey}\"");
        shown.ShouldContain("\"environment\"");
    }

    private static Task<string> InspectAsync(StoreProviderHarness harness) =>
        harness.UseServicesAsync(async services =>
            JsonSerializer.Serialize(await new McpProviderInspectorService(services).ListConfiguredProvidersAsync("all")));

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator()
    {
        var options = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        options.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        return new MerchelloPermissionEvaluator(options.Object);
    }

    private static McpToolExecutionContext CreateContext(IUser user) => new()
    {
        Auth = new AuthenticatedMcpContext
        {
            CredentialKind = "oauth",
            CredentialId = "made-up",
            CredentialPrefix = "mch_test",
            UserKey = user.Key,
            UserName = user.Username,
            GrantedScopes = new HashSet<string>([McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
            EffectiveScopes = new HashSet<string>([McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
            EffectivePermissions = new HashSet<string>([MerchelloPermissions.Providers.Manage], StringComparer.OrdinalIgnoreCase),
            AllowWriteProposals = true
        },
        BaseUrl = "https://shop.example",
        RequestId = "made-up"
    };

    private static IUser CreateUser(bool isAdministrator, Guid groupKey)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Key).Returns(groupKey);
        group.SetupGet(g => g.Alias).Returns(isAdministrator ? "admin" : "uk-staff");
        group.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>([MerchelloPermissions.Providers.Manage]));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("made-up-user");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
