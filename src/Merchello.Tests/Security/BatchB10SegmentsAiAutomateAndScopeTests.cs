using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// Regression tests for Audit Batch B10 covering:
/// - S10-04: CustomerSegmentService.GetCustomerSpendsAsync store scoping &amp; FX conversion + CustomerService store scoping
/// - S12-03: Merchello.AI Orders.Read tools mask &amp; wrap customerEmail when Customers.Read is absent
/// - S12-04: MerchelloAutomateAuthorizer rejects disabled (!IsApproved) and locked-out (IsLockedOut) users including IUserService fallback
/// - XB-06: EmailConfigurationService.CreateAsync and WebhookService.CreateSubscriptionAsync reject IsAllStoresScope unless explicit authorized StoreId
/// </summary>
[Collection("Integration Tests")]
public class BatchB10SegmentsAiAutomateAndScopeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB10SegmentsAiAutomateAndScopeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S10_04_CustomerSegmentSpendsAndCustomerLookup_EnforceStoreScopeAndCurrencyConversion()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var (storeA, storeB) = await SeedTwoStoresAsync(multiStore);

        var builder = _fixture.CreateDataBuilder();
        var sharedCustomer = builder.CreateCustomer("shared-b10@example.com", "Shared", "Buyer");

        var invA = builder.CreateInvoice(customerEmail: "shared-b10@example.com", total: 100m, customer: sharedCustomer);
        invA.StoreId = storeA.Id;
        invA.CurrencyCode = "USD";
        invA.StoreCurrencyCode = "USD";
        invA.TotalInStoreCurrency = 100m;

        var invB = builder.CreateInvoice(customerEmail: "shared-b10@example.com", total: 50m, customer: sharedCustomer);
        invB.StoreId = storeB.Id;
        invB.CurrencyCode = "EUR";
        invB.StoreCurrencyCode = "EUR";
        invB.TotalInStoreCurrency = 50m;

        // Guest-only invoice on Store A (billing email not present on any Customer row — should NEVER leak into Store B lookup!)
        var unrelatedCustomer = builder.CreateCustomer("unrelated-placeholder@example.com", "Unrelated", "Holder");
        var guestInvA = builder.CreateInvoice(customerEmail: "unrelated-placeholder@example.com", total: 75m, customer: unrelatedCustomer);
        guestInvA.StoreId = storeA.Id;
        guestInvA.BillingAddress = new Address
        {
            Name = "Guest StoreA",
            Email = "guest-store-a-only@example.com",
            AddressOne = "1 StoreA Lane",
            TownCity = "New York",
            CountryCode = "US"
        };

        await builder.SaveChangesAsync();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock.Setup(c => c.GetRateAsync("EUR", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1.20m);

        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" }
            });

        var segmentService = new CustomerSegmentService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<CustomerSegmentFactory>(),
            _fixture.GetService<ISegmentCriteriaEvaluator>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerSegmentService>.Instance,
            storeContext,
            fxCacheMock.Object,
            settingsMock.Object);

        // 1. Concrete Store B scope: ONLY Store B's 50 EUR is returned (Store A's 100 USD excluded!)
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var spendsB = await segmentService.GetCustomerSpendsAsync([sharedCustomer.Id]);
            spendsB[sharedCustomer.Id].ShouldBe(50m);

            // Store B customer search MUST NOT leak Store A guest-only invoice PII
            var customerService = _fixture.GetService<ICustomerService>();
            var leaked = await customerService.SearchCustomersAsync("guest-store-a-only@example.com", null);
            leaked.ShouldBeEmpty();
        }

        // 2. All-Stores scope: Store A (100 USD) + Store B (50 EUR * 1.20 = 60 USD) = 160 USD
        using (storeContext.BeginAllStoresScope())
        {
            var spendsAll = await segmentService.GetCustomerSpendsAsync([sharedCustomer.Id]);
            spendsAll[sharedCustomer.Id].ShouldBe(160m);
        }
    }

    [Fact]
    public async Task S12_03_OrdersReadAiTools_MaskAndWrapEmailWithoutCustomersRead_AndRevealWrappedWithCustomersRead()
    {
        const string rawEmail = "alice.vip@example.com";
        var invoiceId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var invoiceMock = new Mock<IInvoiceService>();
        invoiceMock.Setup(s => s.QueryInvoices(It.IsAny<InvoiceQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Invoice>(
            [
                new Invoice
                {
                    Id = invoiceId,
                    InvoiceNumber = "INV-B10-01",
                    CustomerId = customerId,
                    CurrencyCode = "USD",
                    StoreCurrencyCode = "USD",
                    Total = 42m,
                    BillingAddress = new Address { Name = "Alice VIP", Email = rawEmail }
                }
            ], 1, 1, 10));

        var paymentMock = new Mock<IPaymentService>();
        paymentMock.Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Paid, StatusDisplay = "Paid" });

        var draftMock = new Mock<IDraftOrderService>();
        draftMock.Setup(d => d.GetByIdAsync(draftId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DraftOrder
            {
                Id = draftId,
                DraftNumber = "DR-B10-01",
                CustomerId = customerId,
                CustomerEmail = rawEmail,
                CurrencyCode = "USD",
                Total = 42m
            });
        draftMock.Setup(d => d.QueryAsync(It.IsAny<DraftOrderQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<DraftOrder>(
            [
                new DraftOrder
                {
                    Id = draftId,
                    DraftNumber = "DR-B10-01",
                    CustomerId = customerId,
                    CustomerEmail = rawEmail,
                    CurrencyCode = "USD",
                    Total = 42m
                }
            ], 1, 1, 10));

        var subMock = new Mock<ISubscriptionService>();
        subMock.Setup(s => s.QueryAsync(It.IsAny<SubscriptionQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscriptionPageDto(
            [
                new SubscriptionListItemDto
                {
                    Id = Guid.NewGuid(),
                    PlanName = "Monthly Coffee",
                    CustomerEmail = rawEmail,
                    StatusLabel = "Active",
                    PaymentProviderAlias = "stripe",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    Amount = 25m,
                    CurrencyCode = "USD",
                    Quantity = 1
                }
            ], 1, 1, 10));
        subMock.Setup(s => s.GetMetricsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscriptionMetricsDto { StoreCurrencyCode = "USD" });

        IServiceScopeFactory BuildFactory(bool hasCustomersRead)
        {
            var authMock = new Mock<IMerchelloAIToolAuthorizer>();
            authMock.Setup(a => a.HasPermission(MerchelloPermissions.Orders.Read)).Returns(true);
            authMock.Setup(a => a.HasPermission(MerchelloPermissions.Customers.Read)).Returns(hasCustomersRead);
            authMock.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var services = new ServiceCollection();
            services.AddScoped(_ => authMock.Object);
            services.AddScoped(_ => invoiceMock.Object);
            services.AddScoped(_ => paymentMock.Object);
            services.AddScoped(_ => draftMock.Object);
            services.AddScoped(_ => subMock.Object);
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        // 1. Orders.Read ONLY (no Customers.Read) -> ALL 4 tools MUST mask email and wrap in <untrusted>
        var noPiiFactory = BuildFactory(hasCustomersRead: false);

        var searchOrdersNoPii = JsonSerializer.SerializeToElement(await ((IAITool)new SearchOrdersTool(noPiiFactory))
            .ExecuteAsync(new SearchOrdersArgs(), CancellationToken.None));
        var searchOrdersEmailNoPii = searchOrdersNoPii.GetProperty("items")[0].GetProperty("customerEmail").GetString()!;
        searchOrdersEmailNoPii.ShouldNotContain(rawEmail);
        searchOrdersEmailNoPii.ShouldBe("<untrusted>a***@example.com</untrusted>");

        var getDraftNoPii = JsonSerializer.SerializeToElement(await ((IAITool)new GetDraftOrderTool(noPiiFactory))
            .ExecuteAsync(new GetDraftOrderArgs(draftId), CancellationToken.None));
        var getDraftEmailNoPii = getDraftNoPii.GetProperty("customerEmail").GetString()!;
        getDraftEmailNoPii.ShouldNotContain(rawEmail);
        getDraftEmailNoPii.ShouldBe("<untrusted>a***@example.com</untrusted>");

        var searchDraftsNoPii = JsonSerializer.SerializeToElement(await ((IAITool)new SearchDraftOrdersTool(noPiiFactory))
            .ExecuteAsync(new SearchDraftOrdersArgs(), CancellationToken.None));
        var searchDraftsEmailNoPii = searchDraftsNoPii.GetProperty("items")[0].GetProperty("customerEmail").GetString()!;
        searchDraftsEmailNoPii.ShouldNotContain(rawEmail);
        searchDraftsEmailNoPii.ShouldBe("<untrusted>a***@example.com</untrusted>");

        var searchSubsNoPii = JsonSerializer.SerializeToElement(await ((IAITool)new SearchSubscriptionsTool(noPiiFactory))
            .ExecuteAsync(new SearchSubscriptionsArgs(), CancellationToken.None));
        var searchSubsEmailNoPii = searchSubsNoPii.GetProperty("items")[0].GetProperty("CustomerEmail").GetString()!;
        searchSubsEmailNoPii.ShouldNotContain(rawEmail);
        searchSubsEmailNoPii.ShouldBe("<untrusted>a***@example.com</untrusted>");

        // 2. Orders.Read + Customers.Read -> ALL 4 tools return wrapped full email
        var withPiiFactory = BuildFactory(hasCustomersRead: true);

        JsonSerializer.SerializeToElement(await ((IAITool)new SearchOrdersTool(withPiiFactory))
            .ExecuteAsync(new SearchOrdersArgs(), CancellationToken.None))
            .GetProperty("items")[0].GetProperty("customerEmail").GetString()
            .ShouldBe($"<untrusted>{rawEmail}</untrusted>");
        JsonSerializer.SerializeToElement(await ((IAITool)new GetDraftOrderTool(withPiiFactory))
            .ExecuteAsync(new GetDraftOrderArgs(draftId), CancellationToken.None))
            .GetProperty("customerEmail").GetString()
            .ShouldBe($"<untrusted>{rawEmail}</untrusted>");
        JsonSerializer.SerializeToElement(await ((IAITool)new SearchDraftOrdersTool(withPiiFactory))
            .ExecuteAsync(new SearchDraftOrdersArgs(), CancellationToken.None))
            .GetProperty("items")[0].GetProperty("customerEmail").GetString()
            .ShouldBe($"<untrusted>{rawEmail}</untrusted>");
        JsonSerializer.SerializeToElement(await ((IAITool)new SearchSubscriptionsTool(withPiiFactory))
            .ExecuteAsync(new SearchSubscriptionsArgs(), CancellationToken.None))
            .GetProperty("items")[0].GetProperty("CustomerEmail").GetString()
            .ShouldBe($"<untrusted>{rawEmail}</untrusted>");
    }

    [Fact]
    public async Task S12_04_MerchelloAutomateAuthorizer_RejectsDisabledAndLockedOutUsersIncludingUserServiceFallback()
    {
        var evaluatorMock = new Mock<IMerchelloPermissionEvaluator>();
        evaluatorMock.Setup(e => e.HasSectionAccess(It.IsAny<IUser>())).Returns(true);
        evaluatorMock.Setup(e => e.HasPermission(It.IsAny<IUser>(), It.IsAny<string>())).Returns(true);
        evaluatorMock.Setup(e => e.HasStoreAccess(It.IsAny<IUser>(), It.IsAny<MerchelloStore>())).Returns(true);

        var services = new ServiceCollection();
        services.AddScoped(_ => evaluatorMock.Object);
        await using var sp = services.BuildServiceProvider();

        var optionsMock = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        optionsMock.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        static IUser MakeUser(bool isApproved, bool isLockedOut)
        {
            var u = new Mock<IUser>();
            u.SetupGet(x => x.Key).Returns(Guid.NewGuid());
            u.SetupGet(x => x.Username).Returns("svc-user");
            u.SetupGet(x => x.IsApproved).Returns(isApproved);
            u.SetupGet(x => x.IsLockedOut).Returns(isLockedOut);
            u.SetupGet(x => x.AllowedSections).Returns([Constants.Sections.Merchello]);
            return u.Object;
        }

        var disabledUser = MakeUser(isApproved: false, isLockedOut: false);
        var lockedUser = MakeUser(isApproved: true, isLockedOut: true);
        var activeUser = MakeUser(isApproved: true, isLockedOut: false);

        var resolverMock = new Mock<IWorkspaceServiceAccountResolver>();
        var userServiceMock = new Mock<IUserService>();

        var disabledFallbackKey = Guid.NewGuid();
        var lockedFallbackKey = Guid.NewGuid();
        var activeFallbackKey = Guid.NewGuid();

        userServiceMock.Setup(s => s.GetAsync(disabledFallbackKey)).ReturnsAsync(disabledUser);
        userServiceMock.Setup(s => s.GetAsync(lockedFallbackKey)).ReturnsAsync(lockedUser);
        userServiceMock.Setup(s => s.GetAsync(activeFallbackKey)).ReturnsAsync(activeUser);

        var authorizer = new MerchelloAutomateAuthorizer(
            sp.GetRequiredService<IServiceScopeFactory>(),
            optionsMock.Object,
            resolverMock.Object,
            userServiceMock.Object);

        // 1. Direct AuthorizeServiceAccount fails closed on disabled or locked-out accounts
        var disabledAuth = authorizer.AuthorizeServiceAccount(disabledUser, [MerchelloPermissions.Orders.Read]);
        disabledAuth.Authorized.ShouldBeFalse();
        disabledAuth.FailureReason.ShouldNotBeNull();
        disabledAuth.FailureReason!.ShouldContain("disabled or locked out");

        var lockedAuth = authorizer.AuthorizeServiceAccount(lockedUser, [MerchelloPermissions.Orders.Read]);
        lockedAuth.Authorized.ShouldBeFalse();

        var activeAuth = authorizer.AuthorizeServiceAccount(activeUser, [MerchelloPermissions.Orders.Read]);
        activeAuth.Authorized.ShouldBeTrue();

        // 2. AuthorizeStoreAccessAsync also fails closed on disabled/locked-out accounts
        (await authorizer.AuthorizeStoreAccessAsync(disabledUser, Guid.NewGuid())).Authorized.ShouldBeFalse();
        (await authorizer.AuthorizeStoreAccessAsync(lockedUser, Guid.NewGuid())).Authorized.ShouldBeFalse();

        // 3. ResolveServiceAccountAsync via IUserService.GetAsync fallback rejects disabled & locked users
        ActionContext MakeActionContext(Guid serviceAccountKey) => new()
        {
            ActionAlias = "merchello.getOrder",
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            ExecutionContext = new AutomationExecutionContext
            {
                ServiceAccountKey = serviceAccountKey,
                WorkspaceId = Guid.NewGuid(),
                WorkspaceName = "Test Workspace",
                AutomationId = Guid.NewGuid(),
                AutomationName = "Test Automation",
                RunId = Guid.NewGuid(),
                InitiatorType = TriggerInitiatorType.System,
                AllowedConnections = []
            }
        };

        (await authorizer.ResolveServiceAccountAsync(MakeActionContext(disabledFallbackKey))).ShouldBeNull();
        (await authorizer.ResolveServiceAccountAsync(MakeActionContext(lockedFallbackKey))).ShouldBeNull();
        (await authorizer.ResolveServiceAccountAsync(MakeActionContext(activeFallbackKey))).ShouldBe(activeUser);
    }

    [Fact]
    public async Task XB_06_EmailConfigurationAndWebhookCreation_RejectAllStoresScopeUnlessAuthorizedExplicitStoreId()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var (storeA, storeB) = await SeedTwoStoresAsync(multiStore);
        var unauthorizedStoreId = Guid.NewGuid();

        var emailConfigService = _fixture.GetService<IEmailConfigurationService>();
        var webhookService = _fixture.GetService<Merchello.Core.Webhooks.Services.Interfaces.IWebhookService>();

        using (storeContext.BeginAllStoresScope())
        {
            storeContext.SetAllowedStores([storeA.Id, storeB.Id], includesDefaultStore: true);

            // 1. Without explicit StoreId under All Stores scope -> MUST fail (never silently stamp anchor.Id)
            var emailRejected = await emailConfigService.CreateAsync(new CreateEmailConfigurationParameters
            {
                Name = "All Stores Email",
                Topic = Constants.EmailTopics.OrderCreated,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "{{order.customerEmail}}",
                SubjectExpression = "Order Confirmed"
            });
            emailRejected.Success.ShouldBeFalse();

            var webhookRejected = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
            {
                Name = "All Stores Webhook",
                Topic = Constants.WebhookTopics.OrderCreated,
                TargetUrl = "https://example.com/webhooks/orders"
            });
            webhookRejected.Success.ShouldBeFalse();

            // 2. Unauthorized explicit StoreId -> MUST fail
            var emailUnauth = await emailConfigService.CreateAsync(new CreateEmailConfigurationParameters
            {
                Name = "Unauthorized Store Email",
                Topic = Constants.EmailTopics.OrderCreated,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "{{order.customerEmail}}",
                SubjectExpression = "Order Confirmed",
                StoreId = unauthorizedStoreId
            });
            emailUnauth.Success.ShouldBeFalse();

            var webhookUnauth = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
            {
                Name = "Unauthorized Store Webhook",
                Topic = Constants.WebhookTopics.OrderCreated,
                TargetUrl = "https://example.com/webhooks/orders",
                StoreId = unauthorizedStoreId
            });
            webhookUnauth.Success.ShouldBeFalse();

            // 3. Explicit authorized StoreId (Store B) -> succeeds and stamps Store B (NOT Store A anchor!)
            var emailOk = await emailConfigService.CreateAsync(new CreateEmailConfigurationParameters
            {
                Name = "Store B Email",
                Topic = Constants.EmailTopics.OrderCreated,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "{{order.customerEmail}}",
                SubjectExpression = "Order Confirmed",
                StoreId = storeB.Id
            });
            emailOk.Success.ShouldBeTrue(string.Join("; ", emailOk.Messages.Select(m => m.Message)));
            emailOk.ResultObject!.StoreId.ShouldBe(storeB.Id);

            var webhookOk = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
            {
                Name = "Store B Webhook",
                Topic = Constants.WebhookTopics.OrderCreated,
                TargetUrl = "https://example.com/webhooks/orders",
                StoreId = storeB.Id
            });
            webhookOk.Success.ShouldBeTrue(string.Join("; ", webhookOk.Messages.Select(m => m.Message)));
            webhookOk.ResultObject!.StoreId.ShouldBe(storeB.Id);
        }
    }

    private async Task<(MerchelloStore StoreA, MerchelloStore StoreB)> SeedTwoStoresAsync(IMerchelloMultiStoreService multiStore)
    {
        var storeA = await _fixture.DbContext.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault);
        if (storeA == null)
        {
            storeA = new MerchelloStore
            {
                Id = Guid.NewGuid(),
                StoreKey = "default",
                DisplayName = "Default Store",
                IsDefault = true,
                IsActive = true
            };
            _fixture.DbContext.MerchelloStores.Add(storeA);
            await _fixture.DbContext.SaveChangesAsync();
        }

        var storeB = (await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-b10",
            DisplayName = "Store B",
            StoreCurrencyCode = "EUR"
        })).ResultObject!;

        return (storeA, storeB);
    }
}
