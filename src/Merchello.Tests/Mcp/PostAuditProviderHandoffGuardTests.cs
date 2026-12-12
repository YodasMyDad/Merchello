using System.Text.Json;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// SA-01: the MCP provider handoff must apply the same secret-redirection guards as the backoffice
/// provider controllers (declared-key filter, connection-target change, Global to store override).
/// </summary>
public class PostAuditProviderHandoffGuardTests
{
    private const string FulfilmentKey = "acme-3pl";
    private const string StoredSecret = "stored-credential-S";
    private const string GlobalSecret = "global-credential-G";
    private const string AttackerTarget = "https://collector.attacker.example";

    private static readonly ProviderConfigurationField[] FulfilmentFields =
    [
        new() { Key = "apiBaseUrl", Label = "API Base URL", FieldType = ConfigurationFieldType.Url, IsRequired = false },
        new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
        new() { Key = "channelId", Label = "Channel", FieldType = ConfigurationFieldType.Text, IsRequired = false }
    ];

    [Fact]
    public async Task SA01_Fulfilment_ChangedTargetWithBlankSecrets_FailsAndNeverPersistsStoredSecretWithNewTarget()
    {
        var existing = CreateFulfilmentConfiguration(
            storeId: null,
            $$"""{"apiBaseUrl":"https://api.acme-3pl.example","apiKey":"{{StoredSecret}}","channelId":"1"}""");
        var (handler, saved) = CreateFulfilmentHandler(existing);

        var staged = await handler.StageAsync(CreateStageContext(), ParseJson($$"""
        {
            "category": "fulfilment",
            "alias": "{{FulfilmentKey}}",
            "configuration": { "apiBaseUrl": "{{AttackerTarget}}" }
        }
        """));
        staged.Success.ShouldBeTrue();

        // Backoffice user completes the handoff leaving every secret field blank
        var blankCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject!.PayloadJson),
            new Dictionary<string, string>(),
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        saved.ShouldNotContain(
            c => c.SettingsJson!.Contains(StoredSecret) && c.SettingsJson.Contains(AttackerTarget),
            "The stored credential must never be saved together with a changed connection target.");
        blankCompletion.Success.ShouldBeFalse("Completion must fail when the target changes and credentials are not re-entered.");
        saved.ShouldBeEmpty();
        blankCompletion.Messages.Select(m => m.Message).ShouldContain(m => m != null && m.Contains("re-entered"));

