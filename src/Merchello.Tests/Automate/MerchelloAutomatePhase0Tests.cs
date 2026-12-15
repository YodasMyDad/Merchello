using System.Reflection;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Automate;

public class MerchelloAutomatePhase0Tests
{
    [Fact]
    public void AllTriggersAndActions_HaveRequiredSection_Group_UniqueMerchelloAliases_AndPermissionAttribute()
    {
        var assembly = typeof(OrderCreatedTrigger).Assembly;

        var triggerTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ITrigger).IsAssignableFrom(t))
            .ToList();
        var actionTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAction).IsAssignableFrom(t))
            .ToList();

        triggerTypes.ShouldNotBeEmpty();
        actionTypes.ShouldNotBeEmpty();

        var triggerAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in triggerTypes)
        {
            var attr = type.GetCustomAttribute<TriggerAttribute>();
            attr.ShouldNotBeNull($"Trigger {type.Name} must declare [Trigger].");
            attr.Alias.ShouldStartWith(MerchelloAutomateConstants.AliasPrefix);
            attr.Group.ShouldBe(MerchelloAutomateConstants.Group);
            attr.Description.ShouldNotBeNullOrWhiteSpace();
            attr.RequiredSections.ShouldNotBeNull();
            attr.RequiredSections.ShouldContain(Merchello.Core.Constants.Sections.Merchello);
            triggerAliases.Add(attr.Alias).ShouldBeTrue($"Duplicate trigger alias '{attr.Alias}'.");
        }

        var actionAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in actionTypes)
        {
            var attr = type.GetCustomAttribute<ActionAttribute>();
            attr.ShouldNotBeNull($"Action {type.Name} must declare [Action].");
            attr.Alias.ShouldStartWith(MerchelloAutomateConstants.AliasPrefix);
            attr.Group.ShouldBe(MerchelloAutomateConstants.Group);
            attr.Description.ShouldNotBeNullOrWhiteSpace();
            attr.RequiredSections.ShouldNotBeNull();
            attr.RequiredSections.ShouldContain(Merchello.Core.Constants.Sections.Merchello);
            actionAliases.Add(attr.Alias).ShouldBeTrue($"Duplicate action alias '{attr.Alias}'.");

            var permAttr = type.GetCustomAttribute<MerchelloRequiredPermissionAttribute>();
            permAttr.ShouldNotBeNull($"Action {type.Name} must declare [MerchelloRequiredPermission].");
        }
    }

    [Fact]
    public void AllTriggersActionsAndMiddleware_CanBeConstructedAsSingletons_WithValidateScopesEnabled()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<MerchelloAutomateOptions>();
        services.AddSingleton(new Mock<IEditableModelResolver>().Object);
        services.AddSingleton<ActionInfrastructure>();
        services.AddSingleton<TriggerInfrastructure>();
        services.AddSingleton<IMerchelloAutomateAuthorizer, MerchelloAutomateAuthorizer>();
        services.AddSingleton<MerchelloAutomateAuthorizationMiddleware>();
        services.AddSingleton<MerchelloTriggerDispatchAuthorizer>();

        // Register Merchello services as Scoped to prove no singleton captures a scoped service.
        services.AddScoped(_ => new Mock<IInvoiceService>().Object);
        services.AddScoped(_ => new Mock<IWarehouseService>().Object);
        services.AddScoped(_ => new Mock<IMerchelloPermissionEvaluator>().Object);
        services.AddScoped(_ => new Mock<IRefundAuthorizationService>().Object);

        var assembly = typeof(OrderCreatedTrigger).Assembly;
        var discoverableTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && (typeof(ITrigger).IsAssignableFrom(t) || typeof(IAction).IsAssignableFrom(t)))
            .ToList();

        foreach (var type in discoverableTypes)
        {
            services.AddSingleton(type);
        }

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        provider.GetRequiredService<IMerchelloAutomateAuthorizer>().ShouldNotBeNull();
        provider.GetRequiredService<MerchelloAutomateAuthorizationMiddleware>().ShouldNotBeNull();
        provider.GetRequiredService<MerchelloTriggerDispatchAuthorizer>().ShouldNotBeNull();

        foreach (var type in discoverableTypes)
        {
            provider.GetRequiredService(type).ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task GetOrderAction_ReturnsFoundOutcome_WithOrderDetails()
    {
        var orderId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        var order = new Order
        {
            Id = orderId,
            InvoiceId = invoiceId,
            Invoice = new Invoice { Id = invoiceId, InvoiceNumber = "INV-1001" },
            WarehouseId = warehouseId,
            Status = OrderStatus.ReadyToFulfill,
            ShippingCost = 9.95m,
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), Sku = "TEE-BLK-M", Name = "Black Tee", Quantity = 2, Amount = 25m }
            ]
        };

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(order);

        var warehouseService = new Mock<IWarehouseService>();
        warehouseService
            .Setup(s => s.GetWarehouseByIdAsync(warehouseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Warehouse { Id = warehouseId, Name = "Main UK Warehouse" });

        var harness = ActionTestHarness.For<GetOrderAction>()
            .WithService(invoiceService.Object)
            .WithService(warehouseService.Object)
            .WithSettings(new GetOrderActionSettings { OrderId = orderId.ToString() });

        var outcomes = await harness.GetOutcomesAsync();
        outcomes.Select(o => o.Key).ShouldBe([MerchelloAutomateConstants.Outcomes.Found, MerchelloAutomateConstants.Outcomes.NotFound]);

        var routed = await harness.ExecuteWithOutcomeAsync();
        routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Found);
        routed.Result.Status.ShouldBe(ActionResultStatus.Success);

        var output = routed.Result.OutputData.ShouldBeOfType<GetOrderActionOutput>();
        output.Found.ShouldBeTrue();
        output.InvoiceNumber.ShouldBe("INV-1001");
        output.WarehouseName.ShouldBe("Main UK Warehouse");
        output.LineItems.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GetOrderAction_ReturnsNotFoundOutcome_WhenOrderMissing()
    {
        var orderId = Guid.NewGuid();
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Order?)null);

        var routed = await ActionTestHarness.For<GetOrderAction>()
            .WithService(invoiceService.Object)
            .WithSettings(new GetOrderActionSettings { OrderId = orderId.ToString() })
            .ExecuteWithOutcomeAsync();

        routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.NotFound);
        routed.Result.Status.ShouldBe(ActionResultStatus.Success);
        routed.Result.OutputData.ShouldBeOfType<GetOrderActionOutput>().Found.ShouldBeFalse();
    }

    [Fact]
    public async Task BridgeHandler_HasPriority2250_AndSkipsWhenSeedDataInstalling()
    {
        var priorityAttr = typeof(MerchelloAutomateNotificationBridgeHandler)
            .GetCustomAttribute<NotificationHandlerPriorityAttribute>();
        priorityAttr.ShouldNotBeNull();
        priorityAttr.Priority.ShouldBe(2250);

        var eventAggregator = new Mock<IEventAggregator>();
        var seedState = new Mock<ISeedDataInstallationState>();
        seedState.SetupGet(s => s.IsInstalling).Returns(true);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        using var provider = new ServiceCollection().BuildServiceProvider();

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            seedDataInstallationState: seedState.Object);

        await handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid() }), CancellationToken.None);

        eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCreatedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AuthorizationMiddleware_BlocksAction_WhenServiceAccountLacksGranularPermission()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Username).Returns("automate-bot");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.HasSectionAccess(user.Object)).Returns(true);
        evaluator.Setup(e => e.HasPermission(user.Object, MerchelloPermissions.Orders.Read)).Returns(false);

        var scopeServices = new ServiceCollection();
        scopeServices.AddScoped(_ => evaluator.Object);
        using var scopeProvider = scopeServices.BuildServiceProvider();

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions());

        var resolver = new Mock<Umbraco.Automate.Core.Security.IWorkspaceServiceAccountResolver>();
        var workspaceId = Guid.NewGuid();
        resolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user.Object);

        var authorizer = new MerchelloAutomateAuthorizer(
            scopeProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            resolver.Object);

        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizer);

        var action = new GetOrderAction(
            new ActionInfrastructure(new Mock<IEditableModelResolver>().Object),
            scopeProvider.GetRequiredService<IServiceScopeFactory>());

        var automationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var context = new ActionContext
        {
            AutomationId = automationId,
            RunId = runId,
            StepId = Guid.NewGuid(),
            ActionAlias = MerchelloAutomateConstants.ActionAliases.GetOrder,
            Action = action,
            ExecutionContext = new AutomationExecutionContext
            {
                ServiceAccountKey = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                WorkspaceName = "Test Workspace",
                AutomationId = automationId,
                AutomationName = "Test Automation",
                RunId = runId,
                InitiatorType = TriggerInitiatorType.System,
                AllowedConnections = []
            }
        };

        var nextCalled = false;
        var result = await middleware.ApplyAsync(
            context,
            (_, _) =>
            {
                nextCalled = true;
                return Task.FromResult(ActionResult.Success());
            },
            CancellationToken.None);

        nextCalled.ShouldBeFalse();
        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
    }
}
