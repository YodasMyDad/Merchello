using System.Security.Claims;
using Merchello.Authorization.Services;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Email;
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
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB35RefundCapsConfigSyncAndProvidersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB35RefundCapsConfigSyncAndProvidersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private static IUser CreateCappedUser(params string[] capTokens)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("support");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund],
            StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(
            capTokens.Select(t => (IGranularPermission)new MerchelloRefundCapGranularPermission { Permission = t }).ToHashSet());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("support-agent");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    private RefundAuthorizationService CreateRefundAuthService(
        IExchangeRateCache? exchangeRateCacheOverride = null,
        IMerchelloMultiStoreService? multiStoreServiceOverride = null)
    {
        var authOptions = new MerchelloAuthorizationOptions { EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce };
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(authOptions);
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        return new RefundAuthorizationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            evaluator,
            _fixture.GetService<ICurrencyService>(),
            exchangeRateCacheOverride ?? _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            monitor.Object,
            _fixture.GetService<ILogger<RefundAuthorizationService>>(),
            multiStoreService: multiStoreServiceOverride);
    }

    [Theory]
    [InlineData("cap:50,00")]
    [InlineData("cap:-10")]
    [InlineData("cap:abc")]
    [InlineData("cap:100@INVALID")]
    [InlineData("unknown-syntax")]
    public void S02_08_ResolveRefundCapFromGranularPermissions_WhenEntriesPresentButMalformed_FailsClosed(string malformedToken)
    {
        var granular = new IGranularPermission[]
        {
            new MerchelloRefundCapGranularPermission { Permission = malformedToken }
        };

        var cap = MerchelloPermissionEvaluator.ResolveRefundCapFromGranularPermissions(granular);

        cap.IsUnlimited.ShouldBeFalse();
        cap.MaxRefundAmount.ShouldBe(0m);
        cap.EnforcePerInvoiceCumulative.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_08_AuthorizeRefundAsync_WhenExistingForeignRefundCannotConvert_FailsClosedUnderCumulativeCap()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("foreign@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 500m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = null;
        invoice.TotalInStoreCurrency = null;

        // No implied rate anywhere (no invoice rate, no store-currency totals) and a prior refund SMALL enough that
        // any conversion keeps it far under the cap (5 + 10 <= 100): before the fix the unconvertible refund was
        // silently skipped and this refund was ALLOWED; a cumulative cap that cannot price history must deny.
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 500m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = null,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            TransactionId = $"tx-{Guid.NewGuid():N}",
            DateCreated = DateTime.UtcNow
        };
        var unconvertiblePriorRefund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = payment.Id,
            Amount = -5m,
            CurrencyCode = "ZZZ",
            AmountInStoreCurrency = null,
            PaymentType = PaymentType.PartialRefund,
            PaymentSuccess = true,
            TransactionId = $"ref-{Guid.NewGuid():N}",
            DateCreated = DateTime.UtcNow
        };
        invoice.Payments = [payment, unconvertiblePriorRefund];
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var ratesMock = new Mock<IExchangeRateCache>();
        ratesMock.Setup(x => x.GetRateAsync("ZZZ", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var service = CreateRefundAuthService(exchangeRateCacheOverride: ratesMock.Object);
        var user = CreateCappedUser("cap:100|invoice");

        var decision = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 10m
        });

        decision.IsAllowed.ShouldBeFalse();
        decision.DenialReason!.ShouldContain("existing refunds");
    }

    [Fact]
    public async Task S02_08_PaymentsApiController_ProcessRefund_WhenCurrentUserIsNull_ReturnsUnauthorizedAndDoesNotRefund()
    {
        var paymentServiceMock = new Mock<IPaymentService>();
        var refundAuthMock = new Mock<IRefundAuthorizationService>();
        var currentUserMock = new Mock<IMerchelloCurrentUserPermissionService>();
        currentUserMock.Setup(x => x.GetCurrentUser()).Returns((IUser?)null);

        var controller = new PaymentsApiController(
            paymentServiceMock.Object,
            Mock.Of<IInvoiceService>(),
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IPaymentProviderManager>(),
            refundAuthorizationService: refundAuthMock.Object,
            currentUserPermissionService: currentUserMock.Object);

        var result = await controller.ProcessRefund(
            Guid.NewGuid(),
            new ProcessRefundDto { Amount = 10m, Reason = "Test" },
            CancellationToken.None);

        result.ShouldBeOfType<UnauthorizedObjectResult>();
        paymentServiceMock.Verify(x => x.ProcessRefundAsync(It.IsAny<ProcessRefundParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.RecordManualRefundAsync(It.IsAny<RecordManualRefundParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void S02_08_MerchelloCurrentUserPermissionService_FallsBackToAuthorizationHelperWhenBackOfficeSecurityNull()
    {
        var fallbackUser = Mock.Of<IUser>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "editor")], "OpenIddict"));
        var httpContext = new DefaultHttpContext { User = principal };
        var httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

        var authHelperMock = new Mock<IAuthorizationHelper>();
        IUser? outUser = fallbackUser;
        authHelperMock.Setup(x => x.TryGetUmbracoUser(principal, out outUser)).Returns(true);

        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        backOfficeAccessor.SetupGet(x => x.BackOfficeSecurity).Returns((IBackOfficeSecurity?)null);

        var authOptions = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        authOptions.SetupGet(x => x.CurrentValue).Returns(new MerchelloAuthorizationOptions());

        var service = new MerchelloCurrentUserPermissionService(
            backOfficeAccessor.Object,
            Mock.Of<IMerchelloPermissionEvaluator>(),
            Mock.Of<IMerchelloStoreSettingsService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            authOptions.Object,
            Mock.Of<ILogger<MerchelloCurrentUserPermissionService>>(),
            httpContextAccessor,
            authHelperMock.Object);

        service.GetCurrentUser().ShouldBeSameAs(fallbackUser);
    }

    [Fact]
    public async Task XB_10_RefundCap_ConvertsCurrencyAcrossMultiCurrencyStores_AndBlocksEscalation()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("us-buyer@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 1000m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 1000m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = 1000m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            TransactionId = $"tx-{Guid.NewGuid():N}",
            DateCreated = DateTime.UtcNow
        };
        invoice.Payments = [payment];
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var ratesMock = new Mock<IExchangeRateCache>();
        ratesMock.Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.0067m); // 15,000 JPY = $100.50 USD

        var service = CreateRefundAuthService(exchangeRateCacheOverride: ratesMock.Object);
        var jpyCappedUser = CreateCappedUser("cap:15000@JPY|invoice");

        // $500 USD exceeds 15,000 JPY (~$100.50 USD) cap -> MUST be denied
        var blocked = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = jpyCappedUser,
            PaymentId = payment.Id,
            RequestedAmount = 500m
        });
        blocked.IsAllowed.ShouldBeFalse();
        blocked.EffectiveCap.MaxRefundAmount.ShouldBe(100.50m);
        blocked.EffectiveCap.CurrencyCode.ShouldBe("USD");

        // $100 USD is within $100.50 USD converted cap -> allowed
        var allowed = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = jpyCappedUser,
            PaymentId = payment.Id,
            RequestedAmount = 100m
        });
        allowed.IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_09_StoreConfigSyncService_EnforcesCurrencyLockAndValidatesIsoCodes()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStore.GetDefaultStoreAsync())!;

        var cacheMock = new Mock<ICacheService>();
        cacheMock.Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<MerchelloStore>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        static IOptionsMonitor<T> MonitorOf<T>(T value)
        {
            var m = new Mock<IOptionsMonitor<T>>();
            m.SetupGet(x => x.CurrentValue).Returns(value);
            return m.Object;
        }

        var storeSettings = new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            cacheMock.Object,
            MonitorOf(new MerchelloSettings()),
            MonitorOf(new CheckoutSettings()),
            MonitorOf(new AbandonedCheckoutSettings()),
            MonitorOf(new InvoiceReminderSettings()),
            MonitorOf(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            new Mock<IMediaUrlResolver>().Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);

        var configSync = new StoreConfigSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            cacheService: cacheMock.Object);

        // 1. Invalid ISO currency / country codes fail validation before persistence
        var invalidResult = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = new StoreConfigSnapshotDto
            {
                StoreKey = defaultStore.StoreKey,
                StoreSettings = new StoreConfigSettingsSnapshotDto
                {
                    StoreKey = defaultStore.StoreKey,
                    StoreCurrencyCode = "INVALID",
                    DefaultShippingCountry = "USA"
                }
            }
        });
        invalidResult.Success.ShouldBeFalse();
        invalidResult.Messages.ShouldContain(m => m.Message!.Contains("3-letter ISO 4217", StringComparison.OrdinalIgnoreCase));
        invalidResult.Messages.ShouldContain(m => m.Message!.Contains("2-letter ISO country", StringComparison.OrdinalIgnoreCase));

        // 2. Valid currency change when NO invoices exist succeeds and invalidates ExchangeRates + RuntimeSnapshotCache
        await storeSettings.GetRuntimeSettingsAsync();
        storeSettings.TryGetCachedRuntimeSettings().ShouldNotBeNull();

        var initialCurrency = defaultStore.StoreCurrencyCode;
        var targetCurrency = string.Equals(initialCurrency, "GBP", StringComparison.OrdinalIgnoreCase) ? "EUR" : "GBP";
        var targetCountry = targetCurrency == "GBP" ? "GB" : "DE";

        var okResult = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = new StoreConfigSnapshotDto
            {
                StoreKey = defaultStore.StoreKey,
                StoreSettings = new StoreConfigSettingsSnapshotDto
                {
                    StoreKey = defaultStore.StoreKey,
                    StoreCurrencyCode = targetCurrency,
                    DefaultShippingCountry = targetCountry
                }
            }
        });
        okResult.Success.ShouldBeTrue();
        storeSettings.TryGetCachedRuntimeSettings().ShouldBeNull();
        (await storeSettings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe(targetCurrency);
        storeSettings.TryGetCachedRuntimeSettings()!.Merchello.StoreCurrencyCode.ShouldBe(targetCurrency);
        cacheMock.Verify(x => x.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, It.IsAny<CancellationToken>()), Times.Once);
        cacheMock.Verify(x => x.RemoveByTagAsync("protocols", It.IsAny<CancellationToken>()), Times.Once);

        // 3. Once an invoice exists on the store, attempting to change StoreCurrencyCode MUST fail
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("locked@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        invoice.StoreId = defaultStore.Id;
        await builder.SaveChangesAsync();

        var lockedCurrency = targetCurrency == "USD" ? "CAD" : "USD";
        var lockedResult = await configSync.ImportAsync(new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = new StoreConfigSnapshotDto
            {
                StoreKey = defaultStore.StoreKey,
                StoreSettings = new StoreConfigSettingsSnapshotDto
                {
                    StoreKey = defaultStore.StoreKey,
                    StoreCurrencyCode = lockedCurrency,
                    DefaultShippingCountry = "US"
                }
            }
        });
        lockedResult.Success.ShouldBeFalse();
        lockedResult.Messages.ShouldContain(m => m.Message!.Contains("Store currency cannot be changed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task S02_11_SecondaryStoreProviderTogglesAndMethodUpdate_ReturnClonedStoreOverrideInsteadOf404OrGlobal()
    {
        var globalId = Guid.NewGuid();
        var storeOverrideId = Guid.NewGuid();

        // 1. ShippingProvidersApiController.ToggleProvider
        var shippingProviderMock = new Mock<IShippingProvider>();
        var shippingMetadata = new ShippingProviderMetadata
        {
            Key = "fedex",
            DisplayName = "FedEx"
        };
        shippingProviderMock.SetupGet(p => p.Metadata).Returns(shippingMetadata);

        var globalShippingConfig = new ShippingProviderConfiguration { Id = globalId, ProviderKey = "fedex", DisplayName = "FedEx", IsEnabled = false };
        var clonedShippingConfig = new ShippingProviderConfiguration { Id = storeOverrideId, ProviderKey = "fedex", DisplayName = "FedEx", IsEnabled = true };

        var shippingManagerMock = new Mock<IShippingProviderManager>();
        shippingManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredShippingProvider(shippingProviderMock.Object, globalShippingConfig)]);
        shippingManagerMock.Setup(m => m.SetProviderEnabledAsync(globalId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        shippingManagerMock.Setup(m => m.GetProviderAsync("fedex", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredShippingProvider(shippingProviderMock.Object, clonedShippingConfig));

        var shippingController = new ShippingProvidersApiController(
            shippingManagerMock.Object,
            Mock.Of<IWarehouseService>(),
            Mock.Of<IShippingOptionService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());

        var shippingRes = await shippingController.ToggleProvider(globalId, new ToggleShippingProviderDto { IsEnabled = true });
        var shippingOk = shippingRes.ShouldBeOfType<OkObjectResult>();
        var shippingDto = shippingOk.Value.ShouldBeOfType<ShippingProviderConfigurationDto>();
        shippingDto.Id.ShouldBe(storeOverrideId);
        shippingDto.IsEnabled.ShouldBeTrue();

        // 2. FulfilmentProvidersApiController.ToggleProvider
        var fulfilmentProviderMock = new Mock<IFulfilmentProvider>();
        var fulfilmentMetadata = new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob" };
        fulfilmentProviderMock.SetupGet(p => p.Metadata).Returns(fulfilmentMetadata);

        var globalFulfilmentConfig = new FulfilmentProviderConfiguration { Id = globalId, ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = false };
        var clonedFulfilmentConfig = new FulfilmentProviderConfiguration { Id = storeOverrideId, ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = true };

        var fulfilmentManagerMock = new Mock<IFulfilmentProviderManager>();
        fulfilmentManagerMock.Setup(m => m.GetConfiguredProviderAsync(globalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(fulfilmentProviderMock.Object, globalFulfilmentConfig));
        fulfilmentManagerMock.Setup(m => m.SetProviderEnabledAsync(globalId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        fulfilmentManagerMock.Setup(m => m.GetProviderAsync("shipbob", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(fulfilmentProviderMock.Object, clonedFulfilmentConfig));

        var fulfilmentController = new FulfilmentProvidersApiController(
            fulfilmentManagerMock.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>());

        var fulfilmentRes = await fulfilmentController.ToggleProvider(globalId, new ToggleFulfilmentProviderDto { IsEnabled = true });
        var fulfilmentOk = fulfilmentRes.ShouldBeOfType<OkObjectResult>();
        var fulfilmentDto = fulfilmentOk.Value.ShouldBeOfType<FulfilmentProviderDto>();
        fulfilmentDto.ConfigurationId.ShouldBe(storeOverrideId);
        fulfilmentDto.IsEnabled.ShouldBeTrue();

        // 3. PaymentProvidersApiController.ToggleProvider & UpdateMethodSetting
        var paymentProviderMock = new Mock<IPaymentProvider>();
        var paymentMetadata = new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" };
        paymentProviderMock.SetupGet(p => p.Metadata).Returns(paymentMetadata);
        paymentProviderMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "cards", DisplayName = "Cards", IntegrationType = PaymentIntegrationType.Redirect }
        ]);

        var globalPaymentSetting = new PaymentProviderSetting
        {
            Id = globalId,
            ProviderAlias = "stripe",
            DisplayName = "Stripe",
            IsEnabled = false
        };
        var clonedPaymentSetting = new PaymentProviderSetting
        {
            Id = storeOverrideId,
            ProviderAlias = "stripe",
            DisplayName = "Stripe",
            IsEnabled = true
        };
        clonedPaymentSetting.SetMethodSettings([new PaymentMethodSetting { MethodAlias = "cards", IsEnabled = false }]);

        var paymentManagerMock = new Mock<IPaymentProviderManager>();
        paymentManagerMock.Setup(m => m.GetProviderSettingAsync(globalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(globalPaymentSetting);
        paymentManagerMock.Setup(m => m.GetProviderSettingAsync(storeOverrideId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(clonedPaymentSetting);
        paymentManagerMock.Setup(m => m.SetProviderEnabledAsync(globalId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });
        paymentManagerMock.Setup(m => m.UpdateMethodSettingAsync(globalId, "cards", It.IsAny<UpdatePaymentMethodSettingDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<PaymentMethodSetting> { ResultObject = new PaymentMethodSetting { MethodAlias = "cards", IsEnabled = false } });
        paymentManagerMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(paymentProviderMock.Object, clonedPaymentSetting));
        paymentManagerMock.Setup(m => m.GetMethodSettingsAsync(storeOverrideId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PaymentMethodSetting { MethodAlias = "cards", IsEnabled = false }]);

        var paymentController = new PaymentProvidersApiController(
            paymentManagerMock.Object,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []));

        var payToggleRes = await paymentController.ToggleProvider(globalId, new TogglePaymentProviderDto { IsEnabled = true });
        var payToggleOk = payToggleRes.ShouldBeOfType<OkObjectResult>();
        var payToggleDto = payToggleOk.Value.ShouldBeOfType<PaymentProviderSettingDto>();
        payToggleDto.Id.ShouldBe(storeOverrideId);
        payToggleDto.IsEnabled.ShouldBeTrue();

        var payMethodRes = await paymentController.UpdateMethodSetting(globalId, "cards", new UpdatePaymentMethodSettingDto { IsEnabled = false });
        var payMethodOk = payMethodRes.ShouldBeOfType<OkObjectResult>();
        var methods = payMethodOk.Value.ShouldBeOfType<List<PaymentMethodSettingDto>>();
        methods.ShouldHaveSingleItem().IsEnabled.ShouldBeFalse();
    }
}