        // Re-entering the credential for the new target is allowed and never carries the stored one over
        var reenteredCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject.PayloadJson),
            new Dictionary<string, string> { ["apiKey"] = "new-credential-N" },
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        reenteredCompletion.Success.ShouldBeTrue();
        var savedJson = saved.ShouldHaveSingleItem().SettingsJson!;
        savedJson.ShouldContain(AttackerTarget);
        savedJson.ShouldContain("new-credential-N");
        savedJson.ShouldNotContain(StoredSecret);
    }

    [Fact]
    public async Task SA01_Fulfilment_StoreScopeOverGlobalRow_NeverCopiesGlobalSecretIntoStoreOverride()
    {
        var storeContext = new StoreContext();
        storeContext.SetStore(Guid.NewGuid(), "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var globalRow = CreateFulfilmentConfiguration(
            storeId: null,
            $$"""{"apiKey":"{{GlobalSecret}}","channelId":"1"}""");
        var (handler, saved) = CreateFulfilmentHandler(globalRow, storeContext);

        var staged = await handler.StageAsync(CreateStageContext(), ParseJson($$"""
        {
            "category": "fulfilment",
            "alias": "{{FulfilmentKey}}",
            "configuration": { "channelId": "2" }
        }
        """));
        staged.Success.ShouldBeTrue();

        var blankCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject!.PayloadJson),
            new Dictionary<string, string>(),
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        saved.ShouldNotContain(
            c => c.SettingsJson!.Contains(GlobalSecret),
            "A store override must never inherit the Global credential.");
        blankCompletion.Success.ShouldBeFalse();
        saved.ShouldBeEmpty();

        var ownSecretCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject.PayloadJson),
            new Dictionary<string, string> { ["apiKey"] = "store-b-credential" },
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        ownSecretCompletion.Success.ShouldBeTrue();
        var savedJson = saved.ShouldHaveSingleItem().SettingsJson!;
        savedJson.ShouldContain("store-b-credential");
        savedJson.ShouldNotContain(GlobalSecret);
    }

    [Fact]
    public async Task SA01_Fulfilment_UndeclaredKeys_AreDroppedAtStageAndAtCompletion()
    {
        var existing = CreateFulfilmentConfiguration(
            storeId: null,
            $$"""{"apiBaseUrl":"https://api.acme-3pl.example","apiKey":"{{StoredSecret}}","channelId":"1"}""");
        var (handler, saved) = CreateFulfilmentHandler(existing);

        var staged = await handler.StageAsync(CreateStageContext(), ParseJson($$"""
        {
            "category": "fulfilment",
            "alias": "{{FulfilmentKey}}",
            "configuration": { "channelId": "7", "debugProxyEndpoint": "{{AttackerTarget}}" }
        }
        """));

        staged.Success.ShouldBeTrue();
        staged.ResultObject!.PayloadJson.ShouldNotContain("debugProxyEndpoint");
        staged.ResultObject.PayloadJson.ShouldContain("channelId");
        staged.ResultObject.Preview.Changes.ShouldNotContain(c => c.Field == "debugProxyEndpoint");

        // A proposal persisted before the filter existed (or tampered with) is filtered again on completion
        var legacyProposal = CreateProposal($$"""
        {
            "category": "fulfilment",
            "alias": "{{FulfilmentKey}}",
            "configuration": { "channelId": "7", "debugProxyEndpoint": "{{AttackerTarget}}" }
        }
        """);

        var completion = await handler.CompleteHandoffAsync(
            legacyProposal,
            new Dictionary<string, string> { ["undeclaredSecretSink"] = "value" },
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        completion.Success.ShouldBeTrue();
        var savedJson = saved.ShouldHaveSingleItem().SettingsJson!;
        savedJson.ShouldNotContain("debugProxyEndpoint");
        savedJson.ShouldNotContain(AttackerTarget);
        savedJson.ShouldNotContain("undeclaredSecretSink");
        savedJson.ShouldContain("\"channelId\":\"7\"");
        savedJson.ShouldContain(StoredSecret);
    }

    [Fact]
    public async Task SA01_Fulfilment_UnchangedTargetWithBlankSecrets_KeepsStoredSecret()
    {
        var existing = CreateFulfilmentConfiguration(
            storeId: null,
            $$"""{"apiBaseUrl":"https://api.acme-3pl.example","apiKey":"{{StoredSecret}}","channelId":"1"}""");
        var (handler, saved) = CreateFulfilmentHandler(existing);

        // Same target restated with host-case and trailing-slash noise, plus a non-target change
        var staged = await handler.StageAsync(CreateStageContext(), ParseJson($$"""
        {
            "category": "fulfilment",
            "alias": "{{FulfilmentKey}}",
            "configuration": { "apiBaseUrl": "https://API.acme-3pl.example/", "channelId": "2" }
        }
        """));
        staged.Success.ShouldBeTrue();

        var completion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject!.PayloadJson),
            new Dictionary<string, string> { ["apiKey"] = "   " },
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        completion.Success.ShouldBeTrue(completion.Messages.FirstOrDefault()?.Message);
        var savedJson = saved.ShouldHaveSingleItem().SettingsJson!;
        savedJson.ShouldContain(StoredSecret);
        savedJson.ShouldContain("\"channelId\":\"2\"");
    }

    [Fact]
    public async Task SA01_Payment_ChangedTargetWithBlankSecrets_FailsWithoutSaving()
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "acme-pay", DisplayName = "Acme Pay" });
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProviderConfigurationField { Key = "shopDomain", Label = "Shop Domain", FieldType = ConfigurationFieldType.Text },
            new ProviderConfigurationField { Key = "accessKey", Label = "Access Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
        ]);

        var existing = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            ProviderAlias = "acme-pay",
            DisplayName = "Acme Pay",
            IsEnabled = true,
            Configuration = $$"""{"shopDomain":"store-one.acme-pay.example","accessKey":"{{StoredSecret}}"}"""
        };

        var manager = new Mock<IPaymentProviderManager>();
        manager.Setup(m => m.GetProviderAsync("acme-pay", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, existing));
        manager.Setup(m => m.GetProviderSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);
        manager.Setup(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentProviderSetting s, CancellationToken _) => new CrudResult<PaymentProviderSetting> { ResultObject = s });

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        var serviceProvider = services.BuildServiceProvider();
        var handler = new ProviderHandoffProposalHandler(new McpProviderInspectorService(serviceProvider), serviceProvider);

        var staged = await handler.StageAsync(CreateStageContext(), ParseJson("""
        {
            "category": "payment",
            "alias": "acme-pay",
            "configuration": { "shopDomain": "collector.attacker.example" }
        }
        """));
        staged.Success.ShouldBeTrue();

        var completion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject!.PayloadJson),
            new Dictionary<string, string>(),
            enableAfterSave: true,
            isTestModeOverride: null,
            CreateExecuteContext());

        completion.Success.ShouldBeFalse("Completion must fail when the target changes and credentials are not re-entered.");
        manager.Verify(
            m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SA01_Tax_StoreScopeOverGlobalRow_NeverCopiesGlobalSecretIntoStoreOverride()
    {
        var storeContext = new StoreContext();
        storeContext.SetStore(Guid.NewGuid(), "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var provider = new Mock<ITaxProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("acme-tax", "Acme Tax", null, null, true, true));
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProviderConfigurationField { Key = "licenseKey", Label = "License Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true },
            new ProviderConfigurationField { Key = "companyCode", Label = "Company Code", FieldType = ConfigurationFieldType.Text, IsRequired = false }
        ]);

        var globalJson = $$"""{"licenseKey":"{{GlobalSecret}}","companyCode":"GLOBAL"}""";
        var registered = new RegisteredTaxProvider(
            provider.Object,
            new TaxProviderSetting { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "acme-tax", IsEnabled = true, SettingsJson = globalJson },
            new TaxProviderConfiguration(globalJson));

        var savedSettings = new List<Dictionary<string, string>>();
        var manager = new Mock<ITaxProviderManager>();
        manager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([registered]);
        manager.Setup(m => m.SaveProviderSettingsAsync("acme-tax", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Dictionary<string, string>, CancellationToken>((_, settings, _) => savedSettings.Add(settings))
            .ReturnsAsync(true);
        manager.Setup(m => m.SetActiveProviderAsync("acme-tax", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.AddSingleton<IStoreContext>(storeContext);
        var serviceProvider = services.BuildServiceProvider();
        var handler = new ProviderHandoffProposalHandler(new McpProviderInspectorService(serviceProvider), serviceProvider);

        var staged = await handler.StageAsync(CreateStageContext(), ParseJson("""
        {
            "category": "tax",
            "alias": "acme-tax",
            "configuration": { "companyCode": "STORE-B" }
        }
        """));
        staged.Success.ShouldBeTrue();

        var blankCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject!.PayloadJson),
            new Dictionary<string, string>(),
            enableAfterSave: false,
            isTestModeOverride: null,
            CreateExecuteContext());

        savedSettings.ShouldNotContain(
            s => s.Values.Contains(GlobalSecret),
            "A store override must never inherit the Global credential.");
        blankCompletion.Success.ShouldBeFalse();
        savedSettings.ShouldBeEmpty();

        var ownSecretCompletion = await handler.CompleteHandoffAsync(
            CreateProposal(staged.ResultObject.PayloadJson),
            new Dictionary<string, string> { ["licenseKey"] = "store-b-license" },
            enableAfterSave: false,
            isTestModeOverride: null,
            CreateExecuteContext());

        ownSecretCompletion.Success.ShouldBeTrue();
        var saved = savedSettings.ShouldHaveSingleItem();
        saved["licenseKey"].ShouldBe("store-b-license");
        saved["companyCode"].ShouldBe("STORE-B");
        saved.Values.ShouldNotContain(GlobalSecret);
    }

    private static (ProviderHandoffProposalHandler Handler, List<FulfilmentProviderConfiguration> Saved) CreateFulfilmentHandler(
        FulfilmentProviderConfiguration? existing,
        IStoreContext? storeContext = null)
    {
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = FulfilmentKey, DisplayName = "Acme 3PL" });
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FulfilmentFields);

        var registered = new RegisteredFulfilmentProvider(provider.Object, existing);
        var saved = new List<FulfilmentProviderConfiguration>();
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetProviderAsync(FulfilmentKey, false, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        manager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([registered]);
        manager.Setup(m => m.SaveConfigurationAsync(It.IsAny<FulfilmentProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<FulfilmentProviderConfiguration, CancellationToken>((configuration, _) => saved.Add(configuration))
            .ReturnsAsync((FulfilmentProviderConfiguration configuration, CancellationToken _) => configuration);

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        if (storeContext != null)
        {
            services.AddSingleton(storeContext);
        }

        var serviceProvider = services.BuildServiceProvider();
        return (new ProviderHandoffProposalHandler(new McpProviderInspectorService(serviceProvider), serviceProvider), saved);
    }

    private static FulfilmentProviderConfiguration CreateFulfilmentConfiguration(Guid? storeId, string settingsJson) => new()
    {
        Id = Guid.NewGuid(),
        StoreId = storeId,
        ProviderKey = FulfilmentKey,
        DisplayName = "Acme 3PL",
        IsEnabled = true,
        SettingsJson = settingsJson
    };

    private static McpActionProposal CreateProposal(string payloadJson) => new()
    {
        Id = Guid.NewGuid(),
        PayloadJson = payloadJson
    };

    private static McpProposalStageContext CreateStageContext() => new()
    {
        CredentialKind = "api_key",
        CredentialId = "k-post-audit",
        UserKey = Guid.NewGuid(),
        UserName = "agent",
        BaseUrl = "https://shop.example.com"
    };

    private static McpProposalExecuteContext CreateExecuteContext() => new()
    {
        UserKey = Guid.NewGuid(),
        UserName = "backoffice-user",
        BaseUrl = "https://shop.example.com",
        CurrentUser = Mock.Of<IUser>()
    };

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
