using System.Text.Json;
using Merchello.Authorization.Mapping;
using Merchello.Authorization.Models;
using Merchello.Composers;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Persistence.Dtos;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// Post-audit backoffice authorization regressions:
/// BO-2 (store archive/reactivate via metadata update is administrator-only),
/// BO-4 (saved payment method by-ID endpoints respect the active store) and
/// BO-5 (currency-qualified refund caps survive the permission mapper and are guarded across all currency buckets).
/// </summary>
[Collection("Integration Tests")]
public class PostAuditBackofficeRbacTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly ServiceTestFixture _fixture;

    public PostAuditBackofficeRbacTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =====================================================
    // BO-2: PUT stores/{id} must not let a non-admin archive or reactivate a store
    // =====================================================

    [Fact]
    public async Task BO2_NonAdmin_UpdateStoreMetadata_CannotArchiveStoreByOmittingAllowedUserGroupKeys()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeB = await CreateStoreBAsync(multiStoreService);
        var controller = CreateStoresController(multiStoreService, isAdministrator: false);

        var result = await controller.UpdateStoreMetadata(storeB.Id, new UpdateStoreMetadataDto
        {
            DisplayName = storeB.DisplayName,
            IsActive = false,
            IsDefault = false,
            SortOrder = storeB.SortOrder,
            AllowedUserGroupKeys = null
        });

        result.ShouldBeOfType<ForbidResult>();
        (await multiStoreService.GetStoreByIdAsync(storeB.Id))!.IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task BO2_NonAdmin_UpdateStoreMetadata_CannotReactivateArchivedStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeB = await CreateStoreBAsync(multiStoreService);
        (await multiStoreService.ArchiveStoreAsync(storeB.Id)).Success.ShouldBeTrue();
        (await multiStoreService.GetStoreByIdAsync(storeB.Id))!.IsActive.ShouldBeFalse();

        var controller = CreateStoresController(multiStoreService, isAdministrator: false);

        var result = await controller.UpdateStoreMetadata(storeB.Id, new UpdateStoreMetadataDto
        {
            DisplayName = storeB.DisplayName,
            IsActive = true,
            IsDefault = false,
            SortOrder = storeB.SortOrder,
            AllowedUserGroupKeys = null
        });

        result.ShouldBeOfType<ForbidResult>();
        (await multiStoreService.GetStoreByIdAsync(storeB.Id))!.IsActive.ShouldBeFalse();
    }

    [Fact]
    public async Task BO2_NonAdmin_UpdateStoreMetadata_CanStillEditDisplayNameWhenActiveStateIsUnchanged()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeB = await CreateStoreBAsync(multiStoreService);
        var controller = CreateStoresController(multiStoreService, isAdministrator: false);

        var result = await controller.UpdateStoreMetadata(storeB.Id, new UpdateStoreMetadataDto
        {
            DisplayName = "Store B (renamed)",
            IsActive = true,
            IsDefault = false,
            SortOrder = storeB.SortOrder,
            AllowedUserGroupKeys = null
        });

        result.ShouldBeOfType<OkObjectResult>();
        var reloaded = (await multiStoreService.GetStoreByIdAsync(storeB.Id))!;
        reloaded.DisplayName.ShouldBe("Store B (renamed)");
        reloaded.IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task BO2_Administrator_UpdateStoreMetadata_CanArchiveAndReactivateStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeB = await CreateStoreBAsync(multiStoreService);
        var controller = CreateStoresController(multiStoreService, isAdministrator: true);

        var archive = await controller.UpdateStoreMetadata(storeB.Id, new UpdateStoreMetadataDto
        {
            DisplayName = storeB.DisplayName,
            IsActive = false,
            SortOrder = storeB.SortOrder
        });
        archive.ShouldBeOfType<OkObjectResult>();
        (await multiStoreService.GetStoreByIdAsync(storeB.Id))!.IsActive.ShouldBeFalse();

        var reactivate = await controller.UpdateStoreMetadata(storeB.Id, new UpdateStoreMetadataDto
        {
            DisplayName = storeB.DisplayName,
            IsActive = true,
            SortOrder = storeB.SortOrder
        });
        reactivate.ShouldBeOfType<OkObjectResult>();
        (await multiStoreService.GetStoreByIdAsync(storeB.Id))!.IsActive.ShouldBeTrue();
    }

    // =====================================================
    // BO-4: saved payment method by-ID endpoints must respect the active store
    // =====================================================

    [Fact]
    public async Task BO4_SavedPaymentMethodByIdEndpoints_Return404ForAnotherStoresMethod_AndRowSurvives()
    {
        var harness = await CreateSavedPaymentMethodHarnessAsync();

        using (harness.StoreContext.BeginScope(harness.StoreB.Id, harness.StoreB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await harness.Controller.GetPaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<NotFoundObjectResult>();
            (await harness.Controller.SetDefaultPaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<NotFoundObjectResult>();
            (await harness.Controller.DeletePaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<NotFoundObjectResult>();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var survivor = await _fixture.DbContext.SavedPaymentMethods.AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == harness.StoreAMethodId);
        survivor.ShouldNotBeNull("a store-B backoffice user must not be able to delete store A's vaulted method");
        survivor.IsDefault.ShouldBeFalse("a store-B backoffice user must not be able to change store A's default method");
        harness.StoreAProvider.Verify(
            p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BO4_SavedPaymentMethodByIdEndpoints_StillWorkInTheOwningStore()
    {
        var harness = await CreateSavedPaymentMethodHarnessAsync();

        using (harness.StoreContext.BeginScope(harness.StoreA.Id, harness.StoreA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var get = (await harness.Controller.GetPaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<OkObjectResult>();
            get.Value.ShouldBeOfType<SavedPaymentMethodDetailDto>().Id.ShouldBe(harness.StoreAMethodId);

            var setDefault = (await harness.Controller.SetDefaultPaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<OkObjectResult>();
            setDefault.Value.ShouldBeOfType<SavedPaymentMethodDetailDto>().IsDefault.ShouldBeTrue();

            (await harness.Controller.DeletePaymentMethod(harness.StoreAMethodId)).ShouldBeOfType<OkObjectResult>();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.SavedPaymentMethods.AsNoTracking().AnyAsync(m => m.Id == harness.StoreAMethodId))
            .ShouldBeFalse();
    }

    [Fact]
    public async Task BO4_SavedPaymentMethodByIdEndpoints_UnknownIdStillReturns404()
    {
        var harness = await CreateSavedPaymentMethodHarnessAsync();
        var unknownId = Guid.NewGuid();

        (await harness.Controller.GetPaymentMethod(unknownId)).ShouldBeOfType<NotFoundObjectResult>();
        (await harness.Controller.SetDefaultPaymentMethod(unknownId)).ShouldBeOfType<NotFoundObjectResult>();
        (await harness.Controller.DeletePaymentMethod(unknownId)).ShouldBeOfType<NotFoundObjectResult>();
    }

    // =====================================================
    // BO-5: currency-qualified refund caps
    // =====================================================

    [Theory]
    [InlineData("cap:10000@JPY")]
    [InlineData("cap:10000@JPY|invoice")]
    [InlineData("cap:250.5@EUR|invoice")]
    public void BO5_Mapper_RoundTripPreservesCapCurrency(string storedToken)
    {
        var mapper = CreateMapper();
        var granular = mapper.MapFromDto(new UserGroup2GranularPermissionDto
        {
            Context = MerchelloRefundCapGranularPermission.ContextType,
            Permission = storedToken
        });

        var presentation = mapper.MapManyAsync([granular]).Single()
            .ShouldBeOfType<MerchelloRefundCapPermissionPresentationModel>();
        presentation.Verbs.ShouldBe([storedToken]);

        mapper.MapToGranularPermissions(presentation).Single().Permission.ShouldBe(storedToken);
    }

    [Fact]
    public void BO5_Mapper_ClientEchoedCurrencyCodeIsHonouredEvenWhenTheVerbWasRebuiltWithoutIt()
    {
        var mapper = CreateMapper();
        var granular = new MerchelloRefundCapGranularPermission { Permission = "cap:10000@JPY|invoice" };

        // The Management API serializes the presentation model as camelCase JSON; the backoffice client echoes the
        // structured fields back and rebuilds "verbs" itself (without a currency qualifier).
        var wire = JsonSerializer.Serialize(
            mapper.MapManyAsync([granular]).Single().ShouldBeOfType<MerchelloRefundCapPermissionPresentationModel>(),
            WebJson);
        using var document = JsonDocument.Parse(wire);
        document.RootElement.GetProperty("currencyCode").GetString().ShouldBe("JPY");

        var echoed = JsonSerializer.Deserialize<MerchelloRefundCapPermissionPresentationModel>(
            """{"isUnlimited":false,"maxRefundAmount":10000,"enforcePerInvoiceCumulative":true,"currencyCode":"JPY","verbs":["cap:10000|invoice"]}""",
            WebJson)!;

        mapper.MapToGranularPermissions(echoed).Single().Permission.ShouldBe("cap:10000@JPY|invoice");
    }

    [Fact]
    public void BO5_Mapper_CapWithoutCurrencyStaysUnqualified()
    {
        var mapper = CreateMapper();
        var granular = new MerchelloRefundCapGranularPermission { Permission = "cap:150.25|invoice" };

        var presentation = mapper.MapManyAsync([granular]).Single()
            .ShouldBeOfType<MerchelloRefundCapPermissionPresentationModel>();

        presentation.Verbs.ShouldBe(["cap:150.25|invoice"]);
        mapper.MapToGranularPermissions(presentation).Single().Permission.ShouldBe("cap:150.25|invoice");
    }

    [Fact]
    public void BO5_Mapper_MultiCurrencyCapsAreNotCollapsedIntoOneCurrency()
    {
        var mapper = CreateMapper();
        IGranularPermission[] stored =
        [
            new MerchelloRefundCapGranularPermission { Permission = "cap:100@USD|invoice" },
            new MerchelloRefundCapGranularPermission { Permission = "cap:10000@JPY|invoice" }
        ];

        var roundTripped = mapper.MapManyAsync(stored)
            .SelectMany(mapper.MapToGranularPermissions)
            .Select(p => p.Permission)
            .ToList();

        roundTripped.ShouldBe(["cap:100@USD|invoice", "cap:10000@JPY|invoice"], ignoreOrder: true);
    }

    [Fact]
    public void BO5_Mapper_AggregatedUserCapCarriesItsCurrency()
    {
        var mapper = CreateMapper();
        var user = CreateRefundUser(
            "jpy-refunder",
            [new MerchelloRefundCapGranularPermission { Permission = "cap:10000@JPY|invoice" }]);

        var aggregated = mapper.AggregatePresentationModels(user, []).Single()
            .ShouldBeOfType<MerchelloRefundCapPermissionPresentationModel>();

        aggregated.MaxRefundAmount.ShouldBe(10000m);
        aggregated.Verbs.ShouldBe(["cap:10000@JPY|invoice"]);
    }

    [Fact]
    public async Task BO5_Guard_BlocksEscalationThatOnlyShowsUpInASecondaryCurrencyBucket()
    {
        var actor = CreateRefundUser(
            "support-lead",
            [new MerchelloRefundCapGranularPermission { Permission = "cap:100@USD|invoice" }]);

        var groupKey = Guid.NewGuid();
        var existing = CreateSavingGroup(
            groupKey,
            [new MerchelloRefundCapGranularPermission { Permission = "cap:50@USD|invoice" }]);
        // Primary (first) bucket is unchanged; the escalation is the extra, effectively unlimited EUR bucket.
        var saving = CreateSavingGroup(
            groupKey,
            [
                new MerchelloRefundCapGranularPermission { Permission = "cap:50@USD|invoice" },
                new MerchelloRefundCapGranularPermission { Permission = "cap:99999999@EUR" }
            ]);

        var notification = new UserGroupSavingNotification(saving, new EventMessages());
        await CreateGuard(actor, existing).HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task BO5_Guard_BlocksRaisingASecondaryCurrencyBucketAboveTheActorsCap()
    {
        var actor = CreateRefundUser(
            "support-lead",
            [
                new MerchelloRefundCapGranularPermission { Permission = "cap:100@USD|invoice" },
                new MerchelloRefundCapGranularPermission { Permission = "cap:80@EUR|invoice" }
            ]);

        var groupKey = Guid.NewGuid();
        var existing = CreateSavingGroup(
            groupKey,
            [
                new MerchelloRefundCapGranularPermission { Permission = "cap:50@USD|invoice" },
                new MerchelloRefundCapGranularPermission { Permission = "cap:10@EUR|invoice" }
            ]);
        var saving = CreateSavingGroup(
            groupKey,
            [
                new MerchelloRefundCapGranularPermission { Permission = "cap:50@USD|invoice" },
                new MerchelloRefundCapGranularPermission { Permission = "cap:5000@EUR|invoice" }
            ]);

        var notification = new UserGroupSavingNotification(saving, new EventMessages());
        await CreateGuard(actor, existing).HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task BO5_Guard_AllowsUnchangedMultiCurrencyCapsAndBucketsWithinTheActorsOwnCaps()
    {
        var actor = CreateRefundUser(
            "support-lead",
            [
                new MerchelloRefundCapGranularPermission { Permission = "cap:100@USD|invoice" },
                new MerchelloRefundCapGranularPermission { Permission = "cap:80@EUR|invoice" }
            ]);

        var groupKey = Guid.NewGuid();
        IGranularPermission[] unchangedCaps =
        [
            new MerchelloRefundCapGranularPermission { Permission = "cap:500@USD|invoice" },
            new MerchelloRefundCapGranularPermission { Permission = "cap:900@EUR|invoice" }
        ];

        // 1. Caps above the actor's own are left untouched (editing an unrelated group property) -> allowed.
        var unchanged = new UserGroupSavingNotification(
            CreateSavingGroup(groupKey, unchangedCaps),
            new EventMessages());
        await CreateGuard(actor, CreateSavingGroup(groupKey, unchangedCaps)).HandleAsync(unchanged, CancellationToken.None);
        unchanged.Cancel.ShouldBeFalse();

        // 2. Every incoming bucket is within the actor's cap for that same currency -> allowed.
        var withinCaps = new UserGroupSavingNotification(
            CreateSavingGroup(
                groupKey,
                [
                    new MerchelloRefundCapGranularPermission { Permission = "cap:60@USD|invoice" },
                    new MerchelloRefundCapGranularPermission { Permission = "cap:80@EUR|invoice" }
                ]),
            new EventMessages());
        await CreateGuard(
            actor,
            CreateSavingGroup(groupKey, [new MerchelloRefundCapGranularPermission { Permission = "cap:50@USD|invoice" }]))
            .HandleAsync(withinCaps, CancellationToken.None);
        withinCaps.Cancel.ShouldBeFalse();
    }

    // =====================================================
    // Harness
    // =====================================================

    private static async Task<MerchelloStore> CreateStoreBAsync(IMerchelloMultiStoreService multiStoreService)
    {
        var created = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b",
            StoreCurrencyCode = "USD",
            Hostname = "store-b.example.com"
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private StoresApiController CreateStoresController(IMerchelloMultiStoreService multiStoreService, bool isAdministrator)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(isAdministrator ? "admin" : "settings-writer");

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user.Object);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var permissions = new Mock<IMerchelloPermissionEvaluator>();
        permissions.Setup(p => p.IsAdministrator(user.Object)).Returns(isAdministrator);
        permissions.Setup(p => p.HasStoreAccess(user.Object, It.IsAny<MerchelloStore>())).Returns(true);

        return new StoresApiController(
            multiStoreService,
            permissions.Object,
            accessor.Object,
            _fixture.GetService<ICurrencyService>());
    }

    private sealed record SavedPaymentMethodHarness(
        SavedPaymentMethodsApiController Controller,
        StoreContext StoreContext,
        MerchelloStore StoreA,
        MerchelloStore StoreB,
        Guid StoreAMethodId,
        Mock<IPaymentProvider> StoreAProvider);

    private async Task<SavedPaymentMethodHarness> CreateSavedPaymentMethodHarnessAsync()
    {
        var defaultStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", DisplayName = "Default", IsDefault = true, IsActive = true };
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", DisplayName = "Store A", IsDefault = false, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", DisplayName = "Store B", IsDefault = false, IsActive = true };

        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: $"vault-{Guid.NewGuid():N}@example.com");
        var storeAMethod = dataBuilder.CreateSavedPaymentMethod(customer, providerAlias: "stripe", providerMethodId: "pm_store_a_001");
        storeAMethod.StoreId = storeA.Id;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext();
        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore.Setup(m => m.GetStoreByIdAsync(storeA.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStore.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStore.Setup(m => m.GetStoreByIdAsync(defaultStore.Id, It.IsAny<CancellationToken>())).ReturnsAsync(defaultStore);
        multiStore.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(defaultStore);

        // Store A vaults against its own Stripe override; every other store uses the Global Stripe account.
        var storeAProvider = CreateVaultProvider("Stripe Store A");
        var globalProvider = CreateVaultProvider("Stripe Global");
        var storeASetting = new PaymentProviderSetting { ProviderAlias = "stripe", StoreId = storeA.Id, IsEnabled = true, IsVaultingEnabled = true };
        var globalSetting = new PaymentProviderSetting { ProviderAlias = "stripe", StoreId = null, IsEnabled = true, IsVaultingEnabled = true };

        var providerManager = new Mock<IPaymentProviderManager>();
        providerManager
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
                !storeContext.IsDefaultStore && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId == storeA.Id
                    ? new RegisteredPaymentProvider(storeAProvider.Object, storeASetting)
                    : new RegisteredPaymentProvider(globalProvider.Object, globalSetting));

        var service = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManager.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _fixture.GetService<IPaymentService>(),
            storeContext,
            multiStore.Object);

        var controller = new SavedPaymentMethodsApiController(
            service,
            _fixture.GetService<ICustomerService>(),
            providerManager.Object);

        return new SavedPaymentMethodHarness(controller, storeContext, storeA, storeB, storeAMethod.Id, storeAProvider);
    }

    private static Mock<IPaymentProvider> CreateVaultProvider(string displayName)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = displayName,
            SupportsVaultedPayments = true
        });
        provider
            .Setup(p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return provider;
    }

    private static MerchelloPermissionEvaluator CreateEvaluator()
    {
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        return new MerchelloPermissionEvaluator(monitor.Object);
    }

    private static MerchelloRefundCapPermissionMapper CreateMapper() => new(CreateEvaluator());

    private static MerchelloUserGroupPrivilegeGuardHandler CreateGuard(IUser actor, IUserGroup existingGroup)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(actor);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var groupService = new Mock<IUserGroupService>();
        groupService.Setup(s => s.GetAsync(existingGroup.Key)).ReturnsAsync(existingGroup);

        return new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            CreateEvaluator(),
            groupService.Object,
            NullLogger<MerchelloUserGroupPrivilegeGuardHandler>.Instance);
    }

    private static IUser CreateRefundUser(string groupAlias, IEnumerable<IGranularPermission> caps)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns(groupAlias);
        group.SetupGet(g => g.Permissions).Returns(
            new HashSet<string>([MerchelloPermissions.Payments.Refund], StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>(caps));

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(groupAlias);
        user.SetupGet(u => u.AllowedSections).Returns([Merchello.Core.Constants.Sections.Merchello, "users"]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    private static IUserGroup CreateSavingGroup(Guid key, IEnumerable<IGranularPermission> caps)
    {
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Key).Returns(key);
        group.SetupGet(g => g.Alias).Returns("custom-group");
        group.SetupGet(g => g.HasIdentity).Returns(true);
        group.SetupGet(g => g.Permissions).Returns(
            new HashSet<string>([MerchelloPermissions.Payments.Refund], StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>(caps));
        return group.Object;
    }
}
