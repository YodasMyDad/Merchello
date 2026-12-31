using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Services;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class McpOnboardingWorkflowTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStoreSettingsService _storeSettingsService;
    private readonly SupplierService _supplierService;
    private readonly ShippingOptionService _shippingOptionService;
    private readonly StoreSetupService _storeSetupService;
    private readonly Mock<ITaxProviderManager> _taxProviderManagerMock;

    public McpOnboardingWorkflowTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) => factory(ct));

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>())).Returns((Guid? _) => null);
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? _) => null);

        var merchelloSettings = new MerchelloSettings { InstallSeedData = false };

        _storeSettingsService = new MerchelloStoreSettingsService(
            scopeProvider,
            cacheMock.Object,
            CreateOptionsMonitor(merchelloSettings),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            Mock.Of<ILogger<MerchelloStoreSettingsService>>());

        var productTypeService = new ProductTypeService(
            scopeProvider,
            _fixture.GetService<ProductTypeFactory>(),
            _fixture.GetService<SlugHelper>(),
            Mock.Of<ILogger<ProductTypeService>>());

        var productService = new ProductService(
            scopeProvider,
            _fixture.GetService<ProductRootFactory>(),
            _fixture.GetService<ProductFactory>(),
            _fixture.GetService<ProductOptionFactory>(),
            _fixture.GetService<SlugHelper>(),
            _fixture.GetService<IContentTypeService>(),
            _fixture.GetService<ApplicationPartManager>(),
            _fixture.GetService<IWebHostEnvironment>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(merchelloSettings),
            Mock.Of<ILogger<ProductService>>(),
            _storeSettingsService);

        _supplierService = new SupplierService(
            scopeProvider,
            new SupplierFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Mock.Of<ILogger<SupplierService>>());

        var shippingProviderMgrMock = new Mock<IShippingProviderManager>();
        shippingProviderMgrMock
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Core.Shipping.Providers.RegisteredShippingProvider>());

        _shippingOptionService = new ShippingOptionService(
            scopeProvider,
            shippingProviderMgrMock.Object,
            _fixture.GetService<ShippingOptionFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Mock.Of<ILogger<ShippingOptionService>>());

        _taxProviderManagerMock = new Mock<ITaxProviderManager>();
        _taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredTaxProvider?)null);
        _taxProviderManagerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _taxProviderManagerMock
            .Setup(x => x.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _taxProviderManagerMock
            .Setup(x => x.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var paymentProviderManagerMock = new Mock<IPaymentProviderManager>();
        paymentProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredPaymentProvider>());
        paymentProviderManagerMock
            .Setup(x => x.GetAvailableProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredPaymentProvider>());

        var localityCatalogMock = new Mock<ILocalityCatalog>();
        localityCatalogMock
            .Setup(x => x.GetStoreCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new CountryInfo("GB", "United Kingdom"),
                new CountryInfo("US", "United States")
            ]);

        var seedStateMock = new Mock<ISeedDataInstallationState>();
        seedStateMock.Setup(x => x.TryBeginInstallation()).Returns(true);

        _storeSetupService = new StoreSetupService(
            _storeSettingsService,
            _fixture.GetService<ITaxService>(),
            _taxProviderManagerMock.Object,
            productTypeService,
            productService,
            _fixture.GetService<IWarehouseService>(),
            _supplierService,
            paymentProviderManagerMock.Object,
            localityCatalogMock.Object,
            null!,
            seedStateMock.Object,
            Options.Create(merchelloSettings),
            Mock.Of<ILogger<StoreSetupService>>());
    }

    [Fact]
    public async Task EndToEndStoreSetup_EmptyStore_StagesPreviewsAppliesAndUpdatesChecklist()
    {
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var taxService = _fixture.GetService<ITaxService>();
        var shippingOptionService = _shippingOptionService;

        var handler = new StoreSetupProposalHandler(_storeSetupService, warehouseService);
        var proposalService = CreateProposalService([handler]);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);

        // 1. Inspect empty store setup status
        var statusTool = new GetSetupStatusMcpTool(_storeSetupService);
        var beforeResult = await statusTool.ExecuteAsync(ctx, ParseJson("{}"));
        beforeResult.IsError.ShouldBeFalse();
        var beforeJson = JsonSerializer.Serialize(beforeResult.Data);
        beforeJson.ShouldContain("\"setupCompleted\":false", Case.Insensitive);

        // 2. Stage complete store setup
        var stageTool = new StageStoreSetupMcpTool(proposalService);
        var stageArgs = ParseJson("""
        {
            "storeMode": "simple",
            "storeName": "Nordic Roasters",
            "storeEmail": "hello@nordicroasters.example",
            "storeCurrencyCode": "GBP",
            "defaultShippingCountry": "GB",
            "displayPricesIncTax": true,
            "configureTax": true,
            "taxGroupName": "UK VAT",
            "taxRate": 20,
            "isShippingTaxable": true,
            "warehouseName": "London Roastery",
            "warehouseCode": "LON",
            "shippingRegionMode": "domestic",
            "shippingOptions": [
                { "name": "Royal Mail Standard", "cost": 3.95, "daysFrom": 2, "daysTo": 4, "isNextDay": false }
            ],
            "installSampleData": false
        }
        """);

        var stageResult = await stageTool.ExecuteAsync(ctx, stageArgs);
        stageResult.IsError.ShouldBeFalse();
        var stagedDoc = JsonDocument.Parse(JsonSerializer.Serialize(stageResult.Data));
        var proposalId = stagedDoc.RootElement.GetProperty("proposalId").GetGuid();
        stagedDoc.RootElement.GetProperty("requiresTypedConfirm").GetBoolean().ShouldBeTrue();
        stagedDoc.RootElement.GetProperty("confirmationPhrase").GetString().ShouldBe("APPLY SETUP");

        // 3. Apply in Backoffice with typed confirmation
        var execResult = await proposalService.ExecuteAsync(proposalId, "APPLY SETUP", admin, "https://shop.example.com");
        execResult.Succeeded.ShouldBeTrue(execResult.ErrorMessage);
        execResult.Proposal!.Status.ShouldBe(nameof(McpProposalStatus.Executed));

        // 4. Verify real DB entities created & checklist updated
        var afterStatus = await _storeSetupService.GetSetupStatusAsync();
        afterStatus.SetupCompleted.ShouldBeTrue();
        afterStatus.StoreName.ShouldBe("Nordic Roasters");
        afterStatus.StoreCurrencyCode.ShouldBe("GBP");
        afterStatus.DefaultShippingCountry.ShouldBe("GB");
        afterStatus.DisplayPricesIncTax.ShouldBeTrue();
        afterStatus.TaxGroupCount.ShouldBeGreaterThanOrEqualTo(1);
        afterStatus.WarehouseCount.ShouldBe(1);
        afterStatus.ShippingOptionCount.ShouldBeGreaterThanOrEqualTo(1);

        var groups = await taxService.GetTaxGroups();
        groups.ShouldContain(g => g.Name == "UK VAT" && g.TaxPercentage == 20m);

        var options = await shippingOptionService.GetAllAsync();
        options.ShouldContain(o => o.Name == "Royal Mail Standard" && o.FixedCost == 3.95m);
    }

    [Fact]
    public async Task StageUpdateStoreSettings_RejectsMcpPatch_AndAppliesValidSettingsPatch()
    {
        var handler = new UpdateStoreSettingsProposalHandler(_storeSettingsService);
        var proposalService = CreateProposalService([handler]);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);
        var tool = new StageUpdateStoreSettingsMcpTool(proposalService);

        // Cannot self-modify MCP server settings via MCP proposal
        var forbiddenMcpPatch = await tool.ExecuteAsync(ctx, ParseJson("""{"mcp":{"enabled":false}}"""));
        forbiddenMcpPatch.IsError.ShouldBeTrue();

        // Stage valid patch
        var validStage = await tool.ExecuteAsync(ctx, ParseJson("""
        {
            "store": {
                "name": "Nordic Roasters Ltd",
                "lowStockThreshold": 12,
                "displayPricesIncTax": true,
                "showStockLevels": true
            },
            "policies": {
                "termsUrl": "https://nordic.example/terms",
                "privacyUrl": "https://nordic.example/privacy"
            },
            "checkout": {
                "primaryColor": "#112233",
                "orderTerms": {
                    "showCheckbox": true,
                    "checkboxRequired": true
                }
            }
        }
        """));
        validStage.IsError.ShouldBeFalse();
        var stagedDoc = JsonDocument.Parse(JsonSerializer.Serialize(validStage.Data));
        var proposalId = stagedDoc.RootElement.GetProperty("proposalId").GetGuid();

        var exec = await proposalService.ExecuteAsync(proposalId, "UPDATE SETTINGS", admin, "https://shop.example.com");
        exec.Succeeded.ShouldBeTrue(exec.ErrorMessage);

        var updated = await _storeSettingsService.GetStoreConfigurationAsync();
        updated.Store.Name.ShouldBe("Nordic Roasters Ltd");
        updated.Store.LowStockThreshold.ShouldBe(12);
        updated.Store.DisplayPricesIncTax.ShouldBeTrue();
        updated.Store.ShowStockLevels.ShouldBeTrue();
        updated.Policies.TermsUrl.ShouldBe("https://nordic.example/terms");
        updated.Checkout.PrimaryColor.ShouldBe("#112233");
        updated.Checkout.OrderTerms.ShowCheckbox.ShouldBeTrue();
    }

    [Fact]
    public async Task ProviderHandoff_RejectsSecretsOnStage_AndEncryptsSecretsOnBackofficeCompleteWithZeroLeakage()
    {
        const string stripeSecretKey = "sk_test_51SuperSecretStripeKey1234567890";
        const string webhookSecret = "whsec_SuperSecretWebhookKey987654321";

        var protector = new FakeProviderSettingsProtector();
        PaymentProviderSetting? persistedSetting = null;

        var stripeProviderMock = new Mock<IPaymentProvider>();
        stripeProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        stripeProviderMock.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderConfigurationField { Key = "publishableKey", Label = "Publishable Key", FieldType = ConfigurationFieldType.Text, IsRequired = true, IsSensitive = false },
                new ProviderConfigurationField { Key = "secretKey", Label = "Secret Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
                new ProviderConfigurationField { Key = "webhookSecret", Label = "Webhook Secret", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }
            ]);

        var paymentMgrMock = new Mock<IPaymentProviderManager>();
        paymentMgrMock.Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RegisteredPaymentProvider(stripeProviderMock.Object, persistedSetting));
        paymentMgrMock.Setup(m => m.GetAvailableProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new RegisteredPaymentProvider(stripeProviderMock.Object, persistedSetting)]);
        paymentMgrMock.Setup(m => m.GetProviderSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => persistedSetting == null ? [] : [persistedSetting]);
        paymentMgrMock.Setup(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentProviderSetting s, CancellationToken _) =>
            {
                if (s.Id == Guid.Empty) s.Id = Guid.NewGuid();
                var encryptedCopy = new PaymentProviderSetting
                {
                    Id = s.Id,
                    ProviderAlias = s.ProviderAlias,
                    DisplayName = s.DisplayName,
                    IsEnabled = s.IsEnabled,
                    IsTestMode = s.IsTestMode,
                    IsVaultingEnabled = s.IsVaultingEnabled,
                    Configuration = protector.Protect(s.Configuration ?? "{}"),
                    SortOrder = s.SortOrder
                };
                persistedSetting = encryptedCopy;
                return new CrudResult<PaymentProviderSetting> { ResultObject = s };
            });

        var sc = new ServiceCollection();
        sc.AddSingleton(paymentMgrMock.Object);
        sc.AddSingleton<IProviderSettingsProtector>(protector);
        var sp = sc.BuildServiceProvider();

        var inspector = new McpProviderInspectorService(sp);
        var handler = new ProviderHandoffProposalHandler(inspector, sp);
        var proposalService = CreateProposalService([handler]);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);
        var stageTool = new StageProviderHandoffMcpTool(proposalService);

        // 1. Hard-reject secretKey field name in MCP chat arguments -> ZERO DB writes
        var rejectedByKey = await stageTool.ExecuteAsync(ctx, ParseJson("""
        {
            "category": "payment",
            "alias": "stripe",
            "configuration": {
                "publishableKey": "pk_test_12345",
                "secretKey": "not-even-stripe-prefix"
            }
        }
        """));
        rejectedByKey.IsError.ShouldBeTrue();
        (await _fixture.DbContext.McpActionProposals.CountAsync()).ShouldBe(0);
        persistedSetting.ShouldBeNull();

        // 2. Hard-reject Stripe live key pattern even in a non-sensitive key name -> ZERO DB writes
        var syntheticStripeLiveKey = string.Concat("sk_", "live_", new string('9', 24));
        var rejectedByPattern = await stageTool.ExecuteAsync(ctx, ParseJson($$"""
        {
            "category": "payment",
            "alias": "stripe",
            "configuration": {
                "publishableKey": "{{syntheticStripeLiveKey}}"
            }
        }
        """));
        rejectedByPattern.IsError.ShouldBeTrue();
        (await _fixture.DbContext.McpActionProposals.CountAsync()).ShouldBe(0);

        // 3. Stage valid non-secret Stripe config (attempting isTestMode=false on new provider is forced to true!)
        var stagedResult = await stageTool.ExecuteAsync(ctx, ParseJson("""
        {
            "category": "payment",
            "alias": "stripe",
            "displayName": "Stripe Checkout",
            "isTestMode": false,
            "enableAfterSave": true,
            "configuration": {
                "publishableKey": "pk_test_123456789"
            }
        }
        """));
        stagedResult.IsError.ShouldBeFalse();

        var stagedJson = JsonSerializer.Serialize(stagedResult.Data, CamelCaseJson);
        using var stagedDoc = JsonDocument.Parse(stagedJson);
        var proposalId = stagedDoc.RootElement.GetProperty("proposalId").GetGuid();
        stagedDoc.RootElement.GetProperty("mode").GetString().ShouldBe(nameof(McpProposalMode.ProviderSecretHandoff));
        (stagedDoc.RootElement.GetProperty("reviewPath").GetString() ?? string.Empty)
            .ShouldContain($"/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff={proposalId:D}");

        var meta = stagedDoc.RootElement.GetProperty("preview").GetProperty("metadata");
        meta.GetProperty("isTestMode").GetBoolean().ShouldBeTrue();
        meta.GetProperty("webhookUrl").GetString().ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/stripe");
        meta.GetProperty("sensitiveFields").GetArrayLength().ShouldBe(2);

        // 4. Complete handoff inside Backoffice with real secret keys
        var handoffResult = await proposalService.CompleteProviderHandoffAsync(
            proposalId,
            new CompleteProviderHandoffDto
            {
                TypedConfirmation = "SAVE PROVIDER",
                EnableAfterSave = true,
                SecretFields = new Dictionary<string, string>
                {
                    ["secretKey"] = stripeSecretKey,
                    ["webhookSecret"] = webhookSecret
                }
            },
            admin,
            "https://shop.example.com");

        handoffResult.Succeeded.ShouldBeTrue(handoffResult.ErrorMessage);
        persistedSetting.ShouldNotBeNull();
        persistedSetting!.IsTestMode.ShouldBeTrue();
        protector.IsProtected(persistedSetting.SettingsJson!).ShouldBeTrue();
        protector.Unprotect(persistedSetting.SettingsJson!).ShouldContain(stripeSecretKey);
        protector.Unprotect(persistedSetting.SettingsJson!).ShouldContain(webhookSecret);

        // 5. Verify list_configured_providers masks all secrets
        var listTool = new ListConfiguredProvidersMcpTool(inspector);
        var listResult = await listTool.ExecuteAsync(ctx, ParseJson("""{"category":"payment"}"""));
        listResult.IsError.ShouldBeFalse();
        var listJson = JsonSerializer.Serialize(listResult.Data);
        listJson.ShouldContain("pk_test_123456789");
        listJson.ShouldContain(ProviderSettingsMaskingHelper.SensitiveMask);
        listJson.ShouldNotContain(stripeSecretKey);
        listJson.ShouldNotContain(webhookSecret);

        // 6. Verify zero secrets anywhere in McpActionProposals or AuditTrailEntries
        var dbProposal = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == proposalId);
        var proposalDump = $"{dbProposal.PayloadJson} {dbProposal.PreviewJson} {dbProposal.ResultJson}";
        proposalDump.ShouldNotContain(stripeSecretKey);
        proposalDump.ShouldNotContain(webhookSecret);

        var audits = await _fixture.DbContext.AuditTrailEntries.AsNoTracking().ToListAsync();
        var auditDump = JsonSerializer.Serialize(audits);
        auditDump.ShouldNotContain(stripeSecretKey);
        auditDump.ShouldNotContain(webhookSecret);
    }

    [Fact]
    public async Task TaxWarehouseShippingEmailDiscountUpsell_StageAndExecuteCleanly()
    {
        var taxService = _fixture.GetService<ITaxService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var shippingOptionService = _shippingOptionService;
        var emailConfigService = _fixture.GetService<IEmailConfigurationService>();
        var discountService = _fixture.GetService<IDiscountService>();
        var upsellService = _fixture.GetService<IUpsellService>();

        var topicRegistryMock = new Mock<IEmailTopicRegistry>();
        topicRegistryMock.Setup(r => r.TopicExists("order.created")).Returns(true);
        var templateDiscoveryMock = new Mock<IEmailTemplateDiscoveryService>();
        templateDiscoveryMock.Setup(d => d.TemplateExists("OrderConfirmation.cshtml")).Returns(true);
        templateDiscoveryMock.Setup(d => d.GetAvailableTemplates()).Returns([new EmailTemplateInfo { Path = "OrderConfirmation.cshtml", DisplayName = "Order Confirmation" }]);

        var handlers = new IMcpProposalHandler[]
        {
            new TaxSetupProposalHandler(taxService, _taxProviderManagerMock.Object),
            new WarehouseAndShippingSetupProposalHandler(_storeSettingsService, _supplierService, warehouseService, shippingOptionService),
            new EmailConfigurationProposalHandler(emailConfigService, topicRegistryMock.Object, templateDiscoveryMock.Object),
            new DiscountProposalHandler(discountService),
            new UpsellRuleProposalHandler(upsellService)
        };

        var proposalService = CreateProposalService(handlers);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);

        // 1. Tax setup
        var taxStage = await new StageTaxSetupMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""
        {
            "taxGroups": [
                {
                    "name": "Reduced Rate",
                    "taxPercentage": 5,
                    "rates": [
                        { "countryCode": "GB", "taxPercentage": 5 },
                        { "countryCode": "US", "regionCode": "CA", "taxPercentage": 7.25 }
                    ]
                }
            ],
            "shippingTaxOverrides": [
                { "countryCode": "GB", "shippingTaxGroupName": "Reduced Rate" }
            ],
            "manualProviderSettings": {
                "activateManualProvider": true,
                "isShippingTaxable": true,
                "shippingTaxGroupName": "Reduced Rate"
            }
        }
        """));
        taxStage.IsError.ShouldBeFalse();
        var taxId = JsonDocument.Parse(JsonSerializer.Serialize(taxStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var taxExec = await proposalService.ExecuteAsync(taxId, "APPLY TAX", admin, "https://shop.example.com");
        taxExec.Succeeded.ShouldBeTrue(taxExec.ErrorMessage);
        (await taxService.GetTaxGroups()).ShouldContain(g => g.Name == "Reduced Rate");
        (await taxService.GetAllShippingTaxOverridesAsync()).ShouldContain(o => o.CountryCode == "GB");

        // 2. Warehouse & shipping setup (create first warehouse, then verify Simple Mode blocks creating a second)
        var whTool = new StageWarehouseAndShippingSetupMcpTool(proposalService);
        var whStage = await whTool.ExecuteAsync(ctx, ParseJson("""
        {
            "supplier": { "name": "Direct Supplier", "code": "SUP-1" },
            "warehouse": {
                "name": "Primary Fulfillment",
                "code": "PRIM",
                "address": { "townCity": "Bristol", "countryCode": "GB", "country": "United Kingdom" }
            },
            "serviceRegions": [
                { "countryCode": "GB", "isExcluded": false },
                { "countryCode": "IE", "isExcluded": false }
            ],
            "shippingOptions": [
                {
                    "name": "Express Courier",
                    "fixedCost": 9.99,
                    "daysFrom": 1,
                    "daysTo": 2,
                    "isNextDay": true,
                    "costs": [ { "countryCode": "IE", "cost": 14.99 } ],
                    "weightTiers": [ { "countryCode": "GB", "minWeightKg": 5, "maxWeightKg": 20, "surcharge": 4.50 } ],
                    "postcodeRules": [ { "countryCode": "GB", "pattern": "IV", "matchType": "Prefix", "action": "Surcharge", "surcharge": 6.00 } ]
                }
            ]
        }
        """));
        whStage.IsError.ShouldBeFalse();
        var whPropId = JsonDocument.Parse(JsonSerializer.Serialize(whStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var whExec = await proposalService.ExecuteAsync(whPropId, "APPLY SHIPPING", admin, "https://shop.example.com");
        whExec.Succeeded.ShouldBeTrue(whExec.ErrorMessage);
        (await warehouseService.GetWarehouses()).Count.ShouldBe(1);
        (await shippingOptionService.GetAllAsync()).ShouldContain(o => o.Name == "Express Courier");

        // Verify Simple Mode single-warehouse guard blocks creating a 2nd warehouse
        (await _storeSettingsService.SwitchStoreModeAsync(StoreMode.Simple)).Success.ShouldBeTrue();
        var secondWhRejected = await whTool.ExecuteAsync(ctx, ParseJson("""
        {
            "warehouse": { "name": "Second Warehouse", "code": "SEC" }
        }
        """));
        secondWhRejected.IsError.ShouldBeTrue();

        // 3. Email configuration (create with replyToExpression + update preserving omitted fields + reject traversal path)
        var emailTool = new StageEmailConfigurationMcpTool(proposalService);
        var traversalRejected = await emailTool.ExecuteAsync(ctx, ParseJson("""
        {
            "name": "Bad Traversal",
            "topic": "order.created",
            "templatePath": "../../appsettings.json",
            "toExpression": "{{invoice.billingAddress.email}}",
            "subjectExpression": "Bad"
        }
        """));
        traversalRejected.IsError.ShouldBeTrue();

        var emailStage = await emailTool.ExecuteAsync(ctx, ParseJson("""
        {
            "name": "Order Receipt",
            "topic": "order.created",
            "templatePath": "OrderConfirmation.cshtml",
            "toExpression": "{{invoice.billingAddress.email}}",
            "replyToExpression": "orders@nordic.example",
            "ccExpression": "archive@nordic.example",
            "subjectExpression": "Order {{invoice.invoiceNumber}} confirmed",
            "enabled": true
        }
        """));
        emailStage.IsError.ShouldBeFalse();
        var emailPropId = JsonDocument.Parse(JsonSerializer.Serialize(emailStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var emailExec = await proposalService.ExecuteAsync(emailPropId, null, admin, "https://shop.example.com");
        emailExec.Succeeded.ShouldBeTrue(emailExec.ErrorMessage);
        var createdEmail = (await emailConfigService.GetByTopicAsync("order.created")).Single(e => e.Name == "Order Receipt");
        createdEmail.ReplyToExpression.ShouldBe("orders@nordic.example");
        createdEmail.CcExpression.ShouldBe("archive@nordic.example");

        // Update only subjectExpression -> must preserve replyToExpression and ccExpression
        var updatePayload = $$$"""
        {
            "id": "{{{createdEmail.Id}}}",
            "name": "Order Receipt",
            "topic": "order.created",
            "templatePath": "OrderConfirmation.cshtml",
            "toExpression": "{{invoice.billingAddress.email}}",
            "subjectExpression": "Updated {{invoice.invoiceNumber}}",
            "enabled": true
        }
        """;
        var emailUpdateStage = await emailTool.ExecuteAsync(ctx, ParseJson(updatePayload));
        emailUpdateStage.IsError.ShouldBeFalse();
        var emailUpdatePropId = JsonDocument.Parse(JsonSerializer.Serialize(emailUpdateStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var emailUpdateExec = await proposalService.ExecuteAsync(emailUpdatePropId, null, admin, "https://shop.example.com");
        emailUpdateExec.Succeeded.ShouldBeTrue(emailUpdateExec.ErrorMessage);
        var updatedEmail = (await emailConfigService.GetByIdAsync(createdEmail.Id))!;
        updatedEmail.SubjectExpression.ShouldBe("Updated {{invoice.invoiceNumber}}");
        updatedEmail.ReplyToExpression.ShouldBe("orders@nordic.example");
        updatedEmail.CcExpression.ShouldBe("archive@nordic.example");

        // 4. Discount
        var discountStage = await new StageDiscountMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""
        {
            "name": "Launch 15% Off",
            "category": "AmountOffOrder",
            "method": "Code",
            "code": "LAUNCH15",
            "valueType": "Percentage",
            "value": 15
        }
        """));
        discountStage.IsError.ShouldBeFalse();
        var discountPropId = JsonDocument.Parse(JsonSerializer.Serialize(discountStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var discountExec = await proposalService.ExecuteAsync(discountPropId, null, admin, "https://shop.example.com");
        discountExec.Succeeded.ShouldBeTrue(discountExec.ErrorMessage);
        (await discountService.GetByCodeAsync("LAUNCH15")).ShouldNotBeNull();

        // 5. Upsell rule
        var upsellStage = await new StageUpsellRuleMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""
        {
            "name": "Checkout Coffee Add-ons",
            "heading": "Complete Your Brew",
            "maxProducts": 3,
            "displayLocation": 3,
            "checkoutMode": "Inline"
        }
        """));
        upsellStage.IsError.ShouldBeFalse();
        var upsellPropId = JsonDocument.Parse(JsonSerializer.Serialize(upsellStage.Data)).RootElement.GetProperty("proposalId").GetGuid();
        var upsellExec = await proposalService.ExecuteAsync(upsellPropId, null, admin, "https://shop.example.com");
        upsellExec.Succeeded.ShouldBeTrue(upsellExec.ErrorMessage);
        var upsells = await upsellService.QueryAsync(new Core.Upsells.Services.Parameters.UpsellQueryParameters { Page = 1, PageSize = 10 });
        upsells.Items.ShouldContain(u => u.Name == "Checkout Coffee Add-ons");
    }

    private McpProposalService CreateProposalService(IEnumerable<IMcpProposalHandler> handlers)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var cfg = _storeSettingsService.GetStoreConfiguration();
        cfg.Mcp.Enabled = true;
        cfg.Mcp.AllowWriteProposals = true;
        _storeSettingsService.SaveStoreConfigurationAsync(cfg).GetAwaiter().GetResult();

        var permEvalMock = new Mock<IMerchelloPermissionEvaluator>();
        permEvalMock.Setup(e => e.HasSectionAccess(It.IsAny<IUser>())).Returns(true);
        permEvalMock.Setup(e => e.HasPermission(It.IsAny<IUser>(), It.IsAny<string>())).Returns(true);
        permEvalMock.Setup(e => e.HasAllPermissions(It.IsAny<IUser>(), It.IsAny<IEnumerable<string>>())).Returns(true);
        permEvalMock.Setup(e => e.IsAdministrator(It.IsAny<IUser>())).Returns(true);

        var auditFactory = new Core.Auditing.Factories.AuditTrailEntryFactory();
        var auditService = new McpAuditService(scopeProvider, auditFactory, Mock.Of<ILogger<McpAuditService>>());
        var optsMock = new Mock<IOptionsMonitor<McpOptions>>();
        optsMock.Setup(o => o.CurrentValue).Returns(new McpOptions { AllowEnable = true });

        return new McpProposalService(
            scopeProvider,
            new McpActionProposalFactory(),
            handlers,
            _storeSettingsService,
            permEvalMock.Object,
            auditService,
            optsMock.Object,
            Mock.Of<ILogger<McpProposalService>>());
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value) where T : class
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.Setup(x => x.CurrentValue).Returns(value);
        mock.Setup(x => x.Get(It.IsAny<string?>())).Returns(value);
        return mock.Object;
    }

    private static IUser CreateAdminUser()
    {
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.SetupGet(g => g.Alias).Returns("admin");
        groupMock.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        groupMock.SetupGet(g => g.Permissions).Returns(new HashSet<string>(MerchelloPermissions.All));
        groupMock.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Username).Returns("admin@shop.example");
        userMock.SetupGet(u => u.Name).Returns("Store Admin");
        userMock.SetupGet(u => u.IsApproved).Returns(true);
        userMock.SetupGet(u => u.IsLockedOut).Returns(false);
        userMock.SetupGet(u => u.Groups).Returns([groupMock.Object]);
        return userMock.Object;
    }

    private static McpToolExecutionContext CreateToolContext(IUser user) =>
        new()
        {
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "oauth",
                CredentialId = Guid.NewGuid().ToString("D"),
                CredentialPrefix = "mch_mcp_test",
                UserKey = user.Key,
                UserName = user.Username,
                GrantedScopes = new HashSet<string>(McpScopes.AllNames, StringComparer.OrdinalIgnoreCase),
                EffectiveScopes = new HashSet<string>(McpScopes.AllNames, StringComparer.OrdinalIgnoreCase),
                EffectivePermissions = new HashSet<string>(MerchelloPermissions.All, StringComparer.OrdinalIgnoreCase),
                AllowWriteProposals = true,
                RateLimitLimit = 60
            },
            BaseUrl = "https://shop.example.com",
            RequestId = "req-phase5"
        };

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed class FakeProviderSettingsProtector : IProviderSettingsProtector
    {
        private const string Prefix = "ENC::";
        public string Protect(string plaintext) => IsProtected(plaintext) ? plaintext : Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));
        public string Unprotect(string protectedText) => IsProtected(protectedText)
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[Prefix.Length..]))
            : protectedText;
        public bool IsProtected(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);
    }
}
