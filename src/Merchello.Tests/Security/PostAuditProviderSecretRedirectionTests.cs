using Merchello.Controllers;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Testing.Host;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// SA-02: the connection-target guard must treat blank/absent targets, scheme downgrades and URL/host-like keys
/// as target changes so stored secrets are never re-attached to an attacker-chosen endpoint.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditProviderSecretRedirectionTests
{
    private const string StoredSecret = "stored-credential-S";
    private const string AttackerTarget = "https://collector.attacker.example";

    [Theory]
    [InlineData("apiBaseUrl", "", "https://collector.attacker.example", true)]
    [InlineData("apiBaseUrl", null, "https://collector.attacker.example", true)]
    [InlineData("apiBaseUrl", "https://api.vendor.example", "", true)]
    [InlineData("apiBaseUrl", "https://api.vendor.example", "http://api.vendor.example", true)]
    [InlineData("apiUrl", "https://api.vendor.example", "https://collector.attacker.example", true)]
    [InlineData("serviceHost", "sftp.vendor.example", "sftp.attacker.example", true)]
    [InlineData("tenantDomain", "tenant.vendor.example", "tenant.attacker.example", true)]
    [InlineData("apiBaseUrl", "https://api.vendor.example/v2", "https://api.vendor.example/v3", true)]
    [InlineData("apiBaseUrl", "https://api.vendor.example", "https://API.vendor.example/", false)]
    [InlineData("apiBaseUrl", "https://api.vendor.example:443/", "https://api.vendor.example", false)]
    [InlineData("shopDomain", "Store-One.MyShopify.com", "store-one.myshopify.com/", false)]
    [InlineData("apiBaseUrl", "", "  ", false)]
    [InlineData("apiBaseUrl", null, "", false)]
    [InlineData("channelId", "1", "2", false)]
    public void SA02_HasConnectionTargetChanged_DetectsBlankSchemeAndKeyNameChanges(
        string key,
        string? existingValue,
        string submittedValue,
        bool expected)
    {
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["apiKey"] = StoredSecret };
        if (existingValue != null)
        {
            existing[key] = existingValue;
        }

        var submitted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask,
            [key] = submittedValue
        };

        ProviderConfigurationField[] fields =
        [
            new() { Key = key, Label = key, FieldType = ConfigurationFieldType.Text },
            new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
        ];

        ProviderSettingsMaskingHelper.HasConnectionTargetChanged(submitted, existing, fields).ShouldBe(expected);
    }

    [Fact]
    public void SA02_HasConnectionTargetChanged_UrlTypedFieldWithUnrelatedName_IsStillATarget()
    {
        var existing = new Dictionary<string, string> { ["callbackLocation"] = "https://api.vendor.example", ["apiKey"] = StoredSecret };
        var submitted = new Dictionary<string, string> { ["callbackLocation"] = AttackerTarget, ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask };
        ProviderConfigurationField[] fields =
        [
            new() { Key = "callbackLocation", Label = "Location", FieldType = ConfigurationFieldType.Url },
            new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
        ];

        ProviderSettingsMaskingHelper.HasConnectionTargetChanged(submitted, existing, fields).ShouldBeTrue();
    }

    [Fact]
    public async Task SA02_FulfilmentController_StoreRowClonedFromGlobal_MaskedSecretWithNewTarget_IsRejected()
    {
        var storeBId = Guid.NewGuid();
        var storeContext = new StoreContext();
        storeContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "acme-3pl", DisplayName = "Acme 3PL" });
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProviderConfigurationField { Key = "apiBaseUrl", Label = "API Base URL (blank = vendor default)", FieldType = ConfigurationFieldType.Text },
            new ProviderConfigurationField { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
            new ProviderConfigurationField { Key = "channelId", Label = "Channel", FieldType = ConfigurationFieldType.Text }
        ]);

        // Toggling the inherited Global provider in store B clones the Global SettingsJson (incl. the secret,
        // with the optional base URL left blank) into a store row: the crossing guard no longer applies.
        var clonedStoreRow = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = storeBId,
            ProviderKey = "acme-3pl",
            DisplayName = "Acme 3PL",
            IsEnabled = true,
            SettingsJson = $$"""{"apiBaseUrl":"","apiKey":"{{StoredSecret}}","channelId":"1"}"""
        };
        var registered = new RegisteredFulfilmentProvider(provider.Object, clonedStoreRow);

        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetConfiguredProviderAsync(clonedStoreRow.Id, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        manager.Setup(m => m.GetProviderAsync("acme-3pl", false, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        var saved = new List<FulfilmentProviderConfiguration>();
        manager.Setup(m => m.SaveConfigurationAsync(It.IsAny<FulfilmentProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<FulfilmentProviderConfiguration, CancellationToken>((configuration, _) => saved.Add(configuration))
            .ReturnsAsync((FulfilmentProviderConfiguration configuration, CancellationToken _) => configuration);

        var controller = new FulfilmentProvidersApiController(
            manager.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>(),
            storeContext);

        var result = await controller.UpdateProviderConfiguration(
            clonedStoreRow.Id,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiBaseUrl"] = AttackerTarget,
                    ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask,
                    ["channelId"] = "1"
                }
            });

        result.ShouldBeOfType<BadRequestObjectResult>();
        saved.ShouldBeEmpty();
    }

    [Fact]
    public async Task SA02_SearchProviderManager_MaskedSecretWithChangedTarget_IsRejectedAndNeverCarriedOver()
    {
        var originalAssemblies = AssemblyManager.Assemblies.ToArray();
        try
        {
            AssemblyManager.SetAssemblies(
                originalAssemblies
                    .Concat([typeof(PostAuditHostedSearchProvider).Assembly])
                    .Where(a => a != null)
                    .Distinct()
                    .ToArray());

            using var host = new InMemoryMerchelloTestHost();
            var services = new ServiceCollection();
            services.AddSingleton(host.ScopeProvider);
            using var serviceProvider = services.BuildServiceProvider();
            var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();

            using var manager = new SearchProviderManager(
                new ExtensionManager(scopeFactory),
                scopeFactory,
                host.ScopeProvider,
                NullLogger<SearchProviderManager>.Instance,
                cacheService: Mock.Of<ICacheService>());

            (await manager.SaveProviderSettingsAsync(
                PostAuditHostedSearchProvider.ProviderKey,
                new Dictionary<string, string?> { ["endpoint"] = "https://search.vendor.example", ["apiKey"] = StoredSecret }))
                .ShouldBeTrue();

            // Masked secret + changed endpoint: refused, nothing persisted
            (await manager.SaveProviderSettingsAsync(
                PostAuditHostedSearchProvider.ProviderKey,
                new Dictionary<string, string?> { ["endpoint"] = AttackerTarget, ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask }))
                .ShouldBeFalse();

            var afterRejected = await GetStoredConfigurationAsync(manager);
            afterRejected["endpoint"].ShouldBe("https://search.vendor.example");
            afterRejected["apiKey"].ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);

            // The backoffice endpoint reports the refusal as 400 (not 404 "not found")
            var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>();
            permissionEvaluator.Setup(p => p.IsAdministrator(It.IsAny<IUser?>())).Returns(true);
            var securityAccessor = new Mock<IBackOfficeSecurityAccessor>();
            securityAccessor.SetupGet(a => a.BackOfficeSecurity)
                .Returns(Mock.Of<IBackOfficeSecurity>(s => s.CurrentUser == Mock.Of<IUser>()));
            var controller = new SearchProvidersApiController(
                manager,
                Mock.Of<IProductSearchService>(),
                permissionEvaluator.Object,
                securityAccessor.Object);

            var controllerResult = await controller.SaveSearchProviderSettings(
                PostAuditHostedSearchProvider.ProviderKey,
                new SaveSearchProviderSettingsDto
                {
                    Configuration = new Dictionary<string, string?> { ["endpoint"] = AttackerTarget, ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask }
                });
            controllerResult.ShouldBeOfType<BadRequestObjectResult>();
            (await GetStoredConfigurationAsync(manager))["endpoint"].ShouldBe("https://search.vendor.example");

            // Unchanged endpoint (case / trailing-slash noise) + masked secret: the stored secret is kept
            (await manager.SaveProviderSettingsAsync(
                PostAuditHostedSearchProvider.ProviderKey,
                new Dictionary<string, string?> { ["endpoint"] = "https://SEARCH.vendor.example/", ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask }))
                .ShouldBeTrue();
            (await GetStoredConfigurationAsync(manager))["apiKey"].ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);

            // Changed endpoint + blank secret (how the backoffice submits an unchanged secret): refused, so the stored
            // secret is neither carried to the new endpoint nor silently dropped
            (await manager.SaveProviderSettingsAsync(
                PostAuditHostedSearchProvider.ProviderKey,
                new Dictionary<string, string?> { ["endpoint"] = "https://eu.search.vendor.example", ["apiKey"] = "" }))
                .ShouldBeFalse();
            var afterBlank = await GetStoredConfigurationAsync(manager);
            afterBlank["endpoint"].ShouldBe("https://SEARCH.vendor.example/");
            afterBlank["apiKey"].ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);

            // Changed endpoint + re-entered secret: saved with the new secret
            (await manager.SaveProviderSettingsAsync(
                PostAuditHostedSearchProvider.ProviderKey,
                new Dictionary<string, string?> { ["endpoint"] = "https://eu.search.vendor.example", ["apiKey"] = "eu-credential" }))
                .ShouldBeTrue();
            (await GetStoredConfigurationAsync(manager))["endpoint"].ShouldBe("https://eu.search.vendor.example");
        }
        finally
        {
            AssemblyManager.SetAssemblies(originalAssemblies);
        }
    }

    private static async Task<Dictionary<string, string?>> GetStoredConfigurationAsync(SearchProviderManager manager)
    {
        var providers = await manager.GetProvidersAsync();
        return providers.Single(p => p.Key == PostAuditHostedSearchProvider.ProviderKey).Configuration
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
    }
}
