using System.Security.Claims;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Middleware;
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
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class ProviderCloningAndScopeIsolationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProviderCloningAndScopeIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private async Task<(MerchelloStore DefaultStore, MerchelloStore StoreB, MerchelloStore StoreC)> CreateThreeStoresAsync(
        Guid storeBGroupKey,
        Guid storeCGroupKey)
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b",
            StoreCurrencyCode = "GBP"
        });
        storeBRes.Success.ShouldBeTrue(storeBRes.Messages.FirstOrDefault()?.Message);
        var storeB = storeBRes.ResultObject!;

        var storeCRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store C",
            StoreKey = "store-c",
            StoreCurrencyCode = "EUR"
        });
        storeCRes.Success.ShouldBeTrue(storeCRes.Messages.FirstOrDefault()?.Message);
        var storeC = storeCRes.ResultObject!;

        // Restrict store access so non-admin Store B/C users lack Default Store access
        var defaultGroupKey = Guid.NewGuid();
        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = defaultStore.Id,
            DisplayName = defaultStore.DisplayName,
            IsDefault = true,
            AllowedUserGroupKeys = [defaultGroupKey]
        })).Success.ShouldBeTrue();
        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeB.Id,
            DisplayName = storeB.DisplayName,
            AllowedUserGroupKeys = [storeBGroupKey]
        })).Success.ShouldBeTrue();
        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeC.Id,
            DisplayName = storeC.DisplayName,
            AllowedUserGroupKeys = [storeCGroupKey]
        })).Success.ShouldBeTrue();

        return (
            (await multiStoreService.GetStoreByIdAsync(defaultStore.Id))!,
            (await multiStoreService.GetStoreByIdAsync(storeB.Id))!,
            (await multiStoreService.GetStoreByIdAsync(storeC.Id))!);
    }

    [Fact]
    public async Task S02_01_And_S14_04_AllSixProviderManagers_SecondaryStoreMutations_NeverCloneGlobalSecrets()
    {
        var (_, storeB, _) = await CreateThreeStoresAsync(Guid.NewGuid(), Guid.NewGuid());
        var storeContext = _fixture.GetService<IStoreContext>();
        // A change in a store reads the providers' fields, so every provider must be able to start.
        var scopeFactory = new StoreProviderHarness(_fixture, StoreProviderHarness.Shipping).ScopeFactory;
        var extensionManager = new ExtensionManager(scopeFactory);
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var protector = _fixture.ServiceProvider.GetService<IProviderSettingsProtector>()
            ?? new PassthroughProviderSettingsProtector();

        bool OnlySaysThatItUsesTheGlobalSettings(string? settingsJson) =>
            settingsJson != null &&
            protector.Unprotect(settingsJson) is """{"$use":"global"}""" or """{"$use":"global","$on":"store"}""";

        // 1. TaxProviderManager.SetActiveProviderAsync (shadow + newly activated target)
        using var taxManager = new TaxProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            protector,
            NullLogger<TaxProviderManager>.Instance,
            storeContext);
        var taxProviders = (await taxManager.GetProvidersAsync()).ToList();
        taxProviders.Count.ShouldBeGreaterThanOrEqualTo(2);
        var taxAliasA = taxProviders[0].Metadata.Alias;
        var taxAliasB = taxProviders[1].Metadata.Alias;
        (await taxManager.SaveProviderSettingsAsync(taxAliasA, new Dictionary<string, string> { ["apiKey"] = "GLOBAL-TAX-SECRET-A" })).ShouldBeTrue();
        (await taxManager.SaveProviderSettingsAsync(taxAliasB, new Dictionary<string, string> { ["apiKey"] = "GLOBAL-TAX-SECRET-B" })).ShouldBeTrue();
        (await taxManager.SetActiveProviderAsync(taxAliasA)).ShouldBeTrue();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await taxManager.SetActiveProviderAsync(taxAliasB)).ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var storeBTaxRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<TaxProviderSetting>()
            .Where(s => s.StoreId == storeB.Id)
            .ToListAsync();
        storeBTaxRows.Count.ShouldBe(2);
        storeBTaxRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();
        storeBTaxRows.Single(r => r.ProviderKey == taxAliasA).IsEnabled.ShouldBeFalse();
        storeBTaxRows.Single(r => r.ProviderKey == taxAliasB).IsEnabled.ShouldBeTrue();

        var globalTaxA = await _fixture.DbContext.ProviderConfigurations
            .OfType<TaxProviderSetting>()
            .SingleAsync(s => s.StoreId == null && s.ProviderKey == taxAliasA);
        globalTaxA.IsEnabled.ShouldBeTrue();
        globalTaxA.SettingsJson.ShouldNotBeNullOrWhiteSpace();

        // 2. AddressLookupProviderManager.SetActiveProviderAsync (shadow + target)
        using var addressManager = new AddressLookupProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<AddressLookupProviderManager>.Instance,
            protector,
            storeContext);
        var addressProviders = (await addressManager.GetProvidersAsync()).ToList();
        addressProviders.ShouldNotBeEmpty();
        var addrAliasA = addressProviders[0].Metadata.Alias;
        _fixture.DbContext.ProviderConfigurations.Add(new AddressLookupProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "other-global-address",
            DisplayName = "Other Address",
            IsEnabled = true,
            SettingsJson = protector.Protect("""{"apiKey":"GLOBAL-ADDR-SHADOW-SECRET"}""")
        });
        await _fixture.DbContext.SaveChangesAsync();
        (await addressManager.SaveProviderSettingsAsync(addrAliasA, new Dictionary<string, string> { ["apiKey"] = "GLOBAL-ADDR-SECRET" })).ShouldBeTrue();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await addressManager.SetActiveProviderAsync(addrAliasA)).ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var storeBAddrRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<AddressLookupProviderSetting>()
            .Where(s => s.StoreId == storeB.Id)
            .ToListAsync();
        storeBAddrRows.Count.ShouldBe(2);
        storeBAddrRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();

        // 3. ExchangeRateProviderManager.SetActiveProviderAsync (shadow + target)
        using var fxManager = new ExchangeRateProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<ExchangeRateProviderManager>.Instance,
            protector,
            storeContext);
        var fxProviders = (await fxManager.GetProvidersAsync()).ToList();
        fxProviders.ShouldNotBeEmpty();
        var fxAliasA = fxProviders[0].Metadata.Alias;
        _fixture.DbContext.ProviderConfigurations.Add(new ExchangeRateProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "other-global-fx",
            DisplayName = "Other FX",
            IsEnabled = true,
            SettingsJson = protector.Protect("""{"apiKey":"GLOBAL-FX-SHADOW-SECRET"}""")
        });
        await _fixture.DbContext.SaveChangesAsync();
        (await fxManager.SaveProviderSettingsAsync(fxAliasA, new Dictionary<string, string> { ["apiKey"] = "GLOBAL-FX-SECRET-A" })).ShouldBeTrue();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await fxManager.SetActiveProviderAsync(fxAliasA)).ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var storeBFxRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<ExchangeRateProviderSetting>()
            .Where(s => s.StoreId == storeB.Id)
            .ToListAsync();
        storeBFxRows.Count.ShouldBe(2);
        storeBFxRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();

        // 4. ShippingProviderManager.SetProviderEnabledAsync(true) and UpdateSortOrderAsync
        var shipGlobal1 = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "ups",
            DisplayName = "UPS",
            IsEnabled = false,
            SettingsJson = protector.Protect("""{"apiKey":"GLOBAL-UPS-SECRET"}"""),
            SortOrder = 0
        };
        var shipGlobal2 = new ShippingProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "fedex",
            DisplayName = "FedEx",
            IsEnabled = true,
            SettingsJson = protector.Protect("""{"apiKey":"GLOBAL-FEDEX-SECRET"}"""),
            SortOrder = 1
        };
        _fixture.DbContext.ProviderConfigurations.AddRange(shipGlobal1, shipGlobal2);

        // 5. FulfilmentProviderManager.SetProviderEnabledAsync(true) and UpdateSortOrderAsync
        var fulfGlobal1 = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "shipbob",
            DisplayName = "ShipBob",
            IsEnabled = false,
            SettingsJson = protector.Protect("""{"apiToken":"GLOBAL-SHIPBOB-SECRET"}"""),
            SortOrder = 0
        };
        var fulfGlobal2 = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "supplier-direct",
            DisplayName = "Supplier Direct",
            IsEnabled = true,
            SettingsJson = protector.Protect("""{"password":"GLOBAL-FTP-SECRET"}"""),
            SortOrder = 1
        };
        _fixture.DbContext.ProviderConfigurations.AddRange(fulfGlobal1, fulfGlobal2);

        // 6. PaymentProviderManager.SetProviderEnabledAsync(true), UpdateMethodSettingAsync, UpdateProviderSortOrderAsync
        var payGlobal1 = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "stripe",
            DisplayName = "Stripe",
            IsEnabled = false,
            IsTestMode = true,
            SettingsJson = protector.Protect("""{"secretKey":"sk_test_GLOBAL_SECRET_12345"}"""),
            SortOrder = 0
        };
        var payGlobal2 = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "paypal",
            DisplayName = "PayPal",
            IsEnabled = true,
            IsTestMode = true,
            SettingsJson = protector.Protect("""{"clientSecret":"GLOBAL_PAYPAL_SECRET"}"""),
            SortOrder = 1
        };
        _fixture.DbContext.ProviderConfigurations.AddRange(payGlobal1, payGlobal2);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var shippingManager = new ShippingProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<ShippingProviderManager>.Instance,
            providerSettingsProtector: protector,
            storeContext: storeContext);
        using var fulfilmentManager = new FulfilmentProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentProviderManager>.Instance,
            providerSettingsProtector: protector,
            storeContext: storeContext);
        using var paymentManager = new PaymentProviderManager(
            extensionManager,
            scopeFactory,
            efScopeProvider,
            NullLogger<PaymentProviderManager>.Instance,
            providerSettingsProtector: protector,
            storeContext: storeContext);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await shippingManager.SetProviderEnabledAsync(shipGlobal1.Id, true)).ShouldBeTrue();
            (await shippingManager.UpdateSortOrderAsync([shipGlobal2.Id, shipGlobal1.Id])).Success.ShouldBeTrue();

            (await fulfilmentManager.SetProviderEnabledAsync(fulfGlobal1.Id, true)).ShouldBeTrue();
            await fulfilmentManager.UpdateSortOrderAsync([fulfGlobal2.Id, fulfGlobal1.Id]);

            (await paymentManager.SetProviderEnabledAsync(payGlobal1.Id, true)).Success.ShouldBeTrue();
            (await paymentManager.UpdateMethodSettingAsync(
                payGlobal2.Id,
                "paypal",
                new UpdatePaymentMethodSettingDto { DisplayNameOverride = "Store B PayPal" })).Success.ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();

        // Store B rows hold no global credentials, and Global rows are untouched.
        var storeBShipRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<ShippingProviderConfiguration>()
            .Where(c => c.StoreId == storeB.Id)
            .ToListAsync();
        storeBShipRows.Count.ShouldBe(2);
        storeBShipRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();

        var storeBFulfRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .Where(c => c.StoreId == storeB.Id)
            .ToListAsync();
        storeBFulfRows.Count.ShouldBe(2);
        storeBFulfRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();

        var storeBPayRows = await _fixture.DbContext.ProviderConfigurations
            .OfType<PaymentProviderSetting>()
            .Where(c => c.StoreId == storeB.Id)
            .ToListAsync();
        storeBPayRows.Count.ShouldBe(2);
        storeBPayRows.Select(r => r.SettingsJson).Where(s => !OnlySaysThatItUsesTheGlobalSettings(s)).ShouldBeEmpty();

        // PaymentProviderManager.UpdateProviderSortOrderAsync reorders Store B rows while leaving Global untouched
        var storeBPay1 = storeBPayRows.Single(r => r.ProviderKey == "stripe");
        var storeBPay2 = storeBPayRows.Single(r => r.ProviderKey == "paypal");
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await paymentManager.UpdateProviderSortOrderAsync([storeBPay2.Id, storeBPay1.Id])).Success.ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.ProviderConfigurations.OfType<PaymentProviderSetting>().SingleAsync(c => c.Id == payGlobal1.Id)).SortOrder.ShouldBe(0);
        (await _fixture.DbContext.ProviderConfigurations.OfType<PaymentProviderSetting>().SingleAsync(c => c.Id == payGlobal2.Id)).SortOrder.ShouldBe(1);
        (await _fixture.DbContext.ProviderConfigurations.OfType<PaymentProviderSetting>().SingleAsync(c => c.Id == storeBPay2.Id)).SortOrder.ShouldBe(0);
        (await _fixture.DbContext.ProviderConfigurations.OfType<PaymentProviderSetting>().SingleAsync(c => c.Id == storeBPay1.Id)).SortOrder.ShouldBe(1);
    }

    [Fact]
    public async Task S02_02_ReviewProviders_MiddlewareAndController_BlockAllStoresGlobalOverwriteWithoutDefaultStoreAccess()
    {
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (_, _, _) = await CreateThreeStoresAsync(storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();
        var nonDefaultMultiStoreUser = CreateBackOfficeUser(
            "store-bc-manager",
            isAdmin: false,
            groupKeys: [storeBGroupKey, storeCGroupKey],
            permissions: [MerchelloPermissions.Providers.Manage]);

        var backOfficeSecurity = new Mock<IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(nonDefaultMultiStoreUser);
        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        backOfficeAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurity.Object);

        // 1. Middleware blocks PUT /umbraco/api/v1/review-providers/... with X-Merchello-Store: all
        foreach (var path in new[]
        {
            "/umbraco/api/v1/review-providers/trustpilot/activate",
            "/umbraco/api/v1/review-providers/trustpilot/settings"
        })
        {
            var nextCalled = false;
            var middleware = new MerchelloStoreContextMiddleware(
                _ =>
                {
                    nextCalled = true;
                    return Task.CompletedTask;
                },
                NullLogger<MerchelloStoreContextMiddleware>.Instance);

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Put;
            httpContext.Request.Path = path;
            httpContext.Request.Headers["X-Merchello-Store"] = "all";
            var storeContext = new StoreContext();

            await middleware.InvokeAsync(
                httpContext,
                storeContext,
                multiStoreService,
                permissionEvaluator,
                backOfficeAccessor.Object,
                Mock.Of<IUmbracoContextAccessor>());

            nextCalled.ShouldBeFalse();
            httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        }

        // 2. Controller defense-in-depth blocks ActivateProvider & SaveProviderSettings under IsAllStoresScope
        var reviewProviderManagerMock = new Mock<IReviewProviderManager>();
        var allStoresContext = new StoreContext();
        allStoresContext.SetStore(Guid.NewGuid(), "store-b", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);

        var controller = new ReviewProvidersApiController(
            reviewProviderManagerMock.Object,
            allStoresContext,
            permissionEvaluator,
            backOfficeAccessor.Object,
            multiStoreService);

        var activateRes = await controller.ActivateProvider("trustpilot");
        activateRes.ShouldBeOfType<ForbidResult>();

        var saveRes = await controller.SaveProviderSettings(
            "trustpilot",
            new SaveReviewProviderSettingsDto { Configuration = new Dictionary<string, string> { ["apiKey"] = "spoof" } });
        saveRes.ShouldBeOfType<ForbidResult>();

        reviewProviderManagerMock.Verify(
            m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        reviewProviderManagerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S02_03_AllSixNonPaymentProviderControllers_BlockStoreBTestingOrSyncingGlobalProviders_AllowStoreOverrideAndAdmin()
    {
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (_, storeB, _) = await CreateThreeStoresAsync(storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();
        var storeBUser = CreateBackOfficeUser(
            "store-b-manager",
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Providers.Manage, MerchelloPermissions.Orders.Fulfil]);
        var adminUser = CreateBackOfficeUser(
            "admin-user",
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: [MerchelloPermissions.Providers.Manage, MerchelloPermissions.Orders.Fulfil]);

        var storeBContext = new StoreContext();
        storeBContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

        var storeBAccessor = CreateBackOfficeAccessor(storeBUser);
        var adminAccessor = CreateBackOfficeAccessor(adminUser);

        // 1. FulfilmentProvidersApiController (TestProvider, TestOrderSubmission, SimulateWebhook, TriggerProductSync, TriggerInventorySync)
        var globalFulfilmentId = Guid.NewGuid();
        var storeBFulfilmentId = Guid.NewGuid();
        var fulfProviderMock = new Mock<IFulfilmentProvider>();
        fulfProviderMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob", SupportsOrderSubmission = true });
        fulfProviderMock.Setup(p => p.TestConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FulfilmentConnectionTestResult.Succeeded("OK"));
        var fulfManagerMock = new Mock<IFulfilmentProviderManager>();
        fulfManagerMock.Setup(m => m.GetConfiguredProviderAsync(globalFulfilmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(
                fulfProviderMock.Object,
                new FulfilmentProviderConfiguration { Id = globalFulfilmentId, StoreId = null, ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = true }));
        fulfManagerMock.Setup(m => m.GetConfiguredProviderAsync(storeBFulfilmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(
                fulfProviderMock.Object,
                new FulfilmentProviderConfiguration { Id = storeBFulfilmentId, StoreId = storeB.Id, ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = true }));
        var fulfSyncMock = new Mock<IFulfilmentSyncService>();

        var fulfControllerStoreB = new FulfilmentProvidersApiController(
            fulfManagerMock.Object,
            Mock.Of<IFulfilmentService>(),
            fulfSyncMock.Object,
            storeBContext,
            authorizationService: null,
            permissionEvaluator,
            storeBAccessor,
            multiStoreService);

        (await fulfControllerStoreB.TestProvider(globalFulfilmentId)).ShouldBeOfType<ForbidResult>();
        (await fulfControllerStoreB.TestOrderSubmission(globalFulfilmentId, new TestFulfilmentOrderSubmissionDto())).ShouldBeOfType<ForbidResult>();
        (await fulfControllerStoreB.SimulateWebhook(globalFulfilmentId, new SimulateFulfilmentWebhookDto { EventType = "shipped" })).ShouldBeOfType<ForbidResult>();
        (await fulfControllerStoreB.TriggerProductSync(globalFulfilmentId)).ShouldBeOfType<ForbidResult>();
        (await fulfControllerStoreB.TriggerInventorySync(globalFulfilmentId)).ShouldBeOfType<ForbidResult>();
        fulfProviderMock.Verify(p => p.TestConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
        fulfProviderMock.Verify(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        fulfSyncMock.Verify(s => s.SyncProductsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        fulfSyncMock.Verify(s => s.SyncInventoryAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        // Allowed for Store B-owned override and for Admin
        (await fulfControllerStoreB.TestProvider(storeBFulfilmentId)).ShouldBeOfType<OkObjectResult>();
        var fulfControllerAdmin = new FulfilmentProvidersApiController(
            fulfManagerMock.Object,
            Mock.Of<IFulfilmentService>(),
            fulfSyncMock.Object,
            storeBContext,
            authorizationService: null,
            permissionEvaluator,
            adminAccessor,
            multiStoreService);
        (await fulfControllerAdmin.TestProvider(globalFulfilmentId)).ShouldBeOfType<OkObjectResult>();

        // 2. ShippingProvidersApiController.TestProvider
        var globalShipId = Guid.NewGuid();
        var shipProviderMock = new Mock<IShippingProvider>();
        shipProviderMock.SetupGet(p => p.Metadata).Returns(new ShippingProviderMetadata { Key = "ups", DisplayName = "UPS" });
        var shipManagerMock = new Mock<IShippingProviderManager>();
        shipManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredShippingProvider(
                shipProviderMock.Object,
                new ShippingProviderConfiguration { Id = globalShipId, StoreId = null, ProviderKey = "ups", DisplayName = "UPS" })]);
        var shipControllerStoreB = new ShippingProvidersApiController(
            shipManagerMock.Object,
            Mock.Of<IWarehouseService>(),
            Mock.Of<IShippingOptionService>(),
            Options.Create(new MerchelloSettings()),
            storeContext: storeBContext,
            permissionEvaluator: permissionEvaluator,
            backOfficeSecurityAccessor: storeBAccessor,
            multiStoreService: multiStoreService);
        (await shipControllerStoreB.TestProvider(globalShipId, new TestShippingProviderDto { WarehouseId = Guid.NewGuid(), CountryCode = "US" }))
            .ShouldBeOfType<ForbidResult>();

        // 3. TaxProvidersApiController.TestProvider
        var taxProviderMock = new Mock<ITaxProvider>();
        taxProviderMock.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("avalara", "Avalara", "icon", "desc", true, true));
        taxProviderMock.Setup(p => p.ValidateConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TaxProviderValidationResult.Valid());
        var taxManagerMock = new Mock<ITaxProviderManager>();
        taxManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredTaxProvider(
                taxProviderMock.Object,
                new TaxProviderSetting { ProviderKey = "avalara", StoreId = null, IsEnabled = true },
                null)]);
        var taxControllerStoreB = new TaxProvidersApiController(
            taxManagerMock.Object,
            storeBContext,
            permissionEvaluator,
            storeBAccessor,
            multiStoreService);
        (await taxControllerStoreB.TestProvider("avalara")).ShouldBeOfType<ForbidResult>();
        taxProviderMock.Verify(p => p.ValidateConfigurationAsync(It.IsAny<CancellationToken>()), Times.Never);

        var taxControllerAdmin = new TaxProvidersApiController(
            taxManagerMock.Object,
            storeBContext,
            permissionEvaluator,
            adminAccessor,
            multiStoreService);
        (await taxControllerAdmin.TestProvider("avalara")).ShouldBeOfType<OkObjectResult>();

        // 4. ExchangeRateProvidersApiController.TestProvider & RefreshRates
        var fxProviderMock = new Mock<IExchangeRateProvider>();
        fxProviderMock.SetupGet(p => p.Metadata).Returns(new ExchangeRateProviderMetadata("fixer", "Fixer", "icon", "desc", false, []));
        var fxRegistered = new RegisteredExchangeRateProvider(
            fxProviderMock.Object,
            new ExchangeRateProviderSetting { ProviderKey = "fixer", StoreId = null, IsEnabled = true });
        var fxManagerMock = new Mock<IExchangeRateProviderManager>();
        fxManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([fxRegistered]);
        fxManagerMock.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(fxRegistered);
        var fxCacheMock = new Mock<IExchangeRateCache>();
        var fxControllerStoreB = new ExchangeRateProvidersApiController(
            fxManagerMock.Object,
            fxCacheMock.Object,
            Options.Create(new MerchelloSettings()),
            storeContext: storeBContext,
            permissionEvaluator: permissionEvaluator,
            backOfficeSecurityAccessor: storeBAccessor,
            multiStoreService: multiStoreService);
        (await fxControllerStoreB.TestProvider("fixer")).ShouldBeOfType<ForbidResult>();
        (await fxControllerStoreB.RefreshRates()).ShouldBeOfType<ForbidResult>();
        fxProviderMock.Verify(p => p.GetRatesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        fxCacheMock.Verify(c => c.RefreshAsync(It.IsAny<CancellationToken>()), Times.Never);

        // 5. AddressLookupProvidersApiController.TestProvider
        var addrProviderMock = new Mock<IAddressLookupProvider>();
        addrProviderMock.SetupGet(p => p.Metadata).Returns(new AddressLookupProviderMetadata("getaddress", "getAddress", "icon", "desc", true, ["GB"]));
        var addrManagerMock = new Mock<IAddressLookupProviderManager>();
        addrManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredAddressLookupProvider(
                addrProviderMock.Object,
                new AddressLookupProviderSetting { ProviderKey = "getaddress", StoreId = null, IsEnabled = true })]);
        var addrControllerStoreB = new AddressLookupProvidersApiController(
            addrManagerMock.Object,
            storeBContext,
            permissionEvaluator,
            storeBAccessor,
            multiStoreService);
        (await addrControllerStoreB.TestProvider("getaddress")).ShouldBeOfType<ForbidResult>();
        addrProviderMock.Verify(p => p.ValidateConfigurationAsync(It.IsAny<CancellationToken>()), Times.Never);

        // 6. ReviewProvidersApiController.TestProvider
        var reviewProviderMock = new Mock<IReviewProvider>();
        reviewProviderMock.SetupGet(p => p.Metadata).Returns(new ReviewProviderMetadata
        {
            Alias = "trustpilot",
            DisplayName = "Trustpilot"
        });
        var reviewManagerMock = new Mock<IReviewProviderManager>();
        reviewManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredReviewProvider(
                reviewProviderMock.Object,
                new ReviewProviderSetting { ProviderKey = "trustpilot", StoreId = null, IsEnabled = true },
                null)]);
        var reviewControllerStoreB = new ReviewProvidersApiController(
            reviewManagerMock.Object,
            storeBContext,
            permissionEvaluator,
            storeBAccessor,
            multiStoreService);
        (await reviewControllerStoreB.TestProvider("trustpilot")).ShouldBeOfType<ForbidResult>();
        reviewProviderMock.Verify(p => p.TestConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S11_01_McpPaymentTestAndSimulateTools_BlockStoreBOnGlobalProvider_AllowStoreOverrideAndAdmin()
    {
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (_, storeB, _) = await CreateThreeStoresAsync(storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();
        var storeBUser = CreateBackOfficeUser(
            "store-b-mcp",
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Providers.Manage]);
        var adminUser = CreateBackOfficeUser(
            "admin-mcp",
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: [MerchelloPermissions.Providers.Manage]);

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(storeBUser.Key)).ReturnsAsync(storeBUser);
        userServiceMock.Setup(u => u.GetAsync(adminUser.Key)).ReturnsAsync(adminUser);

        var paymentProviderMock = new Mock<IPaymentProvider>();
        paymentProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        paymentProviderMock.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentSessionResult { Success = true, SessionId = "cs_test_123" });
        paymentProviderMock.Setup(p => p.GenerateTestWebhookPayloadAsync(It.IsAny<TestWebhookParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("{\"id\":\"evt_1\"}", new Dictionary<string, string>()));
        paymentProviderMock.Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult { Success = true, EventType = WebhookEventType.PaymentCompleted });

        var globalSetting = new PaymentProviderSetting { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "stripe", DisplayName = "Stripe", IsEnabled = true, IsTestMode = true };
        var storeBSetting = new PaymentProviderSetting { Id = Guid.NewGuid(), StoreId = storeB.Id, ProviderKey = "stripe", DisplayName = "Stripe UK", IsEnabled = true, IsTestMode = true };

        var managerMock = new Mock<IPaymentProviderManager>();
        var currentSetting = globalSetting;
        managerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RegisteredPaymentProvider(paymentProviderMock.Object, currentSetting));

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings());

        var storeBContext = new StoreContext();
        storeBContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

        var testTool = new TestPaymentProviderMcpTool(
            managerMock.Object,
            storeSettingsMock.Object,
            storeBContext,
            multiStoreService,
            userServiceMock.Object,
            permissionEvaluator);
        var simulateTool = new SimulatePaymentWebhookMcpTool(
            managerMock.Object,
            storeSettingsMock.Object,
            storeBContext,
            multiStoreService,
            userServiceMock.Object,
            permissionEvaluator);

        var storeBExecCtx = new McpToolExecutionContext
        {
            Auth = CreateMcpAuth(storeBUser),
            BaseUrl = "https://shop.example.com",
            RequestId = "req-1"
        };
        var adminExecCtx = new McpToolExecutionContext
        {
            Auth = CreateMcpAuth(adminUser),
            BaseUrl = "https://shop.example.com",
            RequestId = "req-2"
        };

        var testArgs = JsonDocument.Parse("""{"alias":"stripe"}""").RootElement;
        var simArgs = JsonDocument.Parse("""{"alias":"stripe","eventType":"payment_intent.succeeded"}""").RootElement;

        // 1. Store B user against Global provider -> FORBIDDEN, never calls provider
        var blockedTest = await testTool.ExecuteAsync(storeBExecCtx, testArgs);
        blockedTest.IsError.ShouldBeTrue();
        JsonSerializer.Serialize(blockedTest.Data).ShouldContain("\"forbidden\"");

        var blockedSim = await simulateTool.ExecuteAsync(storeBExecCtx, simArgs);
        blockedSim.IsError.ShouldBeTrue();
        JsonSerializer.Serialize(blockedSim.Data).ShouldContain("\"forbidden\"");

        paymentProviderMock.Verify(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentProviderMock.Verify(p => p.GenerateTestWebhookPayloadAsync(It.IsAny<TestWebhookParameters>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. Admin against Global provider -> ALLOWED
        var adminTest = await testTool.ExecuteAsync(adminExecCtx, testArgs);
        adminTest.IsError.ShouldBeFalse();
        var adminSim = await simulateTool.ExecuteAsync(adminExecCtx, simArgs);
        adminSim.IsError.ShouldBeFalse();

        // 3. Store B user against Store B's own override -> ALLOWED
        currentSetting = storeBSetting;
        var overrideTest = await testTool.ExecuteAsync(storeBExecCtx, testArgs);
        overrideTest.IsError.ShouldBeFalse();
        var overrideSim = await simulateTool.ExecuteAsync(storeBExecCtx, simArgs);
        overrideSim.IsError.ShouldBeFalse();
    }

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator()
    {
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        return new MerchelloPermissionEvaluator(monitor.Object);
    }

    private static AuthenticatedMcpContext CreateMcpAuth(IUser user) => new()
    {
        CredentialKind = "api_key",
        CredentialId = Guid.NewGuid().ToString("N"),
        CredentialPrefix = "mch_live_test",
        UserKey = user.Key,
        UserName = user.Name ?? "test",
        GrantedScopes = new HashSet<string>([Core.Mcp.Security.McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
        EffectiveScopes = new HashSet<string>([Core.Mcp.Security.McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
        EffectivePermissions = new HashSet<string>([MerchelloPermissions.Providers.Manage], StringComparer.OrdinalIgnoreCase),
        AllowWriteProposals = true
    };

    private static IBackOfficeSecurityAccessor CreateBackOfficeAccessor(IUser user)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
    }

    private static IUser CreateBackOfficeUser(
        string name,
        bool isAdmin,
        Guid[] groupKeys,
        string[] permissions)
    {
        const string merchelloSection = "Merchello.Section";
        var userKey = Guid.NewGuid();
        var groups = new List<IReadOnlyUserGroup>();
        for (var i = 0; i < groupKeys.Length; i++)
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(groupKeys[i]);
            g.SetupGet(x => x.Alias).Returns(isAdmin ? "admin" : $"group-{i}");
            g.SetupGet(x => x.AllowedSections).Returns([merchelloSection]);
            g.SetupGet(x => x.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
            groups.Add(g.Object);
        }

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(userKey);
        user.SetupGet(u => u.Username).Returns(name);
        user.SetupGet(u => u.Name).Returns(name);
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([merchelloSection]);
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }
}
