using Merchello.Automate.Actions.Customers;
using Merchello.Automate.Actions.Extensibility;
using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;
using ActionContext = Umbraco.Automate.Core.Actions.ActionContext;
using AutomateActionResult = Umbraco.Automate.Core.Actions.ActionResult;

namespace Merchello.Tests.Automate;

[Collection("Integration Tests")]
public class AuditBatchB31bMerchelloAutomateSecurityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB31bMerchelloAutomateSecurityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S12_02_MiddlewareAndInvokeAction_BlockDualIdCrossStoreSmugglingAndLegacyNullStoreEntity()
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
            StoreKey = "store-b-b31b",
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

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        var legacyDefaultInvoice = dataBuilder.CreateInvoice(total: 500m);
        legacyDefaultInvoice.StoreId = null; // Legacy Default Store invoice!
        var defaultOrder = dataBuilder.CreateOrder(legacyDefaultInvoice, warehouse);
        defaultOrder.StoreId = defaultStore.Id;

        var storeBInvoice = dataBuilder.CreateInvoice(total: 100m);
        storeBInvoice.StoreId = storeB.Id;
        await dataBuilder.SaveChangesAsync();

        var storeBOnlyAccount = BuildMockUser(
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Orders.Write, MerchelloPermissions.Customers.Write]);

        var wsResolver = new Mock<IWorkspaceServiceAccountResolver>();
        var workspaceId = Guid.NewGuid();
        wsResolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBOnlyAccount);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var authorizer = new MerchelloAutomateAuthorizer(scopeFactory, options.Object, wsResolver.Object);
        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizer, scopeFactory);
        var actionInfra = new ActionInfrastructure(new Mock<IEditableModelResolver>().Object);

        ActionContext BuildContext(IAction action, string alias, object settings)
        {
            var automationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            return new ActionContext
            {
                AutomationId = automationId,
                RunId = runId,
                StepId = Guid.NewGuid(),
                Action = action,
                ActionAlias = alias,
                Settings = settings,
                ExecutionContext = new AutomationExecutionContext
                {
                    WorkspaceId = workspaceId,
                    WorkspaceName = "Store B Workspace",
                    ServiceAccountKey = storeBOnlyAccount.Key,
                    AutomationId = automationId,
                    AutomationName = "Test",
                    RunId = runId,
                    InitiatorType = TriggerInitiatorType.System,
                    AllowedConnections = []
                }
            };
        }

        // 1. Dual-ID attack: InvoiceId = Store B + OrderId = Default Store -> middleware MUST block!
        var dualIdSettings = new InvokeMerchelloActionActionSettings
        {
            ActionKey = "custom-order-action",
            InvoiceId = storeBInvoice.Id.ToString(),
            OrderId = defaultOrder.Id.ToString()
        };
        var dualIdResult = await middleware.ApplyAsync(
            BuildContext(new InvokeMerchelloActionAction(actionInfra, scopeFactory, authorizer), MerchelloAutomateConstants.ActionAliases.InvokeMerchelloAction, dualIdSettings),
            (_, _) => Task.FromResult(AutomateActionResult.Success()),
            CancellationToken.None);
        dualIdResult.Status.ShouldBe(ActionResultStatus.Failed);
        dualIdResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);

        // 2. Legacy StoreId == null mismatch attack: StoreId = Store B + InvoiceId = legacyDefaultInvoice (StoreId == null) -> middleware MUST block!
        var legacySettings = new InvokeMerchelloActionActionSettings
        {
            ActionKey = "custom-order-action",
            StoreId = storeB.Id.ToString(),
            InvoiceId = legacyDefaultInvoice.Id.ToString()
        };
        var legacyResult = await middleware.ApplyAsync(
            BuildContext(new InvokeMerchelloActionAction(actionInfra, scopeFactory, authorizer), MerchelloAutomateConstants.ActionAliases.InvokeMerchelloAction, legacySettings),
            (_, _) => Task.FromResult(AutomateActionResult.Success()),
            CancellationToken.None);
        legacyResult.Status.ShouldBe(ActionResultStatus.Failed);
        legacyResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);

        // 3. Defense-in-depth directly inside InvokeMerchelloActionAction (bypassing middleware): MUST block without invoking IMerchelloAction!
        var mockMerchelloAction = new Mock<IMerchelloAction>();
        mockMerchelloAction.SetupGet(a => a.Metadata).Returns(new ActionMetadata
        {
            Key = "custom-order-action",
            DisplayName = "Custom Order Action",
            Category = ActionCategory.Order,
            Behavior = ActionBehavior.ServerSide,
            RequiredPermission = MerchelloPermissions.Orders.Write
        });
        var resolverMock = new Mock<IActionResolver>();
        resolverMock.Setup(r => r.GetAction("custom-order-action")).Returns(mockMerchelloAction.Object);

        var directRes = await ActionTestHarness.For<InvokeMerchelloActionAction>()
            .WithService<IMerchelloAutomateAuthorizer>(authorizer)
            .WithService(resolverMock.Object)
            .WithService(_fixture.GetService<Core.Accounting.Services.Interfaces.IInvoiceService>())
            .WithService(_fixture.GetService<IStoreContext>())
            .WithService(multiStoreService)
            .WithExecutionContext(new AutomationExecutionContext
            {
                WorkspaceId = workspaceId,
                WorkspaceName = "Store B Workspace",
                ServiceAccountKey = storeBOnlyAccount.Key,
                AutomationId = Guid.NewGuid(),
                AutomationName = "Direct Test",
                RunId = Guid.NewGuid(),
                InitiatorType = TriggerInitiatorType.System,
                AllowedConnections = []
            })
            .WithSettings(dualIdSettings)
            .ExecuteAsync();

        directRes.Status.ShouldBe(ActionResultStatus.Failed);
        directRes.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
        mockMerchelloAction.Verify(a => a.ExecuteAsync(It.IsAny<Core.Actions.Models.ActionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S12_05_TriggerDispatchAuthorizerAndBridgeHandler_ResolveNullStoreToDefaultStoreAndFailClosed()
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
            DisplayName = "Store B Trigger",
            StoreKey = "store-b-trig",
            StoreCurrencyCode = "EUR"
        });
        var storeB = storeBRes.ResultObject!;
        await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeB.Id,
            DisplayName = storeB.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [storeBGroupKey]
        });

        var storeBOnlyAccount = BuildMockUser(
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Orders.Read]);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var authorizer = new MerchelloAutomateAuthorizer(scopeFactory, options.Object);
        var dispatchAuthorizer = new MerchelloTriggerDispatchAuthorizer(authorizer, scopeFactory);

        // 1. Trigger output with StoreId = null MUST check Default Store access and deny Store-B-only account!
        var triggerMock = new Mock<ITrigger>();
        triggerMock.SetupGet(t => t.Alias).Returns(MerchelloAutomateConstants.TriggerAliases.OrderCreated);
        var dispatchCtx = new TriggerDispatchAuthorizationContext
        {
            Automation = null!,
            Trigger = triggerMock.Object,
            ServiceAccount = storeBOnlyAccount,
            TypedOutput = new OrderCreatedTriggerOutput { StoreId = null }
        };
        var dispatchRes = await dispatchAuthorizer.AuthorizeAsync(dispatchCtx, CancellationToken.None);
        dispatchRes.Authorized.ShouldBeFalse();

        // 2. NotificationBridgeHandler handling legacy invoice (StoreId == null) stamps defaultStore.Id & StoreKey
        MerchelloAutomateInvoiceCreatedNotification? published = null;
        var eventAggregatorMock = new Mock<IEventAggregator>();
        eventAggregatorMock
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateInvoiceCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateInvoiceCreatedNotification, CancellationToken>((n, _) => published = n)
            .Returns(Task.CompletedTask);

        var bridgeHandler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregatorMock.Object,
            scopeFactory,
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        var legacyInvoice = new Invoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = "INV-LEGACY-BRIDGE",
            StoreId = null,
            Total = 42m,
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD"
        };
        await bridgeHandler.HandleAsync(new InvoiceSavedNotification(legacyInvoice), CancellationToken.None);

        published.ShouldNotBeNull();
        published!.StoreId.ShouldBe(defaultStore.Id);
        published.StoreKey.ShouldBe(defaultStore.StoreKey);
    }

    [Fact]
    public async Task S12_09_CustomerActions_WithOptionalStoreId_AuthorizeForSecondaryStoreOnlyWorkspace()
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
            DisplayName = "Store B Cust",
            StoreKey = "store-b-cust",
            StoreCurrencyCode = "EUR"
        });
        var storeB = storeBRes.ResultObject!;
        await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeB.Id,
            DisplayName = storeB.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [storeBGroupKey]
        });

        var storeBOnlyAccount = BuildMockUser(
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions: [MerchelloPermissions.Customers.Read, MerchelloPermissions.Customers.Write]);

        var wsResolver = new Mock<IWorkspaceServiceAccountResolver>();
        var workspaceId = Guid.NewGuid();
        wsResolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBOnlyAccount);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var authorizer = new MerchelloAutomateAuthorizer(scopeFactory, options.Object, wsResolver.Object);
        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizer, scopeFactory);
        var actionInfra = new ActionInfrastructure(new Mock<IEditableModelResolver>().Object);

        async Task<AutomateActionResult> RunMiddlewareAsync(IAction action, string alias, object settings)
        {
            var automationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var ctx = new ActionContext
            {
                AutomationId = automationId,
                RunId = runId,
                StepId = Guid.NewGuid(),
                Action = action,
                ActionAlias = alias,
                Settings = settings,
                ExecutionContext = new AutomationExecutionContext
                {
                    WorkspaceId = workspaceId,
                    WorkspaceName = "Store B Workspace",
                    ServiceAccountKey = storeBOnlyAccount.Key,
                    AutomationId = automationId,
                    AutomationName = "Customer Flow",
                    RunId = runId,
                    InitiatorType = TriggerInitiatorType.System,
                    AllowedConnections = []
                }
            };
            return await middleware.ApplyAsync(ctx, (_, _) => Task.FromResult(AutomateActionResult.Success()), CancellationToken.None);
        }

        var custId = Guid.NewGuid().ToString();
        var segId = Guid.NewGuid().ToString();

        // All 4 customer actions succeed when StoreId targets Store B
        (await RunMiddlewareAsync(
            new AddCustomerTagAction(actionInfra, scopeFactory),
            MerchelloAutomateConstants.ActionAliases.AddCustomerTag,
            new AddCustomerTagActionSettings { CustomerId = custId, Tag = "vip", StoreId = storeB.Id.ToString() }))
            .Status.ShouldBe(ActionResultStatus.Success);

        (await RunMiddlewareAsync(
            new CheckCustomerSegmentAction(actionInfra, scopeFactory),
            MerchelloAutomateConstants.ActionAliases.CheckCustomerSegment,
            new CheckCustomerSegmentActionSettings { CustomerId = custId, SegmentId = segId, StoreId = storeB.Id.ToString() }))
            .Status.ShouldBe(ActionResultStatus.Success);

        (await RunMiddlewareAsync(
            new ManageCustomerSegmentAction(actionInfra, scopeFactory),
            MerchelloAutomateConstants.ActionAliases.ManageCustomerSegment,
            new ManageCustomerSegmentActionSettings { CustomerId = custId, SegmentId = segId, StoreId = storeB.Id.ToString() }))
            .Status.ShouldBe(ActionResultStatus.Success);

        (await RunMiddlewareAsync(
            new UpdateCustomerFlagsAction(actionInfra, scopeFactory),
            MerchelloAutomateConstants.ActionAliases.UpdateCustomerFlags,
            new UpdateCustomerFlagsActionSettings { CustomerId = custId, IsFlagged = "true", StoreId = storeB.Id.ToString() }))
            .Status.ShouldBe(ActionResultStatus.Success);

        // And targeting unauthorized Default Store is still rejected
        var denied = await RunMiddlewareAsync(
            new AddCustomerTagAction(actionInfra, scopeFactory),
            MerchelloAutomateConstants.ActionAliases.AddCustomerTag,
            new AddCustomerTagActionSettings { CustomerId = custId, Tag = "vip", StoreId = defaultStore.Id.ToString() });
        denied.Status.ShouldBe(ActionResultStatus.Failed);
        denied.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
    }

    [Fact]
    public async Task S12_11_ProcessRefundAction_ManualFullRefundOnPartiallyRefundedPayment_SubtractsPriorRefunds()
    {
        var paymentId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var originalPayment = new Payment
        {
            Id = paymentId,
            InvoiceId = invoiceId,
            Amount = 100m,
            CurrencyCode = "USD",
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            Refunds =
            [
                new Payment { Id = Guid.NewGuid(), InvoiceId = invoiceId, Amount = -30m, PaymentSuccess = true, PaymentType = PaymentType.PartialRefund },
                new Payment { Id = Guid.NewGuid(), InvoiceId = invoiceId, Amount = -10m, PaymentSuccess = false, PaymentType = PaymentType.PartialRefund }
            ]
        };

        decimal? recordedRefundAmount = null;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock.Setup(p => p.GetPaymentAsync(paymentId, It.IsAny<CancellationToken>())).ReturnsAsync(originalPayment);
        paymentServiceMock
            .Setup(p => p.RecordManualRefundAsync(It.IsAny<RecordManualRefundParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RecordManualRefundParameters, CancellationToken>((p, _) => recordedRefundAmount = p.Amount)
            .ReturnsAsync((RecordManualRefundParameters p, CancellationToken _) => new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = invoiceId,
                    Amount = -p.Amount,
                    CurrencyCode = "USD",
                    PaymentSuccess = true,
                    PaymentType = PaymentType.Refund
                }
            });

        var authorizerMock = new Mock<IMerchelloAutomateAuthorizer>();
        authorizerMock
            .Setup(a => a.AuthorizeRefundAsync(It.IsAny<ActionContext>(), paymentId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefundAuthorizationDecision { IsAllowed = true, EffectiveCap = EffectiveRefundCap.Unlimited });
        authorizerMock
            .Setup(a => a.ResolveServiceAccountAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMockUser(isAdmin: true, [], [MerchelloPermissions.Payments.Refund]));

        var result = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(authorizerMock.Object)
            .WithService(paymentServiceMock.Object)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = paymentId.ToString(),
                IsManualRefund = true,
                Amount = null,
                Reason = "Remaining balance refund"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        recordedRefundAmount.ShouldBe(70m);
    }

    private static IUser BuildMockUser(bool isAdmin, Guid[] groupKeys, string[] permissions)
    {
        var groups = groupKeys.Select((k, i) =>
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(k);
            g.SetupGet(x => x.Alias).Returns(isAdmin && i == 0 ? "admin" : $"group-{i}");
            g.SetupGet(x => x.AllowedSections).Returns([Constants.Sections.Merchello]);
            g.SetupGet(x => x.Permissions).Returns(new HashSet<string>(permissions));
            return g.Object;
        }).ToArray();

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(isAdmin ? "admin" : "staff");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }
}
