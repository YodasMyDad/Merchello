using System.Text.Json;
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
        IMcpTool[] tools =
        [
            new TestPaymentProviderMcpTool(providers.Object, settings, storeContext, stores.Object, users.Object, evaluator),
            new SimulatePaymentWebhookMcpTool(providers.Object, settings, storeContext, stores.Object, users.Object, evaluator)
        ];

        using var scope = harness.Enter(store);
        foreach (var tool in tools)
        {
            var result = await tool.ExecuteAsync(
                CreateContext(user),
                JsonDocument.Parse("""{"alias":"stripe","eventType":"payment.completed"}""").RootElement);

            var response = JsonSerializer.Serialize(result.Data);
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
