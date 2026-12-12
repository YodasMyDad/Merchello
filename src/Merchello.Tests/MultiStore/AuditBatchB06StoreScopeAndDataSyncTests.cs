using Merchello.AI.Security;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.DigitalProducts.Handlers;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Email;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

[Collection("Integration Tests")]
public class AuditBatchB06StoreScopeAndDataSyncTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IDataSyncService _dataSyncService;
    private readonly ISubscriptionService _subscriptionService;

    public AuditBatchB06StoreScopeAndDataSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
        _dataSyncService = fixture.GetService<IDataSyncService>();
        _subscriptionService = fixture.GetService<ISubscriptionService>();
    }

    // =========================================================================
    // S09-01: Background DataSync Customer Export & Cross-Store Import Isolation
    // =========================================================================

    [Fact]
    public async Task S09_01_CustomerDataSync_BackgroundScopeExport_AndCrossStoreImport_EnforceTenantIsolation()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await _multiStoreService.GetDefaultStoreAsync())!;

        var data = _fixture.CreateDataBuilder();
        var customerA = data.CreateCustomer("vip-a@store-a.example", "Alice", "StoreA");
        var customerB = data.CreateCustomer("buyer-b@store-b.example", "Bob", "StoreB");
        var invoiceA = data.CreateInvoice(customerEmail: customerA.Email, total: 100m, customer: customerA);
        invoiceA.StoreId = storeA.Id;
        var invoiceB = data.CreateInvoice(customerEmail: customerB.Email, total: 50m, customer: customerB);
        invoiceB.StoreId = storeB.Id;
        await data.SaveChangesAsync();

        // Simulate fresh DataSyncWorkerJob background StoreContext (IsMultiStoreActive == false initially)
        var freshBgStoreContext = new StoreContext(new HttpContextAccessor());
        freshBgStoreContext.IsMultiStoreActive.ShouldBeFalse();

        var customerProcessor = new CustomerDataSyncProcessor(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerFactory>(),
            _fixture.GetService<CustomerAddressFactory>(),
            _fixture.GetService<DataSyncIssueFactory>(),
            _fixture.GetService<DataSyncRunRecordFactory>(),
            NullLogger<CustomerDataSyncProcessor>.Instance,
            freshBgStoreContext,
            _multiStoreService);

        // 1. Export under Store B resolved scope MUST include only Customer B (zero Store A PII)
        var storeBTarget = await freshBgStoreContext.ResolveStoreScopeTargetAsync(storeB.Id, _multiStoreService);
        using (freshBgStoreContext.BeginResolvedStoreScope(storeBTarget))
        {
            freshBgStoreContext.IsMultiStoreActive.ShouldBeTrue();

            var (itemCount, _, rows) = await customerProcessor.ExportAsync(new StartDataSyncExportDto
            {
                EntityType = DataSyncEntityType.Customers
            });

            itemCount.ShouldBe(1);
            rows.Count.ShouldBe(1);
            rows[0]["Email"].ShouldBe(customerB.Email);

            // 2. Store B importing CSV containing Store A's email with TaxExempt=true MUST be rejected
            var run = new DataSyncRun
            {
                Id = Guid.NewGuid(),
                Direction = DataSyncDirection.Import,
                EntityType = DataSyncEntityType.Customers,
                Status = DataSyncRunStatus.Running,
                StoreId = storeB.Id
            };
            _fixture.DbContext.DataSyncRuns.Add(run);
            await _fixture.DbContext.SaveChangesAsync();

            var doc = new DataSyncTableDocument
            {
                Headers = ["Email", "First Name", "Tax Exempt"],
                Rows =
                [
                    new DataSyncTableRow(2, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Email"] = customerA.Email,
                        ["First Name"] = "Hijacked",
                        ["Tax Exempt"] = "yes"
                    })
                ]
            };

            var importResult = await customerProcessor.ImportAsync(new DataSyncProcessingContext
            {
                Run = run,
                Document = doc,
                TargetToSourceMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Email"] = "Email",
                    ["FirstName"] = "First Name",
                    ["TaxExempt"] = "Tax Exempt"
                },
                Options = new DataSyncImportOptionsDto { UpdateMode = DataSyncUpdateMode.CreateAndUpdate },
                CancellationToken = CancellationToken.None
            });

            importResult.ItemsUpdated.ShouldBe(0);
            importResult.ItemsSkipped.ShouldBe(1);
            importResult.Issues.ShouldContain(i => i.Code == "cross_store_customer_denied");
            importResult.Records.ShouldBeEmpty();
        }

        // Verify Customer A was untouched in DB
        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedA = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == customerA.Id);
        reloadedA.FirstName.ShouldBe("Alice");
        reloadedA.TaxExempt.ShouldBeFalse();

        // Subsequent Store B export still excludes Customer A
        using (freshBgStoreContext.BeginResolvedStoreScope(storeBTarget))
        {
            var (_, _, rowsAfter) = await customerProcessor.ExportAsync(new StartDataSyncExportDto
            {
                EntityType = DataSyncEntityType.Customers
            });
            rowsAfter.Count.ShouldBe(1);
            rowsAfter[0]["Email"].ShouldBe(customerB.Email);
        }
    }

    // =========================================================================
    // S10-01: EmailNotificationHandler Synchronous AsyncLocal Scope Binding
    // =========================================================================

    [Fact]
    public async Task S10_01_EmailNotificationHandler_SynchronouslyBindsEntityStoreScope_FromAllStoresAndCrossStoreScopes()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };
        var storeContext = new StoreContext(new HttpContextAccessor());

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeA.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);

        var observedScopes = new List<(Guid StoreId, bool IsAllStores, Guid? AmbientStoreId)>();
        var configServiceMock = new Mock<IEmailConfigurationService>();
        configServiceMock
            .Setup(c => c.GetEnabledByTopicAsync(Constants.EmailTopics.OrderCreated, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                var ambient = StoreContext.TryGetAmbientScopeFilter();
                observedScopes.Add((storeContext.CurrentStoreId, storeContext.IsAllStoresScope, ambient?.StoreId));
            })
            .ReturnsAsync([new EmailConfiguration { Id = Guid.NewGuid(), Name = "Store B Order", Topic = Constants.EmailTopics.OrderCreated, StoreId = storeB.Id }]);

        var emailServiceMock = new Mock<IEmailService>();
        emailServiceMock
            .Setup(e => e.QueueDeliveryAsync(It.IsAny<EmailConfiguration>(), It.IsAny<OrderCreatedNotification>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery { Id = Guid.NewGuid(), StoreId = storeB.Id });

        var handler = new EmailNotificationHandler(
            configServiceMock.Object,
            emailServiceMock.Object,
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreMock.Object);

        var storeBOrder = new Order { Id = Guid.NewGuid(), StoreId = storeB.Id, InvoiceId = Guid.NewGuid() };

        // 1. From Backoffice All Stores scope
        using (storeContext.BeginAllStoresScope())
        {
            await handler.HandleAsync(new OrderCreatedNotification(storeBOrder), CancellationToken.None);
        }

        // 2. From Cross-Store (Store A) ambient scope
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            await handler.HandleAsync(new OrderCreatedNotification(storeBOrder), CancellationToken.None);
        }

        observedScopes.Count.ShouldBe(2);
        foreach (var observed in observedScopes)
        {
            observed.StoreId.ShouldBe(storeB.Id);
            observed.IsAllStores.ShouldBeFalse();
            observed.AmbientStoreId.ShouldBe(storeB.Id);
        }
    }

    // =========================================================================
    // XB-02: AI StoreScope AsyncLocal Flow + PostPurchase & Digital Handlers
    // =========================================================================

    [Fact]
    public async Task XB02_MerchelloAIStoreScopeHelper_SynchronouslyPropagatesAmbientScopeToNestedDiScopes()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false, IsActive = true };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByKeyAsync("store-b", It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetActiveStoreCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var authorizerMock = new Mock<IMerchelloAIToolAuthorizer>();
        authorizerMock.Setup(a => a.HasStoreAccessAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var outerStoreContext = new StoreContext(new HttpContextAccessor());
        outerStoreContext.SetStore(storeA.Id, storeA.StoreKey, isDefaultStore: true, isMultiStoreActive: true);

        var services = new ServiceCollection();
        services.AddSingleton<IMerchelloMultiStoreService>(multiStoreMock.Object);
        services.AddScoped<IStoreContext>(_ => new StoreContext(new HttpContextAccessor()));
        using var provider = services.BuildServiceProvider();

        using var toolScope = provider.CreateScope();
        var resolved = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            toolScope.ServiceProvider,
            authorizerMock.Object,
            "store-b",
            CancellationToken.None);
        resolved.ErrorResult.ShouldBeNull();
        resolved.Store.ShouldNotBeNull();

        using var activeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(toolScope.ServiceProvider, resolved);

        // Open a brand-new nested DI scope (mirroring *ProviderManager / nested services)
        using var nestedScope = provider.CreateScope();
        var nestedStoreContext = nestedScope.ServiceProvider.GetRequiredService<IStoreContext>();

        nestedStoreContext.CurrentStoreId.ShouldBe(storeB.Id);
        nestedStoreContext.CurrentStoreKey.ShouldBe("store-b");
        nestedStoreContext.IsMultiStoreActive.ShouldBeTrue();
        StoreContext.TryGetAmbientScopeFilter().ShouldNotBeNull();
        StoreContext.TryGetAmbientScopeFilter()!.Value.StoreId.ShouldBe(storeB.Id);
    }

    [Fact]
    public async Task XB02_PaymentPostPurchaseHandler_EntersInvoiceOwningStoreScopeBeforeProviderLookup()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false, IsActive = true };
        var storeContext = new StoreContext(new HttpContextAccessor());

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);

        var invoice = new Invoice { Id = Guid.NewGuid(), StoreId = storeB.Id };
        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(i => i.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);

        Guid? providerLookupStoreId = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .Callback(() => providerLookupStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                StoreId = storeB.Id,
                IsEnabled = true,
                IsVaultingEnabled = true
            }));

        Guid? initStoreId = null;
        var upsellServiceMock = new Mock<IPostPurchaseUpsellService>();
        upsellServiceMock
            .Setup(u => u.InitializePostPurchaseAsync(It.IsAny<InitializePostPurchaseParameters>(), It.IsAny<CancellationToken>()))
            .Callback(() => initStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync(Core.Shared.OperationResult<bool>.Ok(true));

        var handler = new PaymentPostPurchaseHandler(
            upsellServiceMock.Object,
            providerManagerMock.Object,
            Options.Create(new UpsellSettings { EnablePostPurchase = true }),
            NullLogger<PaymentPostPurchaseHandler>.Instance,
            invoiceServiceMock.Object,
            storeContext,
            multiStoreMock.Object);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            PaymentProviderAlias = "stripe",
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            Amount = 50m
        };

        // Fire from Store A ambient context
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        }

        providerLookupStoreId.ShouldBe(storeB.Id);
        initStoreId.ShouldBe(storeB.Id);
    }

    [Fact]
    public async Task XB02_DigitalProductPaymentHandler_EntersInvoiceOwningStoreScopeForWebsiteUrl()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false, IsActive = true };
        var storeContext = new StoreContext(new HttpContextAccessor());

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);

        var invoice = new Invoice { Id = Guid.NewGuid(), StoreId = storeB.Id };
        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(i => i.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock.Setup(p => p.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        Guid? observedStoreIdOnCreateLinks = null;
        var digitalServiceMock = new Mock<IDigitalProductService>();
        digitalServiceMock
            .Setup(d => d.CreateDownloadLinksWithStatusAsync(It.IsAny<CreateDownloadLinksParameters>(), It.IsAny<CancellationToken>()))
            .Callback(() => observedStoreIdOnCreateLinks = storeContext.CurrentStoreId)
            .ReturnsAsync(new CrudResult<CreateDownloadLinksResult>
            {
                ResultObject = new CreateDownloadLinksResult { Links = [], CreatedNewLinks = false }
            });

        var handler = new DigitalProductPaymentHandler(
            digitalServiceMock.Object,
            invoiceServiceMock.Object,
            paymentServiceMock.Object,
            Mock.Of<IProductService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<DigitalProductPaymentHandler>.Instance,
            storeContext,
            multiStoreMock.Object);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            Amount = 25m
        };

        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        }

        observedStoreIdOnCreateLinks.ShouldBe(storeB.Id);
    }

    // =========================================================================
    // XB-09: DataSync Overview Scoping + RBAC + Subscription Renewal Default Store
    // =========================================================================

    [Fact]
    public async Task XB09_DataSyncOverview_RespectsStoreScopeWithoutMiddlewareFlag_AndControllerRedactsByRbac()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-ov",
            DisplayName = "Store B Overview"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await _multiStoreService.GetDefaultStoreAsync())!;

        var data = _fixture.CreateDataBuilder();
        var customerA = data.CreateCustomer("ov-a@example.com", "Alice", "A");
        var customerB = data.CreateCustomer("ov-b@example.com", "Bob", "B");
        var invA = data.CreateInvoice(customerEmail: customerA.Email, total: 100m, customer: customerA);
        invA.StoreId = storeA.Id;
        var invB = data.CreateInvoice(customerEmail: customerB.Email, total: 50m, customer: customerB);
        invB.StoreId = storeB.Id;
        await data.SaveChangesAsync();

        // 1. Fresh StoreContext without middleware IsMultiStoreActive flag
        var freshStoreContext = _fixture.GetService<IStoreContext>();
        using (freshStoreContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var overview = await _dataSyncService.GetOverviewAsync();
            overview.CustomerCount.ShouldBe(1);
            overview.TotalInvoiceCount.ShouldBe(1);
        }

        // 2. DataSyncApiController.GetOverview with Catalog.Read only MUST redact Customer & Order metrics/runs
        var dataSyncMock = new Mock<IDataSyncService>();
        dataSyncMock.Setup(d => d.GetOverviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new DataSyncMigrationOverviewDto
        {
            ProductRootCount = 10,
            VariantCount = 25,
            WarehouseCount = 2,
            CustomerCount = 500,
            CustomerAddressCount = 800,
            TotalInvoiceCount = 1200,
            ImportedInvoiceCount = 300,
            ActiveRun = new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, Status = DataSyncRunStatus.Running, InputFileName = "vip-customers.csv" },
            RecentRuns =
            [
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, Status = DataSyncRunStatus.Running, InputFileName = "vip-customers.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Orders, Status = DataSyncRunStatus.Completed, OutputFileName = "orders-q4.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Products, Status = DataSyncRunStatus.Completed, InputFileName = "products.csv" }
            ]
        });

        var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permMock.Setup(p => p.HasAnyPermission(It.IsAny<string[]>())).Returns(true);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Catalog.Read)).Returns(true);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Customers.Read)).Returns(false);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Orders.Read)).Returns(false);

        var controller = new DataSyncApiController(
            dataSyncMock.Object,
            Mock.Of<IBackOfficeSecurityAccessor>(),
            permMock.Object);

        var actionResult = await controller.GetOverview();
        var ok = actionResult.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<DataSyncMigrationOverviewDto>();

        dto.ProductRootCount.ShouldBe(10);
        dto.CustomerCount.ShouldBe(0);
        dto.CustomerAddressCount.ShouldBe(0);
        dto.TotalInvoiceCount.ShouldBe(0);
        dto.ImportedInvoiceCount.ShouldBe(0);
        dto.ActiveRun.ShouldBeNull();
        dto.RecentRuns.Count.ShouldBe(1);
        dto.RecentRuns[0].EntityType.ShouldBe(DataSyncEntityType.Products);
    }

    [Fact]
    public async Task XB09_SubscriptionRenewalWebhook_DefaultStoreSubscription_PreservesLegacyInvoiceSequence()
    {
        // Create secondary store so default store is persisted with a real StoreId
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-sub",
            DisplayName = "Store B Sub"
        });
        storeBResult.Success.ShouldBeTrue();
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("sub-seq@example.com", "Ada", "Lovelace");
        var root = data.CreateProductRoot("Monthly Plan");
        var product = data.CreateProduct("Pro Monthly", root, price: 29m);
        var legacyInvoice = data.CreateInvoice(customerEmail: customer.Email, total: 29m, customer: customer);
        legacyInvoice.InvoiceNumber = "INV-0050";
        legacyInvoice.StoreId = null; // Legacy pre-multi-store default store invoice
        await data.SaveChangesAsync();

        var storeContext = _fixture.GetService<IStoreContext>();
        Subscription created;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            created = (await _subscriptionService.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = customer.Id,
                ProductId = product.Id,
                PaymentProviderAlias = "manual",
                PlanName = "Pro Monthly",
                UnitAmount = 29m,
                CurrencyCode = "USD",
                BillingInterval = BillingInterval.Monthly,
                BillingIntervalCount = 1,
                Quantity = 1
            })).ResultObject!;
        }

        created.StoreId.ShouldBe(defaultStore.Id);

        // Invoke renewal webhook from an All Stores / background scope
        using (storeContext.BeginAllStoresScope())
        {
            var renewal = await _subscriptionService.ProcessRenewalWebhookAsync(
                "manual",
                new SubscriptionWebhookData
                {
                    ProviderSubscriptionId = created.ProviderSubscriptionId,
                    ProviderInvoiceId = "in_seq_051",
                    Amount = 29m,
                    CurrencyCode = "USD",
                    CurrentPeriodStartUtc = DateTime.UtcNow,
                    CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1)
                },
                transactionId: "ch_seq_051");

            renewal.Success.ShouldBeTrue(string.Join("; ", renewal.Messages.Select(m => m.Message)));
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var renewalInvoice = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id != legacyInvoice.Id)
            .OrderByDescending(i => i.DateCreated)
            .FirstAsync();

        renewalInvoice.InvoiceNumber.ShouldBe("INV-0051");
    }
}
