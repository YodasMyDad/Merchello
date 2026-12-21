using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Checkout;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;
using ActionContext = Umbraco.Automate.Core.Actions.ActionContext;
using AutomateActionResult = Umbraco.Automate.Core.Actions.ActionResult;

namespace Merchello.Tests.Automate;

[Collection("Integration Tests")]
public class AuditBatchB17AutomateAndAiTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB17AutomateAndAiTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =========================================================================
    // S12-02: RunInEntityStoreScopeAsync resolves null entityStoreId to Default Store
    //         even when ambient IStoreContext is bound to a secondary Store B
    // =========================================================================

    [Fact]
    public async Task S12_02_RunInEntityStoreScope_NullEntityStoreId_WithAmbientStoreB_SwitchesToDefaultStoreAndDeniesStoreBOnlyAccount()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var defaultGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();

        await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = defaultStore.Id,
            DisplayName = defaultStore.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [defaultGroupKey]
        });

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b-b17",
            StoreCurrencyCode = "EUR"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeB.Id,
            DisplayName = storeB.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [storeBGroupKey]
        });

        var multiStoreAccount = BuildMockUser(
            isAdmin: false,
            groupKeys: [defaultGroupKey, storeBGroupKey],
            permissions: [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write]);
        var storeBOnlyAccount = BuildMockUser(
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write]);

        var multiWorkspaceId = Guid.NewGuid();
        var storeBWorkspaceId = Guid.NewGuid();

        var wsResolver = new Mock<IWorkspaceServiceAccountResolver>();
        wsResolver.Setup(r => r.GetServiceAccountAsync(multiWorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(multiStoreAccount);
        wsResolver.Setup(r => r.GetServiceAccountAsync(storeBWorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBOnlyAccount);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var authorizer = new MerchelloAutomateAuthorizer(scopeFactory, options.Object, wsResolver.Object);
        var actionInfra = new ActionInfrastructure(new Mock<IEditableModelResolver>().Object);
        var storeContext = _fixture.GetService<IStoreContext>();

        // Ambient scope is Store B (simulating Backoffice store selector or in-process Store B workflow)
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            storeContext.CurrentStoreId.ShouldBe(storeB.Id);

            // 1. Multi-store SA executing against legacy Default Store entity (StoreId == null)
            Guid? observedStoreId = null;
            bool? observedIsDefault = null;
            var probeAction = new ProbeEntityStoreAction(actionInfra, scopeFactory, authorizer, null, sp =>
            {
                var sc = sp.GetRequiredService<IStoreContext>();
                observedStoreId = sc.CurrentStoreId;
                observedIsDefault = sc.IsDefaultStore;
            });

            var multiResult = await probeAction.InvokeEntityScopeAsync(
                BuildActionContext(probeAction, multiWorkspaceId, multiStoreAccount.Key, new ProbeActionSettings()),
                CancellationToken.None);

            multiResult.Status.ShouldBe(ActionResultStatus.Success, multiResult.Exception?.Message);
            observedStoreId.ShouldBe(defaultStore.Id);
            observedIsDefault.ShouldBe(true);

            // Ambient Store B must be cleanly restored after callback exits
            storeContext.CurrentStoreId.ShouldBe(storeB.Id);

            // 2. Store-B-only SA invoking directly (without middleware) MUST be denied for legacy Default Store entity
            var callbackExecuted = false;
            var deniedAction = new ProbeEntityStoreAction(actionInfra, scopeFactory, authorizer, null, _ => callbackExecuted = true);
            var deniedResult = await deniedAction.InvokeEntityScopeAsync(
                BuildActionContext(deniedAction, storeBWorkspaceId, storeBOnlyAccount.Key, new ProbeActionSettings()),
                CancellationToken.None);

            deniedResult.Status.ShouldBe(ActionResultStatus.Failed);
            deniedResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
            callbackExecuted.ShouldBeFalse();
        }
    }

    // =========================================================================
    // S12-05: Deactivated/archived stores (IsActive == false) fail closed across
    //         MerchelloAutomateAuthorizer, Middleware, and MerchelloActionBase
    // =========================================================================

    [Fact]
    public async Task S12_05_InactiveStore_IsRejectedByAuthorizerMiddlewareAndActionBase()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var archivedRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Retired Store",
            StoreKey = "retired-store-b17",
            StoreCurrencyCode = "GBP"
        });
        archivedRes.Success.ShouldBeTrue();
        var archivedStore = archivedRes.ResultObject!;

        // Deactivate store
        await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = archivedStore.Id,
            DisplayName = archivedStore.DisplayName,
            IsActive = false
        });

        var adminAccount = BuildMockUser(
            isAdmin: true,
            groupKeys: [Guid.NewGuid()],
            permissions: [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write]);

        var workspaceId = Guid.NewGuid();
        var wsResolver = new Mock<IWorkspaceServiceAccountResolver>();
        wsResolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(adminAccount);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var authorizer = new MerchelloAutomateAuthorizer(scopeFactory, options.Object, wsResolver.Object);
        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizer, scopeFactory);
        var actionInfra = new ActionInfrastructure(new Mock<IEditableModelResolver>().Object);

        // 1. MerchelloAutomateAuthorizer rejects inactive store even for Administrator SA
        var authResult = await authorizer.AuthorizeStoreAccessAsync(adminAccount, archivedStore.Id, CancellationToken.None);
        authResult.Authorized.ShouldBeFalse();
        authResult.FailureReason!.ShouldContain("inactive");

        // 2. MerchelloAutomateAuthorizationMiddleware rejects inactive store by ID AND by Key
        var probeAction = new ProbeEntityStoreAction(actionInfra, scopeFactory, authorizer, archivedStore.Id, _ => { });
        foreach (var storeRef in new[] { archivedStore.Id.ToString(), archivedStore.StoreKey })
        {
            var nextCalled = false;
            var ctx = BuildActionContext(probeAction, workspaceId, adminAccount.Key, new ProbeActionSettings { StoreId = storeRef });
            var mwResult = await middleware.ApplyAsync(ctx, (_, _) =>
            {
                nextCalled = true;
                return Task.FromResult(AutomateActionResult.Success());
            }, CancellationToken.None);

            mwResult.Status.ShouldBe(ActionResultStatus.Failed);
            mwResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
            nextCalled.ShouldBeFalse();
        }

        // 3. MerchelloActionBase.RunInOptionalStoreScopeAsync rejects inactive store by Key and by ID
        foreach (var storeRef in new[] { archivedStore.StoreKey, archivedStore.Id.ToString() })
        {
            var callbackExecuted = false;
            var optAction = new ProbeEntityStoreAction(actionInfra, scopeFactory, authorizer, null, _ => callbackExecuted = true);
            var ctx = BuildActionContext(optAction, workspaceId, adminAccount.Key, new ProbeActionSettings { StoreId = storeRef });
            var optResult = await optAction.InvokeOptionalScopeAsync(ctx, storeRef, CancellationToken.None);

            optResult.Status.ShouldBe(ActionResultStatus.Failed);
            optResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
            callbackExecuted.ShouldBeFalse();
        }
    }

    // =========================================================================
    // S12-03: Merchello.AI search tools gate email/name search oracle and redact
    //         customerName/recipientName when caller lacks Customers.Read
    // =========================================================================

    [Fact]
    public async Task S12_03_AiSearchTools_WithoutCustomersRead_BlockEmailOracleAndRedactNames()
    {
        const string victimEmail = "victim@secret-oracle.example";
        const string victimName = "Alice Secret";

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("AI WH", "US");
        var root = builder.CreateProductRoot("AI Widget");
        var product = builder.CreateProduct("AI Widget", root, price: 40m);
        var customer = builder.CreateCustomer(victimEmail, "Alice", "Secret");
        var invoice = builder.CreateInvoice(victimEmail, total: 40m, customer: customer);
        invoice.InvoiceNumber = "INV-ORACLE-1";
        invoice.BillingAddress.Name = victimName;
        builder.CreateOrder(invoice, warehouse);
        await builder.SaveChangesAsync();

        var draftOrder = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-ORACLE-1",
            Status = DraftOrderStatus.Open,
            CustomerId = customer.Id,
            CustomerEmail = victimEmail,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            Total = 40m,
            BillingAddress = new Merchello.Core.Locality.Models.Address { Name = victimName, Email = victimEmail }
        };
        var subscription = new Subscription
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Monthly Coffee",
            ProviderSubscriptionId = "sub_oracle_1",
            PaymentProviderAlias = "stripe",
            Status = SubscriptionStatus.Active,
            Amount = 25m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1,
            DateCreated = DateTime.UtcNow
        };
        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Email = victimEmail,
            CustomerName = victimName,
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 60m,
            CurrencyCode = "USD",
            DateCreated = DateTime.UtcNow.AddHours(-2),
            DateAbandoned = DateTime.UtcNow.AddHours(-1)
        };
        var giftCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-ORACLE-9999",
            CardType = GiftCardType.Digital,
            Status = GiftCardStatus.Active,
            InitialBalance = 50m,
            CurrentBalance = 50m,
            CurrencyCode = "USD",
            RecipientEmail = victimEmail,
            RecipientName = victimName,
            BatchNumber = "BATCH-ORACLE-77",
            DateCreated = DateTime.UtcNow
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.DraftOrders.Add(draftOrder);
            db.Subscriptions.Add(subscription);
            db.AbandonedCheckouts.Add(abandoned);
            db.GiftCards.Add(giftCard);
            await db.SaveChangesAsync();
        }

        // Build scoped provider with real Core services + authorizer WITHOUT Customers.Read
        ServiceProvider BuildAiProvider(bool canReadCustomers)
        {
            var authMock = new Mock<IMerchelloAIToolAuthorizer>();
            authMock.Setup(a => a.CanAccessMerchello()).Returns(true);
            authMock.Setup(a => a.IsAdministrator()).Returns(false);
            authMock.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            authMock.Setup(a => a.HasPermission(It.IsAny<string>()))
                .Returns<string>(perm => !string.Equals(perm, MerchelloPermissions.Customers.Read, StringComparison.OrdinalIgnoreCase));
            if (canReadCustomers)
            {
                authMock.Setup(a => a.HasPermission(MerchelloPermissions.Customers.Read)).Returns(true);
            }

            var services = new ServiceCollection();
            services.AddScoped(_ => authMock.Object);
            services.AddScoped(_ => _fixture.GetService<IInvoiceService>());
            services.AddScoped(_ => _fixture.GetService<IPaymentService>());
            services.AddScoped(_ => _fixture.GetService<IDraftOrderService>());
            services.AddScoped(_ => _fixture.GetService<ISubscriptionService>());
            services.AddScoped(_ => _fixture.GetService<IAbandonedCheckoutService>());
            services.AddScoped(_ => _fixture.GetService<IGiftCardService>());
            services.AddScoped(_ => _fixture.GetService<IStoreContext>());
            services.AddScoped(_ => _fixture.GetService<IMerchelloMultiStoreService>());
            return services.BuildServiceProvider();
        }

        // --- WITHOUT Customers.Read ---
        await using (var restrictedProvider = BuildAiProvider(canReadCustomers: false))
        {
            var sf = restrictedProvider.GetRequiredService<IServiceScopeFactory>();

            // 1. SearchOrdersTool: email search returns 0 items; invoice-number search redacts customerName
            IAITool searchOrders = new SearchOrdersTool(sf);
            var orderEmailProbe = JsonSerializer.SerializeToElement(
                await searchOrders.ExecuteAsync(new SearchOrdersArgs(Search: victimEmail), CancellationToken.None));
            orderEmailProbe.GetProperty("totalItems").GetInt32().ShouldBe(0);

            var orderByNumber = JsonSerializer.SerializeToElement(
                await searchOrders.ExecuteAsync(new SearchOrdersArgs(Search: "INV-ORACLE-1"), CancellationToken.None));
            orderByNumber.GetProperty("totalItems").GetInt32().ShouldBe(1);
            orderByNumber.GetProperty("items")[0].GetProperty("customerName").ValueKind.ShouldBe(JsonValueKind.Null);

            // 2. SearchDraftOrdersTool: email search returns 0 items
            IAITool searchDrafts = new SearchDraftOrdersTool(sf);
            var draftEmailProbe = JsonSerializer.SerializeToElement(
                await searchDrafts.ExecuteAsync(new SearchDraftOrdersArgs(Search: victimEmail), CancellationToken.None));
            draftEmailProbe.GetProperty("totalItems").GetInt32().ShouldBe(0);

            // 3. SearchSubscriptionsTool: email search returns 0 items
            IAITool searchSubs = new SearchSubscriptionsTool(sf);
            var subEmailProbe = JsonSerializer.SerializeToElement(
                await searchSubs.ExecuteAsync(new SearchSubscriptionsArgs(Search: victimEmail), CancellationToken.None));
            subEmailProbe.GetProperty("totalCount").GetInt32().ShouldBe(0);

            // 4. GetAbandonedCheckoutsTool: email search returns 0 items; unfiltered redacts customerName
            IAITool abandonedTool = new GetAbandonedCheckoutsTool(sf);
            var abandonedEmailProbe = JsonSerializer.SerializeToElement(
                await abandonedTool.ExecuteAsync(new GetAbandonedCheckoutsArgs(Search: victimEmail), CancellationToken.None));
            abandonedEmailProbe.GetProperty("totalItems").GetInt32().ShouldBe(0);

            var abandonedAll = JsonSerializer.SerializeToElement(
                await abandonedTool.ExecuteAsync(new GetAbandonedCheckoutsArgs(), CancellationToken.None));
            abandonedAll.GetProperty("totalItems").GetInt32().ShouldBe(1);
            abandonedAll.GetProperty("items")[0].GetProperty("customerName").ValueKind.ShouldBe(JsonValueKind.Null);

            // 5. SearchGiftCardsTool & GetGiftCardTool: name search blocked & recipientName redacted
            IAITool searchGiftCards = new SearchGiftCardsTool(sf);
            var gcNameProbe = JsonSerializer.SerializeToElement(
                await searchGiftCards.ExecuteAsync(new SearchGiftCardsArgs(Search: "Alice"), CancellationToken.None));
            gcNameProbe.GetProperty("totalItems").GetInt32().ShouldBe(0);

            var gcBatchResult = JsonSerializer.SerializeToElement(
                await searchGiftCards.ExecuteAsync(new SearchGiftCardsArgs(Search: "BATCH-ORACLE-77"), CancellationToken.None));
            gcBatchResult.GetProperty("totalItems").GetInt32().ShouldBe(1);
            gcBatchResult.GetProperty("items")[0].GetProperty("recipientName").ValueKind.ShouldBe(JsonValueKind.Null);

            IAITool getGiftCard = new GetGiftCardTool(sf);
            var gcDetail = JsonSerializer.SerializeToElement(
                await getGiftCard.ExecuteAsync(new GetGiftCardArgs(giftCard.Id), CancellationToken.None));
            gcDetail.GetProperty("recipientName").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // --- CONTROL: WITH Customers.Read ---
        await using (var privilegedProvider = BuildAiProvider(canReadCustomers: true))
        {
            var sf = privilegedProvider.GetRequiredService<IServiceScopeFactory>();

            IAITool searchOrders = new SearchOrdersTool(sf);
            var orderByEmail = JsonSerializer.SerializeToElement(
                await searchOrders.ExecuteAsync(new SearchOrdersArgs(Search: victimEmail), CancellationToken.None));
            orderByEmail.GetProperty("totalItems").GetInt32().ShouldBe(1);
            orderByEmail.GetProperty("items")[0].GetProperty("customerName").GetString()!.ShouldContain(victimName);

            IAITool abandonedTool = new GetAbandonedCheckoutsTool(sf);
            var abandonedByEmail = JsonSerializer.SerializeToElement(
                await abandonedTool.ExecuteAsync(new GetAbandonedCheckoutsArgs(Search: victimEmail), CancellationToken.None));
            abandonedByEmail.GetProperty("totalItems").GetInt32().ShouldBe(1);
            abandonedByEmail.GetProperty("items")[0].GetProperty("customerName").GetString()!.ShouldContain(victimName);
        }
    }

    // =========================================================================
    // S12-04: Automate CheckoutAbandoned bridge forwards BasketTotalInStoreCurrency
    //         instead of unconverted presentment total (e.g. JPY vs USD)
    // =========================================================================

    [Fact]
    public async Task S12_04_AutomateBridge_CheckoutAbandoned_UsesTrueStoreCurrencyTotalNotPresentmentAmount()
    {
        var published = new List<MerchelloAutomateCheckoutAbandonedNotification>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateCheckoutAbandonedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateCheckoutAbandonedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var subscriptionRegistry = new Mock<ITriggerSubscriptionRegistry>();
        subscriptionRegistry
            .Setup(r => r.HasSubscribersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var optionsMonitor = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        optionsMonitor.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" }
            });

        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(c => c.GetRateAsync("USD", "JPY", It.IsAny<CancellationToken>()))
            .ReturnsAsync(150m);

        var services = new ServiceCollection();
        services.AddScoped(_ => storeSettingsMock.Object);
        services.AddScoped(_ => exchangeRateCacheMock.Object);
        await using var sp = services.BuildServiceProvider();

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            optionsMonitor.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            subscriptionRegistry.Object);

        // 1. Notification carrying explicit BasketTotalInStoreCurrency = 100 USD (presentment = 15,000 JPY)
        await bridge.HandleAsync(
            new CheckoutAbandonedNotification(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "jpy@example.com",
                "Kenji",
                15000m,
                "JPY",
                "https://store.example.com/checkout/recover/tok")
            {
                BasketTotalInStoreCurrency = 100m
            },
            CancellationToken.None);

        published.Count.ShouldBe(1);
        published[0].BasketTotal.ShouldBe(15000m);
        published[0].CurrencyCode.ShouldBe("JPY");
        published[0].BasketTotalInStoreCurrency.ShouldBe(100m);
        published[0].StoreCurrencyCode.ShouldBe("USD");

        // Trigger configured with MinBasketTotalInStoreCurrency = 500 USD must NOT fire for $100 (¥15,000) cart
        var trigger = new CheckoutAbandonedTrigger(new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object));
        var mappedEvent = trigger.MapEvent(published[0]).Single().ShouldBeOfType<TriggerEvent<CheckoutAbandonedTriggerOutput>>();
        ((ITrigger)trigger).CanHandle(
            mappedEvent.Output,
            new CheckoutAbandonedTriggerSettings { MinBasketTotalInStoreCurrency = 500m }).ShouldBeFalse();

        // 2. Notification WITHOUT BasketTotalInStoreCurrency falls back to FX conversion (15000 / 150 = 100 USD)
        await bridge.HandleAsync(
            new CheckoutAbandonedFirstNotification
            {
                AbandonedCheckoutId = Guid.NewGuid(),
                BasketId = Guid.NewGuid(),
                CustomerEmail = "jpy-fx@example.com",
                BasketTotal = 15000m,
                BasketTotalInStoreCurrency = null,
                CurrencyCode = "JPY",
                EmailSequenceNumber = 1
            },
            CancellationToken.None);

        published.Count.ShouldBe(2);
        published[1].BasketTotalInStoreCurrency.ShouldBe(100m);
        published[1].StoreCurrencyCode.ShouldBe("USD");
    }

    private static IUser BuildMockUser(bool isAdmin, Guid[] groupKeys, string[] permissions)
    {
        var groups = groupKeys.Select(key =>
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(key);
            g.SetupGet(x => x.Alias).Returns(isAdmin ? "admin" : $"group-{key:N}");
            g.SetupGet(x => x.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
            return g.Object;
        }).ToArray();

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(isAdmin ? "admin-sa" : "scoped-sa");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }

    private static ActionContext BuildActionContext(IAction action, Guid workspaceId, Guid serviceAccountKey, object settings)
    {
        var automationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        return new ActionContext
        {
            AutomationId = automationId,
            RunId = runId,
            StepId = Guid.NewGuid(),
            Action = action,
            ActionAlias = "merchello.probe",
            Settings = settings,
            ExecutionContext = new AutomationExecutionContext
            {
                WorkspaceId = workspaceId,
                WorkspaceName = "Test Workspace",
                ServiceAccountKey = serviceAccountKey,
                AutomationId = automationId,
                AutomationName = "Test Automation",
                RunId = runId,
                InitiatorType = TriggerInitiatorType.System,
                AllowedConnections = []
            }
        };
    }

    private sealed class ProbeActionSettings
    {
        public string? StoreId { get; set; }
    }

    private sealed class ProbeActionOutput
    {
        public bool Ok { get; set; }
    }

    [Umbraco.Automate.Core.Actions.Action("merchello.probe", "Probe")]
    [MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
    private sealed class ProbeEntityStoreAction(
        ActionInfrastructure infrastructure,
        IServiceScopeFactory serviceScopeFactory,
        IMerchelloAutomateAuthorizer authorizer,
        Guid? entityStoreId,
        Action<IServiceProvider> onExecuted)
        : MerchelloActionBase<ProbeActionSettings, ProbeActionOutput>(infrastructure, serviceScopeFactory)
    {
        public async Task<AutomateActionResult> InvokeEntityScopeAsync(ActionContext context, CancellationToken ct)
        {
            using var scope = ServiceScopeFactory.CreateScope();
            return await RunInEntityStoreScopeAsync(
                scope.ServiceProvider,
                context,
                entityStoreId,
                () =>
                {
                    onExecuted(scope.ServiceProvider);
                    return Task.FromResult(AutomateActionResult.Success());
                },
                ct,
                authorizer);
        }

        public async Task<AutomateActionResult> InvokeOptionalScopeAsync(ActionContext context, string? storeIdOrKey, CancellationToken ct)
        {
            using var scope = ServiceScopeFactory.CreateScope();
            return await RunInOptionalStoreScopeAsync(
                scope.ServiceProvider,
                storeIdOrKey,
                () =>
                {
                    onExecuted(scope.ServiceProvider);
                    return Task.FromResult(AutomateActionResult.Success());
                },
                ct,
                context,
                authorizer);
        }

        public override Task<AutomateActionResult> ExecuteAsync(
            ActionContext context,
            CancellationToken cancellationToken)
            => InvokeEntityScopeAsync(context, cancellationToken);
    }
}
