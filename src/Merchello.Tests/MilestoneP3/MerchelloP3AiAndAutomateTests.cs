using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.MilestoneP3;

[Collection("Integration Tests")]
public class MerchelloP3AiAndAutomateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public MerchelloP3AiAndAutomateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task MerchelloAI_ListStoresTool_IsSingletonSafe_EnforcesRbacAndFiltersRestrictedStores()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = _fixture.GetService<IMerchelloPermissionEvaluator>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukGroupKey = Guid.NewGuid();
        var otherGroupKey = Guid.NewGuid();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Private Store",
            StoreKey = "uk-private",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = ukStore.Id,
            DisplayName = ukStore.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [ukGroupKey]
        })).Success.ShouldBeTrue();

        // 1. Unauthorized user without Settings.Read is rejected
        var denyAuth = new Mock<IMerchelloAIToolAuthorizer>();
        denyAuth.Setup(a => a.HasPermission(MerchelloPermissions.Settings.Read)).Returns(false);
        var denyScopeFactory = BuildAiScopeFactory(denyAuth.Object, multiStoreService, storeContext);

        var denyJson = JsonSerializer.Serialize(await ((IAITool)new ListStoresTool(denyScopeFactory))
            .ExecuteAsync(null, CancellationToken.None));
        denyJson.ShouldContain("unauthorized");

        // 2. Non-admin user with Settings.Read but NOT in ukGroupKey sees Default store only (NOT UK Private)
        var nonUkUser = BuildMockUser(isAdmin: false, groupKeys: [otherGroupKey], permissions: [MerchelloPermissions.Settings.Read]);
        var nonUkAuthorizer = new MerchelloAIToolAuthorizer(
            BuildBackOfficeAccessor(nonUkUser),
            permissionEvaluator,
            multiStoreService);
        var nonUkScopeFactory = BuildAiScopeFactory(nonUkAuthorizer, multiStoreService, storeContext);

        var nonUkJson = JsonSerializer.Serialize(await ((IAITool)new ListStoresTool(nonUkScopeFactory))
            .ExecuteAsync(null, CancellationToken.None));
        nonUkJson.ShouldContain("\"totalAccessible\":1");
        nonUkJson.ShouldContain("\"storeKey\":\"default\"");
        nonUkJson.ShouldNotContain("uk-private");

        // 3. Admin sees BOTH stores
        var adminUser = BuildMockUser(isAdmin: true, groupKeys: [otherGroupKey], permissions: []);
        var adminAuthorizer = new MerchelloAIToolAuthorizer(
            BuildBackOfficeAccessor(adminUser),
            permissionEvaluator,
            multiStoreService);
        var adminScopeFactory = BuildAiScopeFactory(adminAuthorizer, multiStoreService, storeContext);

        var adminJson = JsonSerializer.Serialize(await ((IAITool)new ListStoresTool(adminScopeFactory))
            .ExecuteAsync(null, CancellationToken.None));
        adminJson.ShouldContain("\"totalAccessible\":2");
        adminJson.ShouldContain("\"storeKey\":\"uk-private\"");
        adminJson.ShouldContain("\"isMultiStore\":true");
    }

    [Fact]
    public async Task MerchelloAutomate_OrderCreatedTrigger_BridgesStoreIdAndFiltersByOptionalStoreId()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        MerchelloAutomateOrderCreatedNotification? bridged = null;
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateOrderCreatedNotification, CancellationToken>((n, _) => bridged = n)
            .Returns(Task.CompletedTask);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            WarehouseId = Guid.NewGuid(),
            StoreId = storeAId,
            Status = OrderStatus.Pending,
            DateCreated = DateTime.UtcNow,
            Invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                InvoiceNumber = "INV-STOREA-1",
                StoreId = storeAId,
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 120m,
                TotalInStoreCurrency = 120m
            }
        };

        await bridge.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);

        bridged.ShouldNotBeNull();
        bridged.StoreId.ShouldBe(storeAId);

        var triggerInfra = new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object);
        var trigger = new OrderCreatedTrigger(triggerInfra);
        var mappedEvent = trigger.MapEvent(bridged).Single().ShouldBeOfType<TriggerEvent<OrderCreatedTriggerOutput>>();
        var output = mappedEvent.Output.ShouldNotBeNull();
        output.StoreId.ShouldBe(storeAId);

        // Empty StoreId setting matches ALL stores (zero breaking change for existing workflows)
        ((ITrigger)trigger).CanHandle(output, new OrderCreatedTriggerSettings { StoreId = null }).ShouldBeTrue();
        ((ITrigger)trigger).CanHandle(output, new OrderCreatedTriggerSettings { StoreId = string.Empty }).ShouldBeTrue();

        // Specific StoreId matches matching store and filters out non-matching store
        ((ITrigger)trigger).CanHandle(output, new OrderCreatedTriggerSettings { StoreId = storeAId.ToString() }).ShouldBeTrue();
        ((ITrigger)trigger).CanHandle(output, new OrderCreatedTriggerSettings { StoreId = storeBId.ToString() }).ShouldBeFalse();
    }

    [Fact]
    public async Task MerchelloAutomate_Authorizer_EnforcesPerStoreAccess_And_ActionBaseEntersStoreScope()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var ukGroupKey = Guid.NewGuid();
        var otherGroupKey = Guid.NewGuid();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Automate Store",
            StoreKey = "uk-auto",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = ukStore.Id,
            DisplayName = ukStore.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [ukGroupKey]
        })).Success.ShouldBeTrue();

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var authorizer = new MerchelloAutomateAuthorizer(
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object);

        var deniedAccount = BuildMockUser(isAdmin: false, groupKeys: [otherGroupKey], permissions: [MerchelloPermissions.Orders.Read]);
        var allowedAccount = BuildMockUser(isAdmin: false, groupKeys: [ukGroupKey], permissions: [MerchelloPermissions.Orders.Read]);
        var adminAccount = BuildMockUser(isAdmin: true, groupKeys: [otherGroupKey], permissions: []);

        var deniedResult = await authorizer.AuthorizeStoreAccessAsync(deniedAccount, ukStore.Id);
        deniedResult.Authorized.ShouldBeFalse();

        var allowedResult = await authorizer.AuthorizeStoreAccessAsync(allowedAccount, ukStore.Id);
        allowedResult.Authorized.ShouldBeTrue();

        var adminResult = await authorizer.AuthorizeStoreAccessAsync(adminAccount, ukStore.Id);
        adminResult.Authorized.ShouldBeTrue();

        // Verify StorePicker editor UI alias constant matches frontend manifest
        MerchelloAutomateConstants.EditorUiAliases.StorePicker.ShouldBe("Merchello.PropertyEditorUi.StorePicker");

        // Verify MerchelloActionBase enters store scope cleanly (including nested DI scopes) and restores ambient scope on dispose
        var actionInfra = new ActionInfrastructure(new Mock<IEditableModelResolver>().Object);
        var probeAction = new StoreScopeProbeAction(actionInfra, _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>());
        var (scopedStoreId, nestedStoreId, failure) = await probeAction.ProbeStoreScopeAsync(ukStore.Id.ToString());
        failure.ShouldBeNull();
        scopedStoreId.ShouldBe(ukStore.Id);
        nestedStoreId.ShouldBe(ukStore.Id);
        storeContext.CurrentStoreId.ShouldBe(Guid.Empty);

        var (_, _, unknownFailure) = await probeAction.ProbeStoreScopeAsync("non-existent-store");
        unknownFailure.ShouldNotBeNull();
    }

    [Action("merchello.test.storeScopeProbe", "Test Store Scope Probe")]
    private sealed class StoreScopeProbeAction(
        ActionInfrastructure infrastructure,
        IServiceScopeFactory serviceScopeFactory)
        : MerchelloActionBase<StoreScopeProbeSettings, StoreScopeProbeOutput>(infrastructure, serviceScopeFactory)
    {
        public async Task<(Guid? ScopedStoreId, Guid? NestedStoreId, ActionResult? Failure)> ProbeStoreScopeAsync(string? storeId)
        {
            using var scope = ServiceScopeFactory.CreateScope();
            Guid? sameScopeId = null;
            Guid? nestedScopeId = null;

            var result = await RunInOptionalStoreScopeAsync(
                scope.ServiceProvider,
                storeId,
                () =>
                {
                    sameScopeId = scope.ServiceProvider.GetRequiredService<IStoreContext>().CurrentStoreId;
                    using var nestedScope = ServiceScopeFactory.CreateScope();
                    nestedScopeId = nestedScope.ServiceProvider.GetRequiredService<IStoreContext>().CurrentStoreId;
                    return Task.FromResult(Success(new StoreScopeProbeOutput()));
                },
                CancellationToken.None);

            return (sameScopeId, nestedScopeId, result.Status == ActionResultStatus.Success ? null : result);
        }

        public override Task<ActionResult> ExecuteAsync(
            ActionContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Success(new StoreScopeProbeOutput()));
    }

    private sealed class StoreScopeProbeSettings;
    private sealed class StoreScopeProbeOutput;

    private static IServiceScopeFactory BuildAiScopeFactory(
        IMerchelloAIToolAuthorizer authorizer,
        IMerchelloMultiStoreService multiStoreService,
        IStoreContext storeContext)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer);
        services.AddScoped(_ => multiStoreService);
        services.AddScoped(_ => storeContext);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static IBackOfficeSecurityAccessor BuildBackOfficeAccessor(IUser user)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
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
