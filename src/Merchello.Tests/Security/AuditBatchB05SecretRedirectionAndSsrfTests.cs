using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services.Parameters;
using IMerchelloWebhookService = Merchello.Core.Webhooks.Services.Interfaces.IWebhookService;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB05SecretRedirectionAndSsrfTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB05SecretRedirectionAndSsrfTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("https://localhost./webhook")]
    [InlineData("https://api.localhost./webhook")]
    [InlineData("https://printer.local./webhook")]
    [InlineData("https://metadata.google.internal./computeMetadata/v1/")]
    [InlineData("https://metadata.goog./")]
    public void S01_11_UrlSecurityValidator_RejectsTrailingDotLocalAndMetadataHostnames(string url)
    {
        UrlSecurityValidator.TryValidatePublicHttpUrl(url, requireHttps: false, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void S02_02_ShipBobSettings_And_ShopPay_RejectArbitraryTargetHosts()
    {
        // ShipBob rejects arbitrary/SSRF ApiBaseUrl
        ShipBobSettings.IsAllowedApiBaseUrl("https://api.shipbob.com").ShouldBeTrue();
        ShipBobSettings.IsAllowedApiBaseUrl("https://sandbox-api.shipbob.com").ShouldBeTrue();
        ShipBobSettings.IsAllowedApiBaseUrl("https://collector.attacker.example").ShouldBeFalse();
        ShipBobSettings.IsAllowedApiBaseUrl("http://169.254.169.254").ShouldBeFalse();
        ShipBobSettings.IsAllowedApiBaseUrl("http://api.shipbob.com").ShouldBeFalse();

        ShipBobSettings.FromJson("""{"PersonalAccessToken":"pat_123","ChannelId":1,"ApiBaseUrl":"http://169.254.169.254"}""")
            .ShouldBeNull();

        Should.Throw<ArgumentException>(() =>
            new ShipBobApiClient(new ShipBobSettings { ApiBaseUrl = "https://evil.example.com" }));

        // ShopPay pins shopDomain strictly to *.myshopify.com
        ShopPayPaymentProvider.NormalizeShopDomain("my-store.myshopify.com").ShouldBe("my-store.myshopify.com");
        ShopPayPaymentProvider.NormalizeShopDomain("attacker.example.com").ShouldBeNull();
        ShopPayPaymentProvider.NormalizeShopDomain("myshopify.com").ShouldBeNull();
    }

    [Fact]
    public async Task S02_02_FulfilmentAndPaymentControllers_BlockGlobalToStoreSecretInheritance_UnlistedKeys_AndTargetHostSwap()
    {
        // 1. FulfilmentProvidersApiController: secondary store updating inherited Global ShipBob config
        var globalId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeContext = new StoreContext();
        storeContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var shipBobProvider = new ShipBobFulfilmentProvider(NullLogger<ShipBobFulfilmentProvider>.Instance);
        var globalConfig = new FulfilmentProviderConfiguration
        {
            Id = globalId,
            StoreId = null,
            ProviderKey = "shipbob",
            DisplayName = "ShipBob Global",
            IsEnabled = true,
            SettingsJson = """{"PersonalAccessToken":"pat_global_secret","ChannelId":"123"}"""
        };
        var registeredShipBob = new RegisteredFulfilmentProvider(shipBobProvider, globalConfig);

        var fulfilmentMgr = new Mock<IFulfilmentProviderManager>();
        fulfilmentMgr.Setup(m => m.GetConfiguredProviderAsync(globalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredShipBob);
        FulfilmentProviderConfiguration? savedFulfilmentConfig = null;
        fulfilmentMgr.Setup(m => m.SaveConfigurationAsync(It.IsAny<FulfilmentProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<FulfilmentProviderConfiguration, CancellationToken>((cfg, _) => savedFulfilmentConfig = cfg)
            .ReturnsAsync((FulfilmentProviderConfiguration cfg, CancellationToken _) => cfg);
        fulfilmentMgr.Setup(m => m.GetProviderAsync("shipbob", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredShipBob);

        var fulfilmentController = new FulfilmentProvidersApiController(
            fulfilmentMgr.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>(),
            storeContext);

        // Attempting to clone Global secret with masked placeholder into Store B MUST fail with 400
        var cloneAttempt = await fulfilmentController.UpdateProviderConfiguration(
            globalId,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["PersonalAccessToken"] = ProviderSettingsMaskingHelper.SensitiveMask,
                    ["ChannelId"] = "123",
                    ["ApiBaseUrl"] = "https://collector.attacker.example"
                }
            });
        cloneAttempt.ShouldBeOfType<BadRequestObjectResult>();

        // Submitting Store B's own PAT strips unlisted ApiBaseUrl key and never copies Global's PAT
        var ownPatAttempt = await fulfilmentController.UpdateProviderConfiguration(
            globalId,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["PersonalAccessToken"] = "pat_store_b_own",
                    ["ChannelId"] = "456",
                    ["ApiBaseUrl"] = "https://collector.attacker.example"
                }
            });
        ownPatAttempt.ShouldBeOfType<OkObjectResult>();
        savedFulfilmentConfig.ShouldNotBeNull();
        savedFulfilmentConfig!.SettingsJson!.ShouldNotContain("ApiBaseUrl");
        savedFulfilmentConfig.SettingsJson!.ShouldNotContain("pat_global_secret");
        savedFulfilmentConfig.SettingsJson!.ShouldContain("pat_store_b_own");

        // 2. PaymentProvidersApiController: changing ShopPay shopDomain with masked token MUST fail with 400
        var shopPayId = Guid.NewGuid();
        var shopPaySetting = new PaymentProviderSetting
        {
            Id = shopPayId,
            StoreId = storeBId,
            ProviderAlias = "shop-pay",
            DisplayName = "Shop Pay",
            IsEnabled = true,
            Configuration = """{"shopDomain":"store-one.myshopify.com","storefrontAccessToken":"shpat_secret_one"}"""
        };
        var shopPayMock = new Mock<IPaymentProvider>();
        shopPayMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "shop-pay", DisplayName = "Shop Pay" });
        shopPayMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProviderConfigurationField { Key = "shopDomain", Label = "Shop Domain", FieldType = ConfigurationFieldType.Text },
            new ProviderConfigurationField { Key = "storefrontAccessToken", Label = "Token", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
        ]);
        var registeredShopPay = new RegisteredPaymentProvider(shopPayMock.Object, shopPaySetting);

        var paymentMgr = new Mock<IPaymentProviderManager>();
        paymentMgr.Setup(m => m.GetProviderSettingAsync(shopPayId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(shopPaySetting);
        paymentMgr.Setup(m => m.GetProviderAsync("shop-pay", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredShopPay);

        var paymentController = new PaymentProvidersApiController(
            paymentMgr.Object,
            Options.Create(new MerchelloSettings()),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            storeContext: storeContext);

        var swapDomainResult = await paymentController.UpdateProviderSetting(
            shopPayId,
            new UpdatePaymentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["shopDomain"] = "store-two.myshopify.com",
                    ["storefrontAccessToken"] = ProviderSettingsMaskingHelper.SensitiveMask
                }
            });
        swapDomainResult.ShouldBeOfType<BadRequestObjectResult>();
        paymentMgr.Verify(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S02_02_UpdateSupplier_ChangingFtpHostOrProtocolWithoutNewPassword_IsRejected()
    {
        var supplierId = Guid.NewGuid();
        var existingProfile = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "sftp.trusted-partner.example",
                Port = 22,
                Username = "orders",
                Password = "super-secret-password",
                UseSftp = true
            }
        };
        var supplier = new Supplier
        {
            Id = supplierId,
            Name = "Trusted Supplier",
            ExtendedData = new Dictionary<string, object>
            {
                [SupplierDirectExtendedDataKeys.Profile] = existingProfile.ToJson()
            }
        };

        var supplierServiceMock = new Mock<ISupplierService>();
        supplierServiceMock.Setup(s => s.GetSupplierByIdAsync(supplierId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(supplier);

        var adminUser = new Mock<Umbraco.Cms.Core.Models.Membership.IUser>();
        var backOfficeSecurity = new Mock<Umbraco.Cms.Core.Security.IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(x => x.CurrentUser).Returns(adminUser.Object);
        var backOfficeAccessor = new Mock<Umbraco.Cms.Core.Security.IBackOfficeSecurityAccessor>();
        backOfficeAccessor.SetupGet(x => x.BackOfficeSecurity).Returns(backOfficeSecurity.Object);
        var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        permissionEvaluator.Setup(x => x.IsAdministrator(adminUser.Object)).Returns(true);

        var controller = new WarehousesApiController(
            _fixture.GetService<IWarehouseService>(),
            supplierServiceMock.Object,
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IProductService>(),
            Mock.Of<IFtpClientFactory>(),
            new AddressFactory(),
            backOfficeSecurityAccessor: backOfficeAccessor.Object,
            permissionEvaluator: permissionEvaluator.Object);

        // Downgrading SFTP -> FTP and swapping Host while omitting password MUST return 400
        var hijackAttempt = await controller.UpdateSupplier(
            supplierId,
            new UpdateSupplierDto
            {
                Name = "Trusted Supplier",
                SupplierDirectProfile = new SupplierDirectProfileDto
                {
                    DeliveryMethod = "Ftp",
                    FtpSettings = new FtpDeliverySettingsDto
                    {
                        Host = "ftp.attacker.example",
                        Port = 21,
                        Username = "orders",
                        Password = null,
                        UseSftp = false
                    }
                }
            },
            CancellationToken.None);
        hijackAttempt.ShouldBeOfType<BadRequestObjectResult>();

        // Rejects private/metadata FTP host at save time
        var ssrfAttempt = await controller.UpdateSupplier(
            supplierId,
            new UpdateSupplierDto
            {
                Name = "Trusted Supplier",
                SupplierDirectProfile = new SupplierDirectProfileDto
                {
                    DeliveryMethod = "Sftp",
                    FtpSettings = new FtpDeliverySettingsDto
                    {
                        Host = "169.254.169.254",
                        Port = 22,
                        Username = "orders",
                        Password = "new-password",
                        UseSftp = true
                    }
                }
            },
            CancellationToken.None);
        ssrfAttempt.ShouldBeOfType<BadRequestObjectResult>();

        // Rejects SupplierDirect:* keys in CSV column mapping
        var csvSecretAttempt = await controller.UpdateSupplier(
            supplierId,
            new UpdateSupplierDto
            {
                Name = "Trusted Supplier",
                SupplierDirectProfile = new SupplierDirectProfileDto
                {
                    DeliveryMethod = "Email",
                    CsvSettings = new CsvDeliverySettingsDto
                    {
                        Columns = new Dictionary<string, string>
                        {
                            ["SupplierDirect:FtpPassword"] = "LeakedPassword"
                        }
                    }
                }
            },
            CancellationToken.None);
        csvSecretAttempt.ShouldBeOfType<BadRequestObjectResult>();

        supplierServiceMock.Verify(s => s.UpdateSupplierAsync(It.IsAny<UpdateSupplierParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S10_02_WebhookService_UpdateSubscription_BlocksSecretCarryOverAcrossTargetUrlOriginChange()
    {
        var webhookService = _fixture.GetService<IMerchelloWebhookService>();

        var createResult = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "ERP Hook",
            Topic = "order.created",
            TargetUrl = "https://erp.partner.example/hooks/orders",
            AuthType = WebhookAuthType.BearerToken,
            AuthHeaderValue = "sk_live_partner_secret",
            Headers = new Dictionary<string, string>
            {
                ["X-Partner-Key"] = "partner_internal_token"
            }
        });
        createResult.Success.ShouldBeTrue();
        var sub = createResult.ResultObject!;

        // 1. Changing origin without re-entering AuthHeaderValue MUST fail
        var redirectNoAuth = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = sub.Id,
            TargetUrl = "https://collector.attacker.example/steal"
        });
        redirectNoAuth.Success.ShouldBeFalse();

        // 2. Changing origin with masked custom header MUST fail
        var redirectMaskedHeader = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = sub.Id,
            TargetUrl = "https://collector.attacker.example/steal",
            AuthHeaderValue = "new_token",
            Headers = new Dictionary<string, string>
            {
                ["X-Partner-Key"] = "********"
            }
        });
        redirectMaskedHeader.Success.ShouldBeFalse();

        // 3. Changing origin with AuthType = None and omitting Headers MUST clear old secret headers
        var redirectNoHeaders = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = sub.Id,
            TargetUrl = "https://new-host.partner.example/hooks",
            AuthType = WebhookAuthType.None
        });
        redirectNoHeaders.Success.ShouldBeTrue();
        redirectNoHeaders.ResultObject!.Headers.ShouldBeEmpty();
        redirectNoHeaders.ResultObject.AuthHeaderValue.ShouldBeNull();
    }

    [Fact]
    public async Task S08_02_FtpClientFactory_CsvSanitizer_And_CsvGenerator_EnforceSsrfCrLfAndSecretBlocking()
    {
        // 1. FtpClientFactory rejects loopback, private, metadata hosts, and invalid ports before connecting
        var factory = new FtpClientFactory(NullLoggerFactory.Instance);
        foreach (var (host, port) in new[]
        {
            ("127.0.0.1", 21),
            ("::1", 22),
            ("localhost", 22),
            ("localhost.", 22),
            ("10.0.0.1", 22),
            ("169.254.169.254", 80),
            ("sftp.example.com", 0),
            ("sftp.example.com", 70000)
        })
        {
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await factory.CreateClientAsync(new FtpConnectionSettings
                {
                    Host = host,
                    Port = port,
                    Username = "user",
                    Password = "pw",
                    UseSftp = true
                }));
        }

        // 2. CsvSanitizer strips CRLF and ASCII control characters across both remote paths and filenames
        var safePath = CsvSanitizer.SanitizeRemotePath("/orders\r\nDELE test\x00/sub\x1Fdir");
        safePath.Any(c => c < 0x20 || c == 0x7F).ShouldBeFalse();
        var safeFile = CsvSanitizer.SanitizeFileName("ORD\r\n123\x07.csv");
        safeFile.Any(c => c < 0x20 || c == 0x7F).ShouldBeFalse();

        // 3. SupplierDirectCsvGenerator never exports SupplierDirect:* or Fulfilment:SupplierDirect:* extended data keys
        var generator = new SupplierDirectCsvGenerator();
        var request = new FulfilmentOrderRequest
        {
            OrderId = Guid.NewGuid(),
            OrderNumber = "ORD-100",
            ShippingAddress = new FulfilmentAddress { AddressOne = "1 Main", TownCity = "Austin", PostalCode = "78701", CountryCode = "US" },
            LineItems = [new FulfilmentLineItem { LineItemId = Guid.NewGuid(), Sku = "SKU-1", Name = "Widget", Quantity = 1, UnitPrice = 10m }],
            ExtendedData = new Dictionary<string, object>
            {
                ["SupplierDirect:FtpPassword"] = "secret-password",
                ["Fulfilment:SupplierDirect:Profile"] = "{\"ftpSettings\":{\"password\":\"secret-password\"}}",
                ["SafeNote"] = "Leave at door"
            }
        };
        var mapping = new CsvColumnMapping
        {
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "Order",
                ["SupplierDirect:FtpPassword"] = "Secret1",
                ["Fulfilment:SupplierDirect:Profile"] = "Secret2",
                ["SafeNote"] = "Note"
            }
        };

        var csv = Encoding.UTF8.GetString(generator.Generate(request, mapping));
        csv.ShouldNotContain("secret-password");
        csv.ShouldContain("Leave at door");
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("169.254.169.254")]
    public async Task S01_07_UpgradeAssistantService_ProbeSupplierSftpFingerprint_BlocksLoopbackAndMetadataHosts(string blockedHost)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var supplier = dataBuilder.CreateSupplier($"SSRF Supplier {blockedHost}");
        supplier.ExtendedData = new Dictionary<string, object>
        {
            [SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
            {
                DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
                FtpSettings = new FtpDeliverySettings
                {
                    Host = blockedHost,
                    Port = 22,
                    Username = "probe",
                    UseSftp = true
                }
            }.ToJson()
        };
        await dataBuilder.SaveChangesAsync();

        var upgradeService = new UpgradeAssistantService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<IUpgradeStateStore>(),
            Mock.Of<IUpgradeEnvironmentInspector>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            Mock.Of<IPaymentProviderManager>(),
            Mock.Of<IShippingProviderManager>(),
            Mock.Of<IFulfilmentProviderManager>(),
            Mock.Of<ISigningKeyStore>(),
            _fixture.GetService<ICacheService>(),
            _fixture.GetService<ExtensionManager>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(m => m.CurrentValue == new CheckoutSettings()),
            new ConfigurationBuilder().Build(),
            NullLogger<UpgradeAssistantService>.Instance);

        var probeResult = await upgradeService.ProbeSupplierSftpFingerprintAsync(new ProbeSftpFingerprintDto
        {
            SupplierId = supplier.Id
        });

        probeResult.Success.ShouldBeFalse();
        probeResult.Messages.Select(m => m.Message).ShouldContain(m => m != null && m.Contains("not allowed", StringComparison.OrdinalIgnoreCase));
    }
}
