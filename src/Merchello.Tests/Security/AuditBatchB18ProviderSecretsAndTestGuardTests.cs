using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Dtos;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Dtos;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB18ProviderSecretsAndTestGuardTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB18ProviderSecretsAndTestGuardTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S13_02_TaxProvidersApiController_CrossingGlobalToStore_WithBlankSecret_ReturnsBadRequest()
    {
        var secondaryStoreId = Guid.NewGuid();
        var storeContext = new StoreContext();
        using var scope = storeContext.BeginScope(secondaryStoreId, "store-b", false);

        var providerMock = new Mock<ITaxProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new TaxProviderMetadata(
            "avalara", "Avalara", "icon-calculator", "Avalara tax", true, true));
        providerMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "accountId", Label = "Account ID", FieldType = ConfigurationFieldType.Text, IsRequired = true },
                new ProviderConfigurationField { Key = "licenseKey", Label = "License Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }
            ]);

        var configJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["accountId"] = "12345",
            ["licenseKey"] = "global-secret-license"
        });
        var globalSetting = new TaxProviderSetting
        {
            ProviderKey = "avalara",
            StoreId = null,
            SettingsJson = configJson
        };
        var registered = new RegisteredTaxProvider(
            providerMock.Object,
            globalSetting,
            new TaxProviderConfiguration(configJson));

        var managerMock = new Mock<ITaxProviderManager>();
        managerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registered]);

        var controller = new TaxProvidersApiController(managerMock.Object, storeContext);

        var dtos = await controller.GetProviders();
        dtos.Count.ShouldBe(1);
        dtos[0].InheritsGlobal.ShouldBeTrue();
        dtos[0].IsStoreOverride.ShouldBeFalse();

        var result = await controller.SaveProviderSettings("avalara", new SaveTaxProviderSettingsDto
        {
            Configuration = new Dictionary<string, string>
            {
                ["accountId"] = "12345",
                ["licenseKey"] = ""
            }
        });

        result.ShouldBeOfType<BadRequestObjectResult>();
        managerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S13_02_ExchangeRateProvidersApiController_CrossingGlobalToStore_WithBlankSecret_ReturnsBadRequest()
    {
        var secondaryStoreId = Guid.NewGuid();
        var storeContext = new StoreContext();
        using var scope = storeContext.BeginScope(secondaryStoreId, "store-b", false);

        var providerMock = new Mock<IExchangeRateProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new ExchangeRateProviderMetadata(
            "openexchangerates", "Open Exchange Rates", "icon-coins", "FX rates", true, ["USD", "GBP"]));
        providerMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "appId", Label = "App ID", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }
            ]);

        var globalSetting = new ExchangeRateProviderSetting
        {
            ProviderKey = "openexchangerates",
            StoreId = null,
            SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["appId"] = "global-app-id" })
        };
        var registered = new RegisteredExchangeRateProvider(providerMock.Object, globalSetting);

        var managerMock = new Mock<IExchangeRateProviderManager>();
        managerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registered]);

        var controller = new ExchangeRateProvidersApiController(
            managerMock.Object,
            Mock.Of<IExchangeRateCache>(),
            Options.Create(new MerchelloSettings()),
            storeContext: storeContext);

        var dtos = await controller.GetProviders();
        dtos.Count.ShouldBe(1);
        dtos[0].InheritsGlobal.ShouldBeTrue();
        dtos[0].IsStoreOverride.ShouldBeFalse();

        var result = await controller.SaveProviderSettings("openexchangerates", new SaveExchangeRateProviderSettingsDto
        {
            Configuration = new Dictionary<string, string> { ["appId"] = "" }
        });

        result.ShouldBeOfType<BadRequestObjectResult>();
        managerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S13_02_ReviewProvidersApiController_CrossingGlobalToStore_WithBlankSecret_ReturnsBadRequest()
    {
        var secondaryStoreId = Guid.NewGuid();
        var storeContext = new StoreContext();
        using var scope = storeContext.BeginScope(secondaryStoreId, "store-b", false);

        var providerMock = new Mock<IReviewProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new ReviewProviderMetadata
        {
            Alias = "trustpilot",
            DisplayName = "Trustpilot",
            SupportsProductReviews = true
        });
        providerMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "businessUnitId", Label = "Business Unit ID", FieldType = ConfigurationFieldType.Text, IsRequired = true },
                new ProviderConfigurationField { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }
            ]);

        var configJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["businessUnitId"] = "bu-1",
            ["apiKey"] = "global-review-secret"
        });
        var globalSetting = new ReviewProviderSetting
        {
            ProviderKey = "trustpilot",
            StoreId = null,
            SettingsJson = configJson
        };
        var registered = new RegisteredReviewProvider(
            providerMock.Object,
            globalSetting,
            new ReviewProviderConfiguration(configJson));

        var managerMock = new Mock<IReviewProviderManager>();
        managerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registered]);
        managerMock.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        var controller = new ReviewProvidersApiController(managerMock.Object, storeContext);

        var dtos = await controller.GetProviders();
        dtos.Count.ShouldBe(1);
        dtos[0].InheritsGlobal.ShouldBeTrue();
        dtos[0].IsStoreOverride.ShouldBeFalse();

        var result = await controller.SaveProviderSettings("trustpilot", new SaveReviewProviderSettingsDto
        {
            Configuration = new Dictionary<string, string>
            {
                ["businessUnitId"] = "bu-1",
                ["apiKey"] = ""
            }
        });

        result.ShouldBeOfType<BadRequestObjectResult>();
        managerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S13_02_PaymentShippingFulfilmentControllers_ExposeIsStoreOverrideAndInheritsGlobalFlags()
    {
        var secondaryStoreId = Guid.NewGuid();
        var storeContext = new StoreContext();
        using var scope = storeContext.BeginScope(secondaryStoreId, "store-b", false);

        // Payment: global setting viewed from secondary store -> InheritsGlobal=true, IsStoreOverride=false
        var paymentSetting = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            ProviderAlias = "stripe",
            DisplayName = "Stripe",
            StoreId = null,
            IsEnabled = true,
            IsTestMode = true
        };
        var paymentManager = new Mock<IPaymentProviderManager>();
        paymentManager.Setup(m => m.GetProviderSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([paymentSetting]);
        paymentManager.Setup(m => m.GetAvailableProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var paymentController = new PaymentProvidersApiController(
            paymentManager.Object,
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            storeContext: storeContext);

        var paymentDtos = await paymentController.GetProviderSettings();
        paymentDtos.Single().InheritsGlobal.ShouldBeTrue();
        paymentDtos.Single().IsStoreOverride.ShouldBeFalse();

        // Shipping: store-owned override -> IsStoreOverride=true, InheritsGlobal=false
        var shippingProviderMock = new Mock<IShippingProvider>();
        shippingProviderMock.Setup(p => p.Metadata).Returns(new ShippingProviderMetadata { Key = "ups", DisplayName = "UPS" });
        shippingProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var shippingConfig = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = "ups",
            StoreId = secondaryStoreId,
            IsEnabled = true
        };
        var shippingManager = new Mock<IShippingProviderManager>();
        shippingManager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredShippingProvider(shippingProviderMock.Object, shippingConfig)]);

        var shippingController = new ShippingProvidersApiController(
            shippingManager.Object,
            Mock.Of<IWarehouseService>(),
            Mock.Of<IShippingOptionService>(),
            Options.Create(new MerchelloSettings()),
            storeContext: storeContext);

        var shippingDtos = await shippingController.GetProviderConfigurations();
        shippingDtos.Single().IsStoreOverride.ShouldBeTrue();
        shippingDtos.Single().InheritsGlobal.ShouldBeFalse();

        // Fulfilment: global config viewed from secondary store -> InheritsGlobal=true, IsStoreOverride=false
        var fulfilmentProviderMock = new Mock<IFulfilmentProvider>();
        fulfilmentProviderMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob" });
        fulfilmentProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var fulfilmentConfig = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = "shipbob",
            StoreId = null,
            IsEnabled = true
        };
        var fulfilmentManager = new Mock<IFulfilmentProviderManager>();
        fulfilmentManager.Setup(m => m.GetConfiguredProviderAsync(fulfilmentConfig.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(fulfilmentProviderMock.Object, fulfilmentConfig));

        var fulfilmentController = new FulfilmentProvidersApiController(
            fulfilmentManager.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>(),
            storeContext: storeContext);

        var fulfilmentResult = await fulfilmentController.GetProviderConfiguration(fulfilmentConfig.Id);
        var ok = fulfilmentResult.ShouldBeOfType<OkObjectResult>();
        var fulfilmentDto = ok.Value.ShouldBeOfType<FulfilmentProviderConfigurationDto>();
        fulfilmentDto.InheritsGlobal.ShouldBeTrue();
        fulfilmentDto.IsStoreOverride.ShouldBeFalse();
    }

    [Fact]
    public async Task S02_05_PaymentProviderManager_MetadataOnlyUpdateWhenDecryptionFails_PreservesRawCiphertext()
    {
        const string encryptedPayload = "dp::v1::key-ring-a-ciphertext";
        var settingId = Guid.NewGuid();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                db.ProviderConfigurations.Add(new PaymentProviderSetting
                {
                    Id = settingId,
                    ProviderKey = "stripe",
                    DisplayName = "Stripe Initial",
                    IsEnabled = true,
                    IsTestMode = true,
                    SettingsJson = encryptedPayload,
                    SortOrder = 1
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var mismatchedProtector = new Mock<IProviderSettingsProtector>();
        mismatchedProtector.Setup(p => p.IsProtected(It.IsAny<string>()))
            .Returns((string v) => v.StartsWith("dp::v1::", StringComparison.Ordinal));
        mismatchedProtector.Setup(p => p.Unprotect(It.IsAny<string>()))
            .Throws(new CryptographicException("Key ring A unavailable"));
        mismatchedProtector.Setup(p => p.Protect(It.IsAny<string>()))
            .Returns((string plain) => $"dp::v1::key-ring-b::{plain}");

        using var manager = new PaymentProviderManager(
            _fixture.GetService<ExtensionManager>(),
            _fixture.GetService<IServiceScopeFactory>(),
            scopeProvider,
            NullLogger<PaymentProviderManager>.Instance,
            mismatchedProtector.Object);

        var loaded = await manager.GetProviderSettingAsync(settingId);
        loaded.ShouldNotBeNull();
        loaded.Configuration.ShouldBeNull();
        loaded.HasUnreadableConfiguration.ShouldBeTrue();

        var controller = new PaymentProvidersApiController(
            manager,
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // 1. Metadata-only edit (Configuration == null) preserves raw ciphertext in DB
        var renameResult = await controller.UpdateProviderSetting(settingId, new UpdatePaymentProviderDto
        {
            DisplayName = "Stripe Renamed"
        });
        renameResult.ShouldBeOfType<OkObjectResult>();

        using (var verifyScope = scopeProvider.CreateScope())
        {
            var rawStored = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .FirstAsync(s => s.Id == settingId));
            verifyScope.Complete();

            rawStored.DisplayName.ShouldBe("Stripe Renamed");
            rawStored.SettingsJson.ShouldBe(encryptedPayload);
        }

        // 2. Partial config edit with blank secret while unreadable must fail closed (HTTP 400)
        var badConfigResult = await controller.UpdateProviderSetting(settingId, new UpdatePaymentProviderDto
        {
            Configuration = new Dictionary<string, string>
            {
                ["secretKey"] = ""
            }
        });
        badConfigResult.ShouldBeOfType<BadRequestObjectResult>();

        // 3. TestMode flip with null Configuration while unreadable must fail closed (HTTP 400)
        var modeFlipResult = await controller.UpdateProviderSetting(settingId, new UpdatePaymentProviderDto
        {
            IsTestMode = false
        });
        modeFlipResult.ShouldBeOfType<BadRequestObjectResult>();

        using (var verifyScope2 = scopeProvider.CreateScope())
        {
            var rawStored = await verifyScope2.ExecuteWithContextAsync(async db =>
                await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .FirstAsync(s => s.Id == settingId));
            verifyScope2.Complete();

            rawStored.SettingsJson.ShouldBe(encryptedPayload);
            rawStored.IsTestMode.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task S05_04_PaymentProvidersApiController_GetTestExpressConfig_RequiresProvidersManageAndEnforcesGlobalScope()
    {
        var method = typeof(PaymentProvidersApiController).GetMethod(nameof(PaymentProvidersApiController.GetTestExpressConfig));
        method.ShouldNotBeNull();
        var authAttr = method.GetCustomAttribute<AuthorizeAttribute>();
        authAttr.ShouldNotBeNull();
        authAttr.Policy.ShouldBe(MerchelloAuthorizationPolicies.ProvidersManage);

        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var secondaryStoreId = Guid.NewGuid();
        var storeContext = new StoreContext();
        using var scope = storeContext.BeginScope(secondaryStoreId, "store-b", false);

        var settingId = Guid.NewGuid();
        var globalTestSetting = new PaymentProviderSetting
        {
            Id = settingId,
            ProviderAlias = "braintree",
            StoreId = null,
            IsEnabled = true,
            IsTestMode = true
        };

        var managerMock = new Mock<IPaymentProviderManager>();
        managerMock.Setup(m => m.GetProviderSettingAsync(settingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(globalTestSetting);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", DisplayName = "Default", IsDefault = true, IsActive = true, AllowedUserGroupKeys = [defaultGroupKey] },
                new MerchelloStore { Id = secondaryStoreId, StoreKey = "store-b", DisplayName = "Store B", IsDefault = false, IsActive = true, AllowedUserGroupKeys = [storeBGroupKey] }
            ]);

        var optionsMonitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        optionsMonitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var permissionEvaluator = new MerchelloPermissionEvaluator(optionsMonitor.Object);

        var storeBUser = CreateBackOfficeUser("store-b-user", storeBGroupKey);
        var securityMock = new Mock<IBackOfficeSecurity>();
        securityMock.SetupGet(s => s.CurrentUser).Returns(storeBUser);
        var accessorMock = new Mock<IBackOfficeSecurityAccessor>();
        accessorMock.SetupGet(a => a.BackOfficeSecurity).Returns(securityMock.Object);

        var controller = new PaymentProvidersApiController(
            managerMock.Object,
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            storeContext: storeContext,
            permissionEvaluator: permissionEvaluator,
            backOfficeSecurityAccessor: accessorMock.Object,
            multiStoreService: multiStoreMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "store-b-user")], "Test"))
                }
            }
        };

        var result = await controller.GetTestExpressConfig(settingId, "paypal", 10m);
        result.ShouldBeOfType<ForbidResult>();
        managerMock.Verify(
            m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S13_03_PaymentProvidersApiController_TestEndpoints_RejectUnsafeJavascriptAndDataUrls()
    {
        var settingId = Guid.NewGuid();
        var testSetting = new PaymentProviderSetting
        {
            Id = settingId,
            ProviderAlias = "evil-sandbox",
            DisplayName = "Evil Sandbox",
            IsEnabled = true,
            IsTestMode = true,
            IsVaultingEnabled = true
        };

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "evil-sandbox",
            DisplayName = "Evil Sandbox",
            SupportsPaymentLinks = true,
            SupportsVaultedPayments = true
        });
        providerMock.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentSessionResult
            {
                Success = true,
                IntegrationType = PaymentIntegrationType.Redirect,
                RedirectUrl = "javascript:alert(1)",
                JavaScriptSdkUrl = "data:text/javascript,alert(1)",
                AdapterUrl = "//evil.example/adapter.js"
            });
        providerMock.Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLinkResult.Created("javascript:fetch('/umbraco/api')", "link-1"));
        providerMock.Setup(p => p.CreateVaultSetupSessionAsync(It.IsAny<VaultSetupRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VaultSetupResult
            {
                Success = true,
                SetupSessionId = "setup-1",
                RedirectUrl = "data:text/html,<script>alert(1)</script>"
            });
        providerMock.Setup(p => p.GetExpressCheckoutClientConfigAsync(It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpressCheckoutClientConfig
            {
                ProviderAlias = "evil-sandbox",
                MethodAlias = "paypal",
                SdkUrl = "javascript:alert(1)"
            });

        var registered = new RegisteredPaymentProvider(providerMock.Object, testSetting);
        var managerMock = new Mock<IPaymentProviderManager>();
        managerMock.Setup(m => m.GetProviderSettingAsync(settingId, It.IsAny<CancellationToken>())).ReturnsAsync(testSetting);
        managerMock.Setup(m => m.GetProviderAsync("evil-sandbox", false, It.IsAny<CancellationToken>())).ReturnsAsync(registered);

        var controller = new PaymentProvidersApiController(
            managerMock.Object,
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Request = { Scheme = "https", Host = new HostString("store.example.com") }
                }
            }
        };

        var sessionRes = (await controller.TestProvider(settingId, new TestPaymentProviderDto { Amount = 10m }))
            .ShouldBeOfType<OkObjectResult>()
            .Value.ShouldBeOfType<TestPaymentProviderResultDto>();
        sessionRes.IsSuccessful.ShouldBeFalse();
        sessionRes.RedirectUrl.ShouldBeNull();
        sessionRes.JavaScriptSdkUrl.ShouldBeNull();
        sessionRes.AdapterUrl.ShouldBeNull();

        var linkRes = (await controller.TestPaymentLink(settingId, new TestPaymentLinkRequestDto { Amount = 10m }))
            .ShouldBeOfType<OkObjectResult>()
            .Value.ShouldBeOfType<TestPaymentLinkResultDto>();
        linkRes.Success.ShouldBeFalse();
        linkRes.PaymentUrl.ShouldBeNull();

        var vaultRes = await controller.TestVaultSetup(settingId);
        var vaultJson = JsonSerializer.Serialize(vaultRes.ShouldBeOfType<OkObjectResult>().Value);
        vaultJson.ShouldNotContain("data:text/html");
        vaultJson.ShouldContain("\"success\":false");

        var expressRes = await controller.GetTestExpressConfig(settingId, "paypal", 10m);
        expressRes.ShouldBeOfType<BadRequestObjectResult>();
    }

    private static IUser CreateBackOfficeUser(string name, Guid groupKey)
    {
        var g = new Mock<IReadOnlyUserGroup>();
        g.SetupGet(x => x.Key).Returns(groupKey);
        g.SetupGet(x => x.Alias).Returns("store-b-group");
        g.SetupGet(x => x.AllowedSections).Returns([Constants.Sections.Merchello]);
        g.SetupGet(x => x.Permissions).Returns(new HashSet<string>([MerchelloPermissions.Providers.Manage], StringComparer.OrdinalIgnoreCase));
        g.SetupGet(x => x.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(name);
        user.SetupGet(u => u.Name).Returns(name);
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([g.Object]);
        return user.Object;
    }
}
