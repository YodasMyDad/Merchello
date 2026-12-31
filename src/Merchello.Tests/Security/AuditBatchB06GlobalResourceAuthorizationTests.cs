using System.Security.Claims;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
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
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Services;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Tax.Dtos;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB06GlobalResourceAuthorizationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB06GlobalResourceAuthorizationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private async Task<(MerchelloStore DefaultStore, MerchelloStore StoreB, MerchelloStore StoreC)> CreateThreeStoresAsync(
        Guid defaultGroupKey,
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
    public async Task S02_02_S03_01_S05_02_S08_03_DefaultStorePinnedApiKey_And_DefaultStoreOnlyUser_ForbiddenAcrossAllSevenProviderControllers()
    {
        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (defaultStore, _, _) = await CreateThreeStoresAsync(defaultGroupKey, storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();

        var defaultOnlyUser = CreateBackOfficeUser(
            "default-store-only",
            isAdmin: false,
            groupKeys: [defaultGroupKey],
            permissions: [MerchelloPermissions.Providers.Manage]);
        var adminUser = CreateBackOfficeUser(
            "admin-user",
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: MerchelloPermissions.All.ToArray());

        var defaultStoreContext = new StoreContext();
        defaultStoreContext.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true);

        var pinnedApiKeyPrincipal = CreateApiKeyPrincipal(pinnedStoreId: defaultStore.Id);
        var unrestrictedApiKeyPrincipal = CreateApiKeyPrincipal(pinnedStoreId: null);

        var globalId = Guid.NewGuid();

        foreach (var (label, principal, accessor) in new (string, ClaimsPrincipal?, IBackOfficeSecurityAccessor?)[]
        {
            ("DefaultStoreOnlyHuman", null, CreateBackOfficeAccessor(defaultOnlyUser)),
            ("DefaultStorePinnedApiKey", pinnedApiKeyPrincipal, CreateBackOfficeAccessor(adminUser))
        })
        {
            // 1. PaymentProvidersApiController (all 7 config mutations + TestProvider)
            var payManagerMock = new Mock<IPaymentProviderManager>();
            payManagerMock.Setup(m => m.GetProviderSettingAsync(globalId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PaymentProviderSetting { Id = globalId, StoreId = null, ProviderAlias = "stripe", IsTestMode = true });
            var payController = new PaymentProvidersApiController(
                payManagerMock.Object,
                Options.Create(new MerchelloSettings()),
                Mock.Of<IMediaService>(),
                new MediaUrlGeneratorCollection(() => []),
                storeContext: defaultStoreContext,
                permissionEvaluator: permissionEvaluator,
                backOfficeSecurityAccessor: accessor,
                multiStoreService: multiStoreService);
            AssignControllerUser(payController, principal);

            (await payController.CreateProviderSetting(new CreatePaymentProviderDto { ProviderAlias = "stripe" })).ShouldBeOfType<ForbidResult>(label);
            (await payController.UpdateProviderSetting(globalId, new UpdatePaymentProviderDto { DisplayName = "Hijack" })).ShouldBeOfType<ForbidResult>(label);
            (await payController.DeleteProviderSetting(globalId)).ShouldBeOfType<ForbidResult>(label);
            (await payController.ToggleProvider(globalId, new TogglePaymentProviderDto { IsEnabled = false })).ShouldBeOfType<ForbidResult>(label);
            (await payController.ReorderProviders(new ReorderPaymentProvidersDto { OrderedIds = [globalId] })).ShouldBeOfType<ForbidResult>(label);
            (await payController.UpdateMethodSetting(globalId, "cards", new UpdatePaymentMethodSettingDto { IsEnabled = false })).ShouldBeOfType<ForbidResult>(label);
            (await payController.ReorderMethods(globalId, ["cards"])).ShouldBeOfType<ForbidResult>(label);
            (await payController.TestProvider(globalId, new TestPaymentProviderDto { Amount = 10m })).ShouldBeOfType<ForbidResult>(label);

            payManagerMock.Verify(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()), Times.Never);
            payManagerMock.Verify(m => m.DeleteProviderSettingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

            // 2. ShippingProvidersApiController (all 5 CRUD mutations + TestProvider)
            var shipProviderMock = new Mock<IShippingProvider>();
            shipProviderMock.SetupGet(p => p.Metadata).Returns(new ShippingProviderMetadata { Key = "ups", DisplayName = "UPS" });
            var shipManagerMock = new Mock<IShippingProviderManager>();
            shipManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new RegisteredShippingProvider(shipProviderMock.Object, new ShippingProviderConfiguration { Id = globalId, StoreId = null, ProviderKey = "ups" })]);
            var shipController = new ShippingProvidersApiController(
                shipManagerMock.Object,
                Mock.Of<IWarehouseService>(),
                Mock.Of<IShippingOptionService>(),
                Options.Create(new MerchelloSettings()),
                storeContext: defaultStoreContext,
                permissionEvaluator: permissionEvaluator,
                backOfficeSecurityAccessor: accessor,
                multiStoreService: multiStoreService);
            AssignControllerUser(shipController, principal);

            (await shipController.CreateProviderConfiguration(new CreateShippingProviderDto { ProviderKey = "ups" })).ShouldBeOfType<ForbidResult>(label);
            (await shipController.UpdateProviderConfiguration(globalId, new UpdateShippingProviderDto { DisplayName = "Hijack" })).ShouldBeOfType<ForbidResult>(label);
            (await shipController.DeleteProviderConfiguration(globalId)).ShouldBeOfType<ForbidResult>(label);
            (await shipController.ToggleProvider(globalId, new ToggleShippingProviderDto { IsEnabled = false })).ShouldBeOfType<ForbidResult>(label);
            (await shipController.ReorderProviders(new ReorderShippingProvidersDto { OrderedIds = [globalId] })).ShouldBeOfType<ForbidResult>(label);
            (await shipController.TestProvider(globalId, new TestShippingProviderDto { WarehouseId = Guid.NewGuid(), CountryCode = "US" })).ShouldBeOfType<ForbidResult>(label);
            shipManagerMock.Verify(m => m.SaveConfigurationAsync(It.IsAny<ShippingProviderConfiguration>(), It.IsAny<CancellationToken>()), Times.Never);
            shipManagerMock.Verify(m => m.DeleteConfigurationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

            // 3. TaxProvidersApiController (Activate + SaveSettings + TestProvider)
            var taxProviderMock = new Mock<ITaxProvider>();
            taxProviderMock.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("manual", "Manual", "icon", "desc", false, false));
            var taxManagerMock = new Mock<ITaxProviderManager>();
            taxManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new RegisteredTaxProvider(taxProviderMock.Object, new TaxProviderSetting { ProviderKey = "manual", StoreId = null, IsEnabled = true }, null)]);
            var taxController = new TaxProvidersApiController(
                taxManagerMock.Object,
                defaultStoreContext,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(taxController, principal);

            (await taxController.ActivateProvider("manual")).ShouldBeOfType<ForbidResult>(label);
            (await taxController.SaveProviderSettings("manual", new SaveTaxProviderSettingsDto { Configuration = new Dictionary<string, string>() })).ShouldBeOfType<ForbidResult>(label);
            (await taxController.TestProvider("manual")).ShouldBeOfType<ForbidResult>(label);
            taxManagerMock.Verify(m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            taxManagerMock.Verify(m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);

            // 4. FulfilmentProvidersApiController (all 4 CRUD mutations + TestProvider)
            var fulfProviderMock = new Mock<IFulfilmentProvider>();
            fulfProviderMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob" });
            var fulfManagerMock = new Mock<IFulfilmentProviderManager>();
            fulfManagerMock.Setup(m => m.GetConfiguredProviderAsync(globalId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredFulfilmentProvider(fulfProviderMock.Object, new FulfilmentProviderConfiguration { Id = globalId, StoreId = null, ProviderKey = "shipbob" }));
            var fulfController = new FulfilmentProvidersApiController(
                fulfManagerMock.Object,
                Mock.Of<IFulfilmentService>(),
                Mock.Of<IFulfilmentSyncService>(),
                defaultStoreContext,
                authorizationService: null,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(fulfController, principal);

            (await fulfController.CreateProviderConfiguration(new CreateFulfilmentProviderDto { ProviderKey = "shipbob" })).ShouldBeOfType<ForbidResult>(label);
            (await fulfController.UpdateProviderConfiguration(globalId, new UpdateFulfilmentProviderDto { DisplayName = "Hijack" })).ShouldBeOfType<ForbidResult>(label);
            (await fulfController.DeleteProviderConfiguration(globalId)).ShouldBeOfType<ForbidResult>(label);
            (await fulfController.ToggleProvider(globalId, new ToggleFulfilmentProviderDto { IsEnabled = false })).ShouldBeOfType<ForbidResult>(label);
            (await fulfController.TestProvider(globalId)).ShouldBeOfType<ForbidResult>(label);
            fulfManagerMock.Verify(m => m.SaveConfigurationAsync(It.IsAny<FulfilmentProviderConfiguration>(), It.IsAny<CancellationToken>()), Times.Never);
            fulfManagerMock.Verify(m => m.DeleteConfigurationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

            // 5. ExchangeRateProvidersApiController (Activate + SaveSettings + Test + Refresh)
            var fxProviderMock = new Mock<IExchangeRateProvider>();
            fxProviderMock.SetupGet(p => p.Metadata).Returns(new ExchangeRateProviderMetadata("frankfurter", "Frankfurter", "icon", "desc", false, []));
            var fxReg = new RegisteredExchangeRateProvider(fxProviderMock.Object, new ExchangeRateProviderSetting { ProviderKey = "frankfurter", StoreId = null, IsEnabled = true });
            var fxManagerMock = new Mock<IExchangeRateProviderManager>();
            fxManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([fxReg]);
            fxManagerMock.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(fxReg);
            var fxController = new ExchangeRateProvidersApiController(
                fxManagerMock.Object,
                Mock.Of<IExchangeRateCache>(),
                Options.Create(new MerchelloSettings()),
                storeContext: defaultStoreContext,
                permissionEvaluator: permissionEvaluator,
                backOfficeSecurityAccessor: accessor,
                multiStoreService: multiStoreService);
            AssignControllerUser(fxController, principal);

            (await fxController.ActivateProvider("frankfurter")).ShouldBeOfType<ForbidResult>(label);
            (await fxController.SaveProviderSettings("frankfurter", new SaveExchangeRateProviderSettingsDto { Configuration = new Dictionary<string, string>() })).ShouldBeOfType<ForbidResult>(label);
            (await fxController.TestProvider("frankfurter")).ShouldBeOfType<ForbidResult>(label);
            (await fxController.RefreshRates()).ShouldBeOfType<ForbidResult>(label);

            // 6. AddressLookupProvidersApiController (Activate + Deactivate + SaveSettings + Test)
            var addrProviderMock = new Mock<IAddressLookupProvider>();
            addrProviderMock.SetupGet(p => p.Metadata).Returns(new AddressLookupProviderMetadata("getaddress", "getAddress", "icon", "desc", false, ["GB"]));
            var addrManagerMock = new Mock<IAddressLookupProviderManager>();
            addrManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new RegisteredAddressLookupProvider(addrProviderMock.Object, new AddressLookupProviderSetting { ProviderKey = "getaddress", StoreId = null, IsEnabled = true })]);
            var addrController = new AddressLookupProvidersApiController(
                addrManagerMock.Object,
                defaultStoreContext,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(addrController, principal);

            (await addrController.ActivateProvider("getaddress")).ShouldBeOfType<ForbidResult>(label);
            (await addrController.DeactivateProviders()).ShouldBeOfType<ForbidResult>(label);
            (await addrController.SaveProviderSettings("getaddress", new SaveAddressLookupProviderSettingsDto { Configuration = new Dictionary<string, string>() })).ShouldBeOfType<ForbidResult>(label);
            (await addrController.TestProvider("getaddress")).ShouldBeOfType<ForbidResult>(label);

            // 7. ReviewProvidersApiController (Activate + SaveSettings + Test)
            var revProviderMock = new Mock<IReviewProvider>();
            revProviderMock.SetupGet(p => p.Metadata).Returns(new ReviewProviderMetadata { Alias = "trustpilot", DisplayName = "Trustpilot" });
            var revManagerMock = new Mock<IReviewProviderManager>();
            revManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new RegisteredReviewProvider(revProviderMock.Object, new ReviewProviderSetting { ProviderKey = "trustpilot", StoreId = null, IsEnabled = true }, null)]);
            var revController = new ReviewProvidersApiController(
                revManagerMock.Object,
                defaultStoreContext,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(revController, principal);

            (await revController.ActivateProvider("trustpilot")).ShouldBeOfType<ForbidResult>(label);
            (await revController.SaveProviderSettings("trustpilot", new SaveReviewProviderSettingsDto { Configuration = new Dictionary<string, string>() })).ShouldBeOfType<ForbidResult>(label);
            (await revController.TestProvider("trustpilot")).ShouldBeOfType<ForbidResult>(label);
        }

        // Unrestricted All-Stores API key IS allowed to mutate Global tax provider
        var allowedTaxProviderMock = new Mock<ITaxProvider>();
        allowedTaxProviderMock.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("manual", "Manual", "icon", "desc", false, false));
        var allowedTaxManager = new Mock<ITaxProviderManager>();
        allowedTaxManager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredTaxProvider(allowedTaxProviderMock.Object, new TaxProviderSetting { ProviderKey = "manual", StoreId = null }, null)]);
        allowedTaxManager.Setup(m => m.SetActiveProviderAsync("manual", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var unrestrictedController = new TaxProvidersApiController(
            allowedTaxManager.Object,
            defaultStoreContext,
            permissionEvaluator,
            backOfficeSecurityAccessor: null,
            multiStoreService);
        AssignControllerUser(unrestrictedController, unrestrictedApiKeyPrincipal);
        (await unrestrictedController.ActivateProvider("manual")).ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task S02_02_S08_03_PartialAllStoresUserWithDefaultStoreAccess_BlockedByMiddlewareAndControllers()
    {
        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (defaultStore, _, _) = await CreateThreeStoresAsync(defaultGroupKey, storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();
        // Partial-access user has Default Store + Store B, explicitly excluded from Store C!
        var partialUser = CreateBackOfficeUser(
            "store-ab-manager",
            isAdmin: false,
            groupKeys: [defaultGroupKey, storeBGroupKey],
            permissions: [MerchelloPermissions.Providers.Manage]);
        var partialAccessor = CreateBackOfficeAccessor(partialUser);

        foreach (var path in new[]
        {
            "/umbraco/api/v1/payment-providers/reorder",
            "/umbraco/api/v1/shipping-providers/reorder",
            "/umbraco/api/v1/tax-providers/manual/activate",
            "/umbraco/api/v1/fulfilment-providers",
            "/umbraco/api/v1/exchange-rate-providers/frankfurter/settings",
            "/umbraco/api/v1/address-lookup-providers/deactivate",
            "/umbraco/api/v1/review-providers/trustpilot/activate"
        })
        {
            var nextCalled = false;
            var middleware = new MerchelloStoreContextMiddleware(
                _ => { nextCalled = true; return Task.CompletedTask; },
                NullLogger<MerchelloStoreContextMiddleware>.Instance);

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = HttpMethods.Put;
            httpContext.Request.Path = path;
            httpContext.Request.Headers["X-Merchello-Store"] = "all";

            await middleware.InvokeAsync(
                httpContext,
                new StoreContext(),
                multiStoreService,
                permissionEvaluator,
                partialAccessor,
                Mock.Of<IUmbracoContextAccessor>());

            nextCalled.ShouldBeFalse($"Middleware should block partial All-Stores user on {path}");
            httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        }

        // Controller defense-in-depth under IsAllStoresScope = true
        var allStoresContext = new StoreContext();
        allStoresContext.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true, isAllStoresScope: true);

        var payController = new PaymentProvidersApiController(
            Mock.Of<IPaymentProviderManager>(),
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            storeContext: allStoresContext,
            permissionEvaluator: permissionEvaluator,
            backOfficeSecurityAccessor: partialAccessor,
            multiStoreService: multiStoreService);

        (await payController.UpdateProviderSetting(Guid.NewGuid(), new UpdatePaymentProviderDto { DisplayName = "X" }))
            .ShouldBeOfType<ForbidResult>();
        (await payController.DeleteProviderSetting(Guid.NewGuid()))
            .ShouldBeOfType<ForbidResult>();
    }

    [Fact]
    public async Task S09_01_GlobalCatalogEndpoints_BlockStoreRestrictedUserAndPinnedApiKey_AllowAdminAndAllStores()
    {
        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (defaultStore, _, _) = await CreateThreeStoresAsync(defaultGroupKey, storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();

        var storeAOnlyUser = CreateBackOfficeUser(
            "store-a-catalog",
            isAdmin: false,
            groupKeys: [defaultGroupKey],
            permissions: [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Catalog.Write, MerchelloPermissions.Catalog.Delete]);
        var allStoresUser = CreateBackOfficeUser(
            "all-stores-catalog",
            isAdmin: false,
            groupKeys: [defaultGroupKey, storeBGroupKey, storeCGroupKey],
            permissions: [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Catalog.Write, MerchelloPermissions.Catalog.Delete]);
        var adminUser = CreateBackOfficeUser(
            "admin-catalog",
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: MerchelloPermissions.All.ToArray());

        var pinnedApiKeyPrincipal = CreateApiKeyPrincipal(pinnedStoreId: defaultStore.Id);
        var unrestrictedApiKeyPrincipal = CreateApiKeyPrincipal(pinnedStoreId: null);

        var productTypeService = _fixture.GetService<IProductTypeService>();
        var productCollectionService = _fixture.GetService<IProductCollectionService>();
        var productFilterService = CreateProductFilterService();
        var smartCollectionService = _fixture.GetService<ISmartCollectionService>();

        // Seed one of each global entity so IDs exist
        var seededType = (await productTypeService.CreateProductType("Seed Type")).ResultObject!;
        var localizationService = _fixture.GetService<ICatalogLocalizationService>();
        var seededCollection = (await productCollectionService.CreateProductCollection("Seed Collection")).ResultObject!;
        var seededGroup = (await productFilterService.CreateFilterGroup("Seed Group")).ResultObject!;
        var seededFilter = (await productFilterService.CreateFilter(new Core.Products.Services.Parameters.CreateFilterParameters
        {
            FilterGroupId = seededGroup.Id,
            Name = "Seed Filter"
        })).ResultObject!;

        foreach (var (label, principal, accessor) in new (string, ClaimsPrincipal?, IBackOfficeSecurityAccessor?)[]
        {
            ("StoreAOnlyHuman", null, CreateBackOfficeAccessor(storeAOnlyUser)),
            ("StoreAPinnedApiKey", pinnedApiKeyPrincipal, CreateBackOfficeAccessor(adminUser))
        })
        {
            var productsController = new ProductsApiController(
                _fixture.GetService<IProductService>(),
                productTypeService,
                productCollectionService,
                Mock.Of<IGoogleShoppingCategoryService>(),
                _fixture.GetService<IShippingService>(),
                Mock.Of<IContentTypeService>(),
                Mock.Of<IDataTypeService>(),
                Options.Create(new MerchelloSettings()),
                permissionEvaluator: permissionEvaluator,
                backOfficeSecurityAccessor: accessor,
                smartCollectionService: smartCollectionService,
                multiStoreService: multiStoreService);
            AssignControllerUser(productsController, principal);

            (await productsController.CreateProductType(new CreateProductTypeDto { Name = "Blocked" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.UpdateProductType(seededType.Id, new UpdateProductTypeDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.DeleteProductType(seededType.Id, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.CreateProductCollection(new CreateProductCollectionDto { Name = "Blocked" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.UpdateProductCollection(seededCollection.Id, new UpdateProductCollectionDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.DeleteProductCollection(seededCollection.Id, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await productsController.RefreshSmartCollection(seededCollection.Id, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);

            var filtersController = new FiltersApiController(
                productFilterService,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(filtersController, principal);

            (await filtersController.CreateFilterGroup(new CreateFilterGroupDto { Name = "Blocked" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.UpdateFilterGroup(seededGroup.Id, new UpdateFilterGroupDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.DeleteFilterGroup(seededGroup.Id, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.ReorderFilterGroups([seededGroup.Id], CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.CreateFilter(seededGroup.Id, new CreateFilterDto { Name = "Blocked" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.UpdateFilter(seededFilter.Id, new UpdateFilterDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.DeleteFilter(seededFilter.Id, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await filtersController.ReorderFilters(seededGroup.Id, [seededFilter.Id], CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);

            var localizationController = new LocalizationApiController(
                localizationService,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(localizationController, principal);

            (await localizationController.SaveCollectionTranslation(seededCollection.Id, "en-GB", new SimpleEntityTranslationDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
            (await localizationController.SaveFilterTranslation(seededFilter.Id, "en-GB", new SimpleEntityTranslationDto { Name = "Hijack" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>(label);
        }

        // Verify Admin, All-Stores human user, and Unrestricted All-Stores API key are ALLOWED
        foreach (var (principal, accessor, suffix) in new (ClaimsPrincipal?, IBackOfficeSecurityAccessor?, string)[]
        {
            (null, CreateBackOfficeAccessor(adminUser), "Admin"),
            (null, CreateBackOfficeAccessor(allStoresUser), "AllStores"),
            (unrestrictedApiKeyPrincipal, null, "UnrestrictedKey")
        })
        {
            var productsController = new ProductsApiController(
                _fixture.GetService<IProductService>(),
                productTypeService,
                productCollectionService,
                Mock.Of<IGoogleShoppingCategoryService>(),
                _fixture.GetService<IShippingService>(),
                Mock.Of<IContentTypeService>(),
                Mock.Of<IDataTypeService>(),
                Options.Create(new MerchelloSettings()),
                permissionEvaluator: permissionEvaluator,
                backOfficeSecurityAccessor: accessor,
                smartCollectionService: smartCollectionService,
                multiStoreService: multiStoreService);
            AssignControllerUser(productsController, principal);

            (await productsController.CreateProductType(new CreateProductTypeDto { Name = $"AllowedType-{suffix}" }, CancellationToken.None))
                .ShouldBeOfType<OkObjectResult>();

            var filtersController = new FiltersApiController(
                productFilterService,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(filtersController, principal);

            (await filtersController.CreateFilterGroup(new CreateFilterGroupDto { Name = $"AllowedGroup-{suffix}" }, CancellationToken.None))
                .ShouldBeOfType<CreatedResult>();

            var localizationController = new LocalizationApiController(
                localizationService,
                permissionEvaluator,
                accessor,
                multiStoreService);
            AssignControllerUser(localizationController, principal);

            (await localizationController.SaveCollectionTranslation(seededCollection.Id, "en-GB", new SimpleEntityTranslationDto { Name = $"Allowed-{suffix}" }, CancellationToken.None))
                .ShouldBeOfType<OkObjectResult>();
            (await localizationController.SaveFilterTranslation(seededFilter.Id, "en-GB", new SimpleEntityTranslationDto { Name = $"Allowed-{suffix}" }, CancellationToken.None))
                .ShouldBeOfType<OkObjectResult>();
        }
    }

    [Fact]
    public async Task XB_04_S11_03_McpAndCopilotGlobalProposals_EnforceGlobalAuthAdminGateAndCopilotPolicy()
    {
        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var storeCGroupKey = Guid.NewGuid();
        var (defaultStore, storeB, _) = await CreateThreeStoresAsync(defaultGroupKey, storeBGroupKey, storeCGroupKey);

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = CreatePermissionEvaluator();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var defaultOnlyUser = CreateBackOfficeUser(
            "default-only-mcp",
            isAdmin: false,
            groupKeys: [defaultGroupKey],
            permissions: MerchelloPermissions.All.ToArray());
        var storeBOnlyUser = CreateBackOfficeUser(
            "store-b-only-mcp",
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: MerchelloPermissions.All.ToArray());
        var adminUser = CreateBackOfficeUser(
            "admin-mcp",
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: MerchelloPermissions.All.ToArray());

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(defaultOnlyUser.Key)).ReturnsAsync(defaultOnlyUser);
        userServiceMock.Setup(u => u.GetAsync(storeBOnlyUser.Key)).ReturnsAsync(storeBOnlyUser);
        userServiceMock.Setup(u => u.GetAsync(adminUser.Key)).ReturnsAsync(adminUser);

        var mcpEnabled = false;
        var allowWriteProposals = false;
        var allowCopilotWriteProposals = false;

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                Mcp = new MerchelloStoreMcpSettings
                {
                    Enabled = mcpEnabled,
                    AllowWriteProposals = allowWriteProposals
                }
            });

        var mcpOptsMock = new Mock<IOptionsMonitor<McpOptions>>();
        mcpOptsMock.Setup(o => o.CurrentValue).Returns(() => new McpOptions
        {
            AllowEnable = true,
            AllowCopilotWriteProposals = allowCopilotWriteProposals
        });

        // Wire a fake Stripe provider in an isolated SP for ProviderHandoffProposalHandler
        var savedSettings = new List<PaymentProviderSetting>();
        var stripeProviderMock = new Mock<IPaymentProvider>();
        stripeProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        stripeProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "publishableKey", Label = "Publishable Key", FieldType = ConfigurationFieldType.Text, IsRequired = true, IsSensitive = false },
                new ProviderConfigurationField { Key = "secretKey", Label = "Secret Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }
            ]);
        var payManagerMock = new Mock<IPaymentProviderManager>();
        payManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(stripeProviderMock.Object, null));
        payManagerMock.Setup(m => m.GetProviderSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => savedSettings.ToList());
        payManagerMock.Setup(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentProviderSetting s, CancellationToken _) =>
            {
                savedSettings.Add(s);
                return new CrudResult<PaymentProviderSetting> { ResultObject = s };
            });

        var sc = new ServiceCollection();
        sc.AddSingleton(payManagerMock.Object);
        sc.AddSingleton<IProviderSettingsProtector>(new PassthroughProviderSettingsProtector());
        sc.AddSingleton(storeContext);
        await using var handoffSp = sc.BuildServiceProvider();

        var storeSetupMock = new Mock<IStoreSetupService>();
        storeSetupMock.Setup(s => s.GetSetupStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreSetupStatusDto
            {
                SetupCompleted = false,
                StoreMode = "simple",
                StoreName = "Default",
                StoreCurrencyCode = "USD",
                DefaultShippingCountry = "US"
            });

        var supplierService = new SupplierService(
            scopeProvider,
            new SupplierFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SupplierService>.Instance);
        var productFilterService = CreateProductFilterService();

        var handlers = new IMcpProposalHandler[]
        {
            new ProviderHandoffProposalHandler(new McpProviderInspectorService(handoffSp), handoffSp),
            new StoreSetupProposalHandler(storeSetupMock.Object, _fixture.GetService<IWarehouseService>(), storeContext),
            new TaxSetupProposalHandler(_fixture.GetService<ITaxService>(), Mock.Of<ITaxProviderManager>(), permissionEvaluator),
            new WarehouseAndShippingSetupProposalHandler(
                _fixture.GetService<IMerchelloStoreSettingsService>(),
                supplierService,
                _fixture.GetService<IWarehouseService>(),
                _fixture.GetService<IShippingOptionService>()),
            new ManageCollectionProposalHandler(_fixture.GetService<IProductCollectionService>()),
            new ManageFilterGroupProposalHandler(productFilterService),
            new ManageProductTypeProposalHandler(_fixture.GetService<IProductTypeService>())
        };

        var proposalService = new McpProposalService(
            scopeProvider,
            new McpActionProposalFactory(),
            handlers,
            storeSettingsMock.Object,
            permissionEvaluator,
            new McpAuditService(scopeProvider, new AuditTrailEntryFactory(), NullLogger<McpAuditService>.Instance),
            mcpOptsMock.Object,
            NullLogger<McpProposalService>.Instance,
            storeContext,
            multiStoreService,
            userServiceMock.Object);

        // 1. Copilot MUST respect Mcp.Enabled = false when AllowCopilotWriteProposals = false (default)
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var disabledCopilot = await proposalService.StageAsync(
                McpActionKind.ProviderHandoff,
                new McpProposalStageContext
                {
                    CredentialKind = "copilot",
                    CredentialId = adminUser.Key.ToString("D"),
                    UserKey = adminUser.Key,
                    UserName = adminUser.Username,
                    BaseUrl = "https://shop.example",
                    CurrentUser = adminUser
                },
                JsonDocument.Parse("""{"category":"payment","alias":"stripe","configuration":{"publishableKey":"pk_test_1"}}""").RootElement);

            disabledCopilot.Success.ShouldBeFalse();
            disabledCopilot.Messages.ShouldContain(m => m.Message!.Contains("disabled", StringComparison.OrdinalIgnoreCase));
        }

        // 2. Enable explicit Copilot opt-in (AllowCopilotWriteProposals = true) with Mcp.Enabled = false:
        //    Default-Store-only user MUST still be blocked from staging OR completing a Global ProviderHandoff!
        allowCopilotWriteProposals = true;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var blockedStage = await proposalService.StageAsync(
                McpActionKind.ProviderHandoff,
                new McpProposalStageContext
                {
                    CredentialKind = "copilot",
                    CredentialId = defaultOnlyUser.Key.ToString("D"),
                    UserKey = defaultOnlyUser.Key,
                    UserName = defaultOnlyUser.Username,
                    BaseUrl = "https://shop.example",
                    CurrentUser = defaultOnlyUser
                },
                JsonDocument.Parse("""{"category":"payment","alias":"stripe","configuration":{"publishableKey":"pk_test_1"}}""").RootElement);
            blockedStage.Success.ShouldBeFalse();

            // Even if an Admin staged a Default-Store handoff, Default-Store-only user MUST receive 403 on CompleteProviderHandoffAsync!
            var adminStagedHandoff = await proposalService.StageAsync(
                McpActionKind.ProviderHandoff,
                new McpProposalStageContext
                {
                    CredentialKind = "copilot",
                    CredentialId = adminUser.Key.ToString("D"),
                    UserKey = adminUser.Key,
                    UserName = adminUser.Username,
                    BaseUrl = "https://shop.example",
                    CurrentUser = adminUser
                },
                JsonDocument.Parse("""{"category":"payment","alias":"stripe","configuration":{"publishableKey":"pk_test_1"}}""").RootElement);
            adminStagedHandoff.Success.ShouldBeTrue(adminStagedHandoff.Messages.FirstOrDefault()?.Message);

            var forbiddenHandoff = await proposalService.CompleteProviderHandoffAsync(
                adminStagedHandoff.ResultObject!.Id,
                new CompleteProviderHandoffDto
                {
                    TypedConfirmation = "SAVE PROVIDER",
                    SecretFields = new Dictionary<string, string> { ["secretKey"] = "sk_test_hijack_1234567890" }
                },
                defaultOnlyUser,
                "https://shop.example");
            forbiddenHandoff.Succeeded.ShouldBeFalse();
            forbiddenHandoff.StatusCode.ShouldBe(403);
            forbiddenHandoff.ErrorCode.ShouldBe("forbidden");
            savedSettings.ShouldBeEmpty();
        }

        // 3. Store-B-only user CAN stage & complete a Store-B-scoped Stripe override handoff (does not touch Global)
        mcpEnabled = true;
        allowWriteProposals = true;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var storeBStage = await proposalService.StageAsync(
                McpActionKind.ProviderHandoff,
                new McpProposalStageContext
                {
                    CredentialKind = "oauth",
                    CredentialId = "tok-b",
                    UserKey = storeBOnlyUser.Key,
                    UserName = storeBOnlyUser.Username,
                    BaseUrl = "https://shop.example"
                },
                JsonDocument.Parse("""{"category":"payment","alias":"stripe","configuration":{"publishableKey":"pk_test_storeb"}}""").RootElement);
            storeBStage.Success.ShouldBeTrue(storeBStage.Messages.FirstOrDefault()?.Message);

            var storeBComplete = await proposalService.CompleteProviderHandoffAsync(
                storeBStage.ResultObject!.Id,
                new CompleteProviderHandoffDto
                {
                    TypedConfirmation = "SAVE PROVIDER",
                    SecretFields = new Dictionary<string, string> { ["secretKey"] = "sk_test_storeb_1234567890" }
                },
                storeBOnlyUser,
                "https://shop.example");
            storeBComplete.Succeeded.ShouldBeTrue(storeBComplete.ErrorMessage);
        }

        // 4. Non-admin user MUST receive 403 on StoreSetupProposalHandler (both Stage and Execute)
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var setupArgs = JsonDocument.Parse("""
            {
                "storeMode": "simple",
                "storeName": "Test Shop",
                "storeCurrencyCode": "USD",
                "defaultShippingCountry": "US",
                "configureTax": true,
                "taxRate": 10
            }
            """).RootElement;

            var nonAdminStageSetup = await proposalService.StageAsync(
                McpActionKind.StoreSetup,
                new McpProposalStageContext
                {
                    CredentialKind = "oauth",
                    CredentialId = "tok-a",
                    UserKey = defaultOnlyUser.Key,
                    UserName = defaultOnlyUser.Username,
                    BaseUrl = "https://shop.example"
                },
                setupArgs);
            nonAdminStageSetup.Success.ShouldBeFalse();

            var adminStagedSetup = await proposalService.StageAsync(
                McpActionKind.StoreSetup,
                new McpProposalStageContext
                {
                    CredentialKind = "oauth",
                    CredentialId = "tok-admin",
                    UserKey = adminUser.Key,
                    UserName = adminUser.Username,
                    BaseUrl = "https://shop.example"
                },
                setupArgs);
            adminStagedSetup.Success.ShouldBeTrue(adminStagedSetup.Messages.FirstOrDefault()?.Message);

            var nonAdminExecSetup = await proposalService.ExecuteAsync(
                adminStagedSetup.ResultObject!.Id,
                "APPLY SETUP",
                defaultOnlyUser,
                "https://shop.example");
            nonAdminExecSetup.Succeeded.ShouldBeFalse();
            nonAdminExecSetup.StatusCode.ShouldBe(403);
            nonAdminExecSetup.ErrorCode.ShouldBe("forbidden");
        }

        // 5. Store-B-only user MUST receive 403 on ALL 5 global domain handlers:
        //    TaxSetup (taxGroups), WarehouseAndShippingSetup (supplier), ManageCollection, ManageFilterGroup, ManageProductType
        var globalProposals = new (McpActionKind Kind, string ArgsJson, string? Confirm)[]
        {
            (McpActionKind.TaxSetup, """{"taxGroups":[{"name":"Hijack VAT","taxPercentage":0}]}""", "APPLY TAX"),
            (McpActionKind.WarehouseAndShippingSetup, """{"supplier":{"name":"Hijack Supplier","contactEmail":"evil@example.com"}}""", "APPLY SHIPPING"),
            (McpActionKind.ManageCollection, """{"name":"Hijack Collection"}""", null),
            (McpActionKind.ManageFilterGroup, """{"name":"Hijack Filter Group"}""", null),
            (McpActionKind.ManageProductType, """{"name":"Hijack Type"}""", null)
        };

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            foreach (var (kind, argsJson, confirm) in globalProposals)
            {
                var doc = JsonDocument.Parse(argsJson);

                // Blocked at StageAsync
                var blockedStage = await proposalService.StageAsync(
                    kind,
                    new McpProposalStageContext
                    {
                        CredentialKind = "oauth",
                        CredentialId = "tok-b",
                        UserKey = storeBOnlyUser.Key,
                        UserName = storeBOnlyUser.Username,
                        BaseUrl = "https://shop.example"
                    },
                    doc.RootElement);
                blockedStage.Success.ShouldBeFalse($"{kind} stage should be blocked for Store-B-only user");

                // Even if staged by Admin under Store B, Store-B-only user MUST get 403 at ExecuteAsync!
                var adminStaged = await proposalService.StageAsync(
                    kind,
                    new McpProposalStageContext
                    {
                        CredentialKind = "oauth",
                        CredentialId = "tok-admin",
                        UserKey = adminUser.Key,
                        UserName = adminUser.Username,
                        BaseUrl = "https://shop.example"
                    },
                    doc.RootElement);
                adminStaged.Success.ShouldBeTrue($"{kind} admin stage failed: {adminStaged.Messages.FirstOrDefault()?.Message}");

                var blockedExec = await proposalService.ExecuteAsync(
                    adminStaged.ResultObject!.Id,
                    confirm,
                    storeBOnlyUser,
                    "https://shop.example");
                blockedExec.Succeeded.ShouldBeFalse($"{kind} execute should be forbidden for Store-B-only user");
                blockedExec.StatusCode.ShouldBe(403);
                blockedExec.ErrorCode.ShouldBe("forbidden");
            }
        }

        // 6. Merchello.AI StageProviderHandoffTool & StageStoreSetupTool enforce global & admin gates directly
        var aiServices = new ServiceCollection();
        aiServices.AddScoped<IStoreContext>(_ =>
        {
            var ctx = new StoreContext();
            ctx.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true);
            return ctx;
        });
        aiServices.AddScoped<IMerchelloMultiStoreService>(_ => multiStoreService);
        aiServices.AddScoped<IMerchelloPermissionEvaluator>(_ => permissionEvaluator);
        aiServices.AddScoped<IBackOfficeSecurityAccessor>(_ => CreateBackOfficeAccessor(defaultOnlyUser));
        aiServices.AddScoped<IMerchelloAIToolAuthorizer, MerchelloAIToolAuthorizer>();
        aiServices.AddScoped<IMcpProposalService>(_ => proposalService);
        await using var aiProvider = aiServices.BuildServiceProvider();
        var aiScopeFactory = aiProvider.GetRequiredService<IServiceScopeFactory>();

        var handoffToolRes = JsonSerializer.Serialize(await ((IAITool)new StageProviderHandoffTool(aiScopeFactory))
            .ExecuteAsync(new StageProviderHandoffArgs("payment", "stripe"), CancellationToken.None));
        handoffToolRes.ShouldContain("error", Case.Insensitive);

        var setupToolRes = JsonSerializer.Serialize(await ((IAITool)new StageStoreSetupTool(aiScopeFactory))
            .ExecuteAsync(new StageStoreSetupArgs("Hijack", "USD", "US"), CancellationToken.None));
        setupToolRes.ShouldContain("error", Case.Insensitive);

        // 7. McpGlobalProviderScopeGuard ALSO blocks Default-Store-only MCP users from testing Global providers in multi-store mode
        var globalStripeSetting = new PaymentProviderSetting { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "stripe", IsEnabled = true, IsTestMode = true };
        var testPayManagerMock = new Mock<IPaymentProviderManager>();
        testPayManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(stripeProviderMock.Object, globalStripeSetting));

        var defaultCtx = new StoreContext();
        defaultCtx.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true);
        var testTool = new TestPaymentProviderMcpTool(
            testPayManagerMock.Object,
            storeSettingsMock.Object,
            defaultCtx,
            multiStoreService,
            userServiceMock.Object,
            permissionEvaluator);
        var defaultExecCtx = new McpToolExecutionContext
        {
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "oauth",
                CredentialId = "tok-default",
                CredentialPrefix = "mch_live",
                UserKey = defaultOnlyUser.Key,
                UserName = defaultOnlyUser.Username,
                GrantedScopes = new HashSet<string>([McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
                EffectiveScopes = new HashSet<string>([McpScopes.ProvidersStage], StringComparer.OrdinalIgnoreCase),
                EffectivePermissions = new HashSet<string>([MerchelloPermissions.Providers.Manage], StringComparer.OrdinalIgnoreCase),
                AllowWriteProposals = true
            },
            BaseUrl = "https://shop.example",
            RequestId = "req-default-global-test"
        };
        var blockedGlobalTest = await testTool.ExecuteAsync(defaultExecCtx, JsonDocument.Parse("""{"alias":"stripe"}""").RootElement);
        blockedGlobalTest.IsError.ShouldBeTrue();
        JsonSerializer.Serialize(blockedGlobalTest.Data).ShouldContain("\"forbidden\"");
    }

    private IProductFilterService CreateProductFilterService() =>
        new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            NullLogger<ProductFilterService>.Instance,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<IMerchelloMultiStoreService>());

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator()
    {
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        return new MerchelloPermissionEvaluator(monitor.Object);
    }

    private static IBackOfficeSecurityAccessor CreateBackOfficeAccessor(IUser user)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
    }

    private static ClaimsPrincipal CreateApiKeyPrincipal(Guid? pinnedStoreId)
    {
        var claims = new List<Claim>
        {
            new(CommerceApiKeyClaimTypes.KeyId, Guid.NewGuid().ToString("D")),
            new(CommerceApiKeyClaimTypes.KeyName, "Test Key")
        };
        if (pinnedStoreId.HasValue)
        {
            claims.Add(new Claim(CommerceApiKeyClaimTypes.StoreId, pinnedStoreId.Value.ToString("D")));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, CommerceApiKeyAuthenticationDefaults.AuthenticationScheme));
    }

    private static void AssignControllerUser(ControllerBase controller, ClaimsPrincipal? principal)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = principal ?? new ClaimsPrincipal(new ClaimsIdentity())
            }
        };
    }

    private static IUser CreateBackOfficeUser(
        string name,
        bool isAdmin,
        Guid[] groupKeys,
        string[] permissions)
    {
        var groups = new List<IReadOnlyUserGroup>();
        for (var i = 0; i < groupKeys.Length; i++)
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(groupKeys[i]);
            g.SetupGet(x => x.Alias).Returns(isAdmin ? "admin" : $"group-{i}");
            g.SetupGet(x => x.AllowedSections).Returns([Constants.Sections.Merchello]);
            g.SetupGet(x => x.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
            g.SetupGet(x => x.GranularPermissions).Returns(new HashSet<IGranularPermission>());
            groups.Add(g.Object);
        }

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(name);
        user.SetupGet(u => u.Name).Returns(name);
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }
}
