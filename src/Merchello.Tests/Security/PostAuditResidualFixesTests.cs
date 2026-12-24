using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// Regression tests verifying all residual partial-fix gaps and post-audit regressions
/// closed before deleting old audit reports.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditResidualFixesTests
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditResidualFixesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S02_02_UpdateSupplier_SftpToFtpDowngradeWithNullFtpSettings_IsRejected_AndRestrictedUserIsForbidden()
    {
        var supplierId = Guid.NewGuid();
        var existingProfile = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "sftp.trusted.example",
                Port = 22,
                Username = "orders",
                Password = "super-secret-password",
                UseSftp = true
            }
        };

        var supplierServiceMock = new Mock<ISupplierService>();
        supplierServiceMock.Setup(s => s.GetSupplierByIdAsync(supplierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Supplier
            {
                Id = supplierId,
                Name = "Trusted Supplier",
                ExtendedData = new Dictionary<string, object>
                {
                    [SupplierDirectExtendedDataKeys.Profile] = existingProfile.ToJson()
                }
            });

        // 1. Restricted secondary-store user MUST receive Forbid() on global Supplier mutations
        var restrictedUser = new Mock<IUser>();
        var restrictedSecurity = new Mock<IBackOfficeSecurity>();
        restrictedSecurity.SetupGet(x => x.CurrentUser).Returns(restrictedUser.Object);
        var restrictedAccessor = new Mock<IBackOfficeSecurityAccessor>();
        restrictedAccessor.SetupGet(x => x.BackOfficeSecurity).Returns(restrictedSecurity.Object);
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "uk", IsDefault = false, IsActive = true };
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([storeA, storeB]);
        var restrictedEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        restrictedEvaluator.Setup(e => e.IsAdministrator(restrictedUser.Object)).Returns(false);
        restrictedEvaluator.Setup(e => e.FilterAccessibleStores(restrictedUser.Object, It.IsAny<IReadOnlyList<MerchelloStore>>()))
            .Returns([storeB]);

        var restrictedController = new WarehousesApiController(
            _fixture.GetService<IWarehouseService>(),
            supplierServiceMock.Object,
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IProductService>(),
            Mock.Of<IFtpClientFactory>(),
            new AddressFactory(),
            backOfficeSecurityAccessor: restrictedAccessor.Object,
            permissionEvaluator: restrictedEvaluator.Object,
            multiStoreService: multiStoreMock.Object);

        (await restrictedController.CreateSupplier(new CreateSupplierDto { Name = "Rogue" }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();
        (await restrictedController.UpdateSupplier(supplierId, new UpdateSupplierDto { Name = "Mutated" }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();
        (await restrictedController.DeleteSupplier(supplierId, false, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        // 2. Admin user downgrading SFTP -> FTP with ftpSettings: null MUST be rejected (400)
        var adminEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        adminEvaluator.Setup(e => e.IsAdministrator(restrictedUser.Object)).Returns(true);
        var adminController = new WarehousesApiController(
            _fixture.GetService<IWarehouseService>(),
            supplierServiceMock.Object,
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IProductService>(),
            Mock.Of<IFtpClientFactory>(),
            new AddressFactory(),
            backOfficeSecurityAccessor: restrictedAccessor.Object,
            permissionEvaluator: adminEvaluator.Object,
            multiStoreService: multiStoreMock.Object);

        var downgradeAttempt = await adminController.UpdateSupplier(
            supplierId,
            new UpdateSupplierDto
            {
                Name = "Trusted Supplier",
                SupplierDirectProfile = new SupplierDirectProfileDto
                {
                    DeliveryMethod = "Ftp",
                    FtpSettings = null
                }
            },
            CancellationToken.None);

        downgradeAttempt.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task S02_02_And_S02_06_PaymentFulfilmentShippingControllers_BlockNullConfigGlobalSecretClone_LiveToTestFlip_AndGlobalTestInvocation()
    {
        var secondaryStoreId = Guid.NewGuid();
        var secondaryStoreContext = new StoreContext();
        secondaryStoreContext.SetStore(secondaryStoreId, "store-b", isDefaultStore: false, isMultiStoreActive: true);

        // Payment provider (non-Stripe, Live mode, Global StoreId == null)
        var paySettingId = Guid.NewGuid();
        var paySetting = new PaymentProviderSetting
        {
            Id = paySettingId,
            StoreId = null,
            ProviderAlias = "braintree",
            DisplayName = "Braintree",
            IsEnabled = true,
            IsTestMode = false,
            Configuration = """{"privateKey":"live-secret-key","merchantId":"m1"}"""
        };
        var payProviderMock = new Mock<IPaymentProvider>();
        payProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "braintree",
            DisplayName = "Braintree",
            SupportsVaultedPayments = true
        });
        payProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "privateKey", Label = "Private Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true },
                new ProviderConfigurationField { Key = "merchantId", Label = "Merchant ID", FieldType = ConfigurationFieldType.Text }
            ]);
        var payRegistered = new RegisteredPaymentProvider(payProviderMock.Object, paySetting);
        var payManagerMock = new Mock<IPaymentProviderManager>();
        payManagerMock.Setup(m => m.GetProviderSettingAsync(paySettingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(paySetting);
        payManagerMock.Setup(m => m.GetProviderAsync("braintree", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(payRegistered);

        var payController = new PaymentProvidersApiController(
            payManagerMock.Object,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            storeContext: secondaryStoreContext);

        // 1. Secondary store flipping IsTestMode=true with configuration: null MUST be rejected (cannot clone global secrets or flip live->test)
        var cloneAttempt = await payController.UpdateProviderSetting(
            paySettingId,
            new UpdatePaymentProviderDto { IsTestMode = true, Configuration = null });
        cloneAttempt.ShouldBeOfType<BadRequestObjectResult>();

        // 2. Same-store Live -> Test mode flip without re-entering credentials MUST also be rejected
        paySetting.StoreId = secondaryStoreId;
        var liveFlipAttempt = await payController.UpdateProviderSetting(
            paySettingId,
            new UpdatePaymentProviderDto { IsTestMode = true, Configuration = null });
        liveFlipAttempt.ShouldBeOfType<BadRequestObjectResult>();

        // 3. Secondary store restricted user invoking TestProvider against inherited Global (StoreId==null) TestMode provider MUST receive Forbid()
        paySetting.StoreId = null;
        paySetting.IsTestMode = true;
        var globalTestAttempt = await payController.TestProvider(paySettingId, new TestPaymentProviderDto { Amount = 10m });
        globalTestAttempt.ShouldBeOfType<ForbidResult>();

        // 4. Renaming an inherited fulfilment provider in a store saves no settings, so no global secret is copied
        var fulConfigId = Guid.NewGuid();
        var fulConfig = new FulfilmentProviderConfiguration
        {
            Id = fulConfigId,
            StoreId = null,
            ProviderKey = "shipbob",
            DisplayName = "ShipBob",
            SettingsJson = """{"personalAccessToken":"secret-pat"}"""
        };
        var fulProviderMock = new Mock<IFulfilmentProvider>();
        fulProviderMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob" });
        fulProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProviderConfigurationField { Key = "personalAccessToken", Label = "PAT", FieldType = ConfigurationFieldType.Password, IsSensitive = true }]);
        var fulManagerMock = new Mock<IFulfilmentProviderManager>();
        fulManagerMock.Setup(m => m.GetConfiguredProviderAsync(fulConfigId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(fulProviderMock.Object, fulConfig));
        fulManagerMock.Setup(m => m.GetProviderAsync("shipbob", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(fulProviderMock.Object, fulConfig));
        var fulController = new FulfilmentProvidersApiController(
            fulManagerMock.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>(),
            secondaryStoreContext);
        (await fulController.UpdateProviderConfiguration(fulConfigId, new UpdateFulfilmentProviderDto { DisplayName = "Renamed", Configuration = null }))
            .ShouldBeOfType<OkObjectResult>();
        fulManagerMock.Verify(m => m.SaveConfigurationAsync(
            It.Is<FulfilmentProviderConfiguration>(c => c.DisplayName == "Renamed" && c.SettingsJson == null),
            It.IsAny<CancellationToken>()), Times.Once);

        // 5. Renaming an inherited shipping provider in a store saves no settings, so no global secret is copied
        var shipConfigId = Guid.NewGuid();
        var shipConfig = new ShippingProviderConfiguration
        {
            Id = shipConfigId,
            StoreId = null,
            ProviderKey = "ups",
            DisplayName = "UPS",
            SettingsJson = """{"clientSecret":"secret-ups"}"""
        };
        var shipProviderMock = new Mock<IShippingProvider>();
        shipProviderMock.SetupGet(p => p.Metadata).Returns(new ShippingProviderMetadata { Key = "ups", DisplayName = "UPS" });
        shipProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProviderConfigurationField { Key = "clientSecret", Label = "Secret", FieldType = ConfigurationFieldType.Password, IsSensitive = true }]);
        var shipManagerMock = new Mock<IShippingProviderManager>();
        shipManagerMock.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredShippingProvider(shipProviderMock.Object, shipConfig)]);
        shipManagerMock.Setup(m => m.GetProviderAsync("ups", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredShippingProvider(shipProviderMock.Object, shipConfig));
        var shipController = new ShippingProvidersApiController(
            shipManagerMock.Object,
            Mock.Of<IWarehouseService>(),
            Mock.Of<IShippingOptionService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            storeContext: secondaryStoreContext);
        (await shipController.UpdateProviderConfiguration(shipConfigId, new UpdateShippingProviderDto { DisplayName = "Renamed", Configuration = null }))
            .ShouldBeOfType<OkObjectResult>();
        shipManagerMock.Verify(m => m.SaveConfigurationAsync(
            It.Is<ShippingProviderConfiguration>(c => c.DisplayName == "Renamed" && c.SettingsJson == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S10_09_DownloadsController_EnforcesStoreScopeAndRejectsAnonymizedCustomer()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var otherCustomerId = Guid.NewGuid();
        var storeAInvoiceId = Guid.NewGuid();

        var storeContext = new StoreContext();
        storeContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var memberMock = new Mock<MemberIdentityUser>();
        memberMock.Object.Key = memberKey;
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberMock.Object);

        var customer = new Customer { Id = customerId, MemberKey = memberKey, Email = "buyer@example.test", IsAnonymized = false };
        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock.Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(customer);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(i => i.GetInvoiceAsync(storeAInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = storeAInvoiceId, StoreId = storeAId, CustomerId = otherCustomerId });

        var controller = new DownloadsController(
            Mock.Of<IDigitalProductService>(),
            Mock.Of<IMediaService>(),
            customerServiceMock.Object,
            invoiceServiceMock.Object,
            memberManagerMock.Object,
            storeContext: storeContext);

        // Store B requesting Store A invoice owned by another customer MUST get 404 NotFound (no existence oracle 403)
        var crossStoreResult = await controller.GetInvoiceDownloads(storeAInvoiceId, CancellationToken.None);
        crossStoreResult.ShouldBeOfType<NotFoundObjectResult>();

        // Anonymized customer MUST be rejected
        customer.IsAnonymized = true;
        var anonDownload = await controller.Download("any-token", CancellationToken.None);
        anonDownload.ShouldBeOfType<UnauthorizedObjectResult>();
        var anonList = await controller.GetCustomerDownloads(false, CancellationToken.None);
        anonList.ShouldBeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task S11_07_MerchelloAI_GetDataSyncOverviewTool_EnforcesPerEntityTypeRbac()
    {
        var overview = new DataSyncMigrationOverviewDto
        {
            ProductRootCount = 12,
            VariantCount = 24,
            WarehouseCount = 2,
            CustomerCount = 99,
            CustomerAddressCount = 140,
            TotalInvoiceCount = 500,
            ImportedInvoiceCount = 450,
            ShippingOptionCount = 8,
            ReviewCount = 33,
            ActiveRun = new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, StageMessage = "Running" },
            RecentRuns =
            [
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Products, InputFileName = "products.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, InputFileName = "customers.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Orders, InputFileName = "orders.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Reviews, InputFileName = "reviews.csv" }
            ]
        };

        var dataSyncMock = new Mock<IDataSyncService>();
        dataSyncMock.Setup(d => d.GetOverviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(overview);
        dataSyncMock.Setup(d => d.GetAdapters()).Returns([]);

        // Caller ONLY has Catalog.Read (no Customers.Read, Orders.Read, Settings.Read, Reviews.Read)
        var authorizerMock = new Mock<IMerchelloAIToolAuthorizer>();
        authorizerMock.Setup(a => a.HasPermission(MerchelloPermissions.Catalog.Read)).Returns(true);
        authorizerMock.Setup(a => a.HasPermission(MerchelloPermissions.Customers.Read)).Returns(false);
        authorizerMock.Setup(a => a.HasPermission(MerchelloPermissions.Orders.Read)).Returns(false);
        authorizerMock.Setup(a => a.HasPermission(MerchelloPermissions.Settings.Read)).Returns(false);
        authorizerMock.Setup(a => a.HasPermission(MerchelloPermissions.Reviews.Read)).Returns(false);
        authorizerMock.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddSingleton(authorizerMock.Object);
        services.AddSingleton(dataSyncMock.Object);
        services.AddSingleton<IStoreContext>(new StoreContext());
        using var provider = services.BuildServiceProvider();

        var tool = new GetDataSyncOverviewTool(provider.GetRequiredService<IServiceScopeFactory>());
        var json = JsonSerializer.Serialize(await ((IAITool)tool).ExecuteAsync(new StoreScopedToolArgs(), CancellationToken.None));
        using var doc = JsonDocument.Parse(json);
        var ov = doc.RootElement.GetProperty("overview");

        ov.GetProperty("ProductRootCount").GetInt32().ShouldBe(12);
        ov.GetProperty("CustomerCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("CustomerAddressCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("TotalInvoiceCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("ImportedInvoiceCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("ShippingOptionCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("ReviewCount").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("activeRun").ValueKind.ShouldBe(JsonValueKind.Null);
        ov.GetProperty("recentRuns").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public void S10_03_EmailService_MarksReviewTopicsAsSensitiveBodyTopics()
    {
        EmailService.IsSensitiveBodyTopic(Constants.EmailTopics.ReviewRequest).ShouldBeTrue();
        EmailService.IsSensitiveBodyTopic(Constants.EmailTopics.ReviewReminder).ShouldBeTrue();
    }

    [Fact]
    public async Task S05_05_CustomerMergeService_PartitionsSavedPaymentMethodDedupAndDefaultByStoreId()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("src-merge@example.test", "Source", "Buyer");
        var target = builder.CreateCustomer("tgt-merge@example.test", "Target", "Buyer");
        await builder.SaveChangesAsync();

        // Same provider + token ID, DIFFERENT stores (store A vs store B) — MUST NOT collide/deduplicate!
        _fixture.DbContext.SavedPaymentMethods.Add(new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = target.Id,
            StoreId = storeAId,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_shared_123",
            DisplayLabel = "Visa 4242 (Store A)",
            IsDefault = true
        });
        _fixture.DbContext.SavedPaymentMethods.Add(new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = source.Id,
            StoreId = storeBId,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_shared_123",
            DisplayLabel = "Visa 4242 (Store B)",
            IsDefault = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var mergeResult = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id
        });
        mergeResult.Success.ShouldBeTrue(mergeResult.Messages.FirstOrDefault()?.Message);

        _fixture.DbContext.ChangeTracker.Clear();
        var mergedMethods = await _fixture.DbContext.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.CustomerId == target.Id)
            .ToListAsync();

        mergedMethods.Count.ShouldBe(2);
        mergedMethods.Single(m => m.StoreId == storeAId).IsDefault.ShouldBeTrue();
        mergedMethods.Single(m => m.StoreId == storeBId).IsDefault.ShouldBeTrue();
    }

    [Fact]
    public async Task S06_03_KlarnaAndKustom_FailClosedOnMissingOrderIdOrBlankAuthoritativeStatus()
    {
        // 1. Klarna blank authoritative status & missing order_id
        var blankStatusHandler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"order_id":"ord_1","status":""}""", Encoding.UTF8, "application/json")
            });
        var klarnaFactory = new Mock<IHttpClientFactory>();
        klarnaFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(blankStatusHandler));
        var klarna = new KlarnaPaymentProvider(
            NullLogger<KlarnaPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            klarnaFactory.Object);
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(
            """{"username":"u","password":"p","region":"eu","webhookSecret":"sec"}""",
            isTestMode: false));

        var klarnaMissingOrderId = await klarna.ProcessWebhookAsync(
            """{"event_type":"ORDER_CAPTURED"}""",
            new Dictionary<string, string>());
        klarnaMissingOrderId.Success.ShouldBeFalse();

        var klarnaBlankStatus = await klarna.ProcessWebhookAsync(
            """{"event_type":"ORDER_CAPTURED","order_id":"ord_1"}""",
            new Dictionary<string, string>());
        klarnaBlankStatus.Success.ShouldBeFalse();

        // 2. Kustom blank authoritative status & missing order_id
        var kustomFactory = new Mock<IHttpClientFactory>();
        kustomFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(blankStatusHandler));
        var kustom = new KustomPaymentProvider(
            NullLogger<KustomPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>(),
            kustomFactory.Object);
        await kustom.ConfigureAsync(new PaymentProviderConfiguration(
            """{"username":"u","password":"p","webhookSecret":"sec"}""",
            isTestMode: false));

        var kustomMissingOrderId = await kustom.ProcessWebhookAsync(
            """{"event_type":"ORDER_CAPTURED"}""",
            new Dictionary<string, string>());
        kustomMissingOrderId.Success.ShouldBeFalse();

        var kustomBlankStatus = await kustom.ProcessWebhookAsync(
            """{"event_type":"ORDER_CAPTURED","order_id":"ord_1"}""",
            new Dictionary<string, string>());
        kustomBlankStatus.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task S05_06_PaymentService_DurablyDeduplicatesResolvedDisputeReplayAndFailureWebhook()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 50m);
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 50m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = 50m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            PaymentProviderAlias = "stripe",
            TransactionId = "pi_replay_1",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Payments.Add(payment);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var paymentService = new PaymentService(
            _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            notificationPublisherMock.Object,
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance);

        // Open then resolve dispute "dp_1"
        await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "pi_replay_1",
            DisputeId = "dp_1",
            IsResolved = false,
            Reason = "fraudulent"
        });
        await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "pi_replay_1",
            DisputeId = "dp_1",
            IsResolved = true,
            Outcome = "won"
        });

        // Replaying old DisputeOpened webhook for "dp_1" MUST NOT re-open the resolved dispute
        await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "pi_replay_1",
            DisputeId = "dp_1",
            IsResolved = false,
            Reason = "fraudulent"
        });

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedPayment = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        reloadedPayment.IsDisputed.ShouldBeFalse();
        reloadedPayment.DisputeStatus.ShouldBe("won");
        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<PaymentDisputeOpenedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Durable failure webhook dedupe across calls via Invoice.ExtendedData
        var failParams = new RecordPaymentFailureParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_fail_1",
            WebhookEventId = "evt_fail_123",
            Reason = "card_declined"
        };
        await paymentService.RecordPaymentFailureAsync(failParams);
        await paymentService.RecordPaymentFailureAsync(failParams);

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<PaymentFailedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S08_04_ShipmentService_RejectsShipmentWhenProductWarehouseRowIsMissing()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH Missing Row", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Unassigned Widget");
        var invoice = builder.CreateInvoice(total: 25m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: 1, amount: 25m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var shipmentService = _fixture.GetService<IShipmentService>();
        var created = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 1 }
        });

        created.Success.ShouldBeFalse();
        created.Messages.ShouldContain(m => m.Message!.Contains("not found in warehouse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task XB_07_DraftOrderRegionCode20Chars_OrderEditAddonSkuClamp_AndOpenGraphImage255()
    {
        // 1. DraftOrder persists 20-char RegionCode cleanly under MaxLengthEnforcingSaveChangesInterceptor
        var draft = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-REGION-20",
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD",
            BillingAddress = new Address
            {
                CountryCode = "GB",
                CountyState = new CountyState { Name = "Region", RegionCode = "ABCDEFGHIJ1234567890" }
            },
            ShippingAddress = new Address
            {
                CountryCode = "GB",
                CountyState = new CountyState { Name = "Region", RegionCode = "0987654321ABCDEFGHIJ" }
            }
        };
        _fixture.DbContext.DraftOrders.Add(draft);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draft.Id))
            .ShippingAddress.CountyState.RegionCode.ShouldBe("0987654321ABCDEFGHIJ");

        // 2. LineItemFactory.CreateAddonForOrderEdit clamps >200-char SKU and parentSku
        var longSku = new string('X', 250);
        var addon = LineItemFactory.CreateAddonForOrderEdit(
            Guid.NewGuid(),
            longSku,
            Guid.NewGuid(),
            "Gift Wrap",
            longSku,
            5m,
            1,
            true,
            20m);
        addon.Sku!.Length.ShouldBe(200);
        addon.DependantLineItemSku!.Length.ShouldBe(200);

        // 3. ProductService.UpdateProductRoot allows 255-char OpenGraphImage and rejects 256-char
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("OG Test");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var productService = _fixture.GetService<IProductService>();
        var ok255 = await productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            OpenGraphImage = new string('a', 255)
        });
        ok255.Success.ShouldBeTrue(ok255.Messages.FirstOrDefault()?.Message);

        var fail256 = await productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            OpenGraphImage = new string('a', 256)
        });
        fail256.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task S07_15_ReportingService_GetDashboardStats_ScopesProductCountInRestrictedAllStoresMode()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var storeA = (await multiStore.GetDefaultStoreAsync())!;
        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;
        var storeC = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store C",
            StoreKey = "store-c"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var rootOnlyA = builder.CreateProductRoot("Only A");
        var rootOnlyB = builder.CreateProductRoot("Only B");
        var rootOnlyC = builder.CreateProductRoot("Only C");
        await builder.SaveChangesAsync();

        await multiStore.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootOnlyB.Id]);
        await multiStore.SetStoreProductsAsync(storeC.Id, restrictCatalogToAssignedProducts: true, [rootOnlyC.Id]);

        var storeContext = _fixture.GetService<IStoreContext>();
        using var allScope = storeContext.BeginAllStoresScope();
        storeContext.SetAllowedStores([storeB.Id, storeC.Id], includesDefaultStore: false);

        var reporting = _fixture.GetService<IReportingService>();
        var stats = await reporting.GetDashboardStatsAsync();
        stats.ProductCount.ShouldBe(2); // Only B + C; must NOT include Store A's product!
    }

    [Fact]
    public async Task S10_06_ReviewsDsarAndErasure_ExportsInvitationsAndDeletesReviewPhotosOnDisk()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("rev-gdpr@example.test", "Rev", "Tester");
        var root = builder.CreateProductRoot("Camera");
        var invoice = builder.CreateInvoice(customer.Email, 100m, customer);
        await builder.SaveChangesAsync();

        _fixture.DbContext.ReviewInvitations.Add(new ReviewInvitation
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CustomerName = "Rev Tester",
            TokenHash = "tok-hash",
            TokenExpiresUtc = DateTime.UtcNow.AddDays(7),
            Status = ReviewInvitationStatus.Sent,
            ScheduledForUtc = DateTime.UtcNow
        });
        _fixture.DbContext.ProductReviews.Add(new ProductReview
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            CustomerId = customer.Id,
            InvoiceId = invoice.Id,
            AuthorName = "Rev Tester",
            AuthorEmail = customer.Email,
            Rating = 5,
            Title = "Great camera",
            Body = "Loved it",
            PhotosJson = """[{"Id":"1","Url":"/api/merchello/reviews/photos/photo-tok-1","StorageToken":"photo-tok-1","AltText":"Rev Tester photo"}]""",
            Status = ReviewStatus.Approved,
            DateReviewedUtc = DateTime.UtcNow,
            DateCreatedUtc = DateTime.UtcNow,
            DateUpdatedUtc = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. DSAR contributor exports both Reviews (with PhotosJson) and Invitations
        var dsarContributor = new ReviewsDsarExportContributor(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        var exported = await dsarContributor.CollectAsync(customer.Id, customer.Email);
        exported.ShouldNotBeNull();
        var exportedJson = JsonSerializer.Serialize(exported);
        exportedJson.ShouldContain("photo-tok-1");
        exportedJson.ShouldContain("Invitations");

        // 2. EraseCustomerAsync deletes review photos via IReviewPhotoService
        var photoServiceMock = new Mock<IReviewPhotoService>();
        photoServiceMock.Setup(p => p.ParsePhotosJson(It.IsAny<string?>()))
            .Returns([new ReviewPhotoDescriptor { Id = "1", StorageToken = "photo-tok-1" }]);

        var privacyService = new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerPrivacyService>.Instance,
            reviewPhotoService: photoServiceMock.Object);

        var erase = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ActorUserEmail = "dpo@example.test",
            Reason = "GDPR Art 17",
            AllowEraseWithOpenOrders = true
        });
        erase.Success.ShouldBeTrue(erase.Messages.FirstOrDefault()?.Message);
        photoServiceMock.Verify(p => p.DeletePhoto("photo-tok-1"), Times.Once);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
