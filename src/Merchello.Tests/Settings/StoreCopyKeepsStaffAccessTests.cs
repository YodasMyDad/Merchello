using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A copy of a store opens with unrestricted staff access (AllowedUserGroupKeys is not copied), while still requiring administrator permission and access to the source store.
/// </summary>
[Collection("Integration Tests")]
public class StoreCopyKeepsStaffAccessTests : IClassFixture<ServiceTestFixture>
{
    private static readonly Guid AllowedGroup = Guid.NewGuid();
    private static readonly Guid OtherGroup = Guid.NewGuid();

    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _stores;

    public StoreCopyKeepsStaffAccessTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _stores = _fixture.GetService<IMerchelloMultiStoreService>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyOfALimitedStore_OpensToAllMerchelloStaff(bool administratorsBypass)
    {
        var source = await CreateLimitedStoreAsync();
        var evaluator = CreateEvaluator(administratorsBypass);
        var administrator = CreateUser(isAdministrator: true, AllowedGroup);

        var answer = await CopyAsync(evaluator, administrator, source.Id);

        var summary = answer.ShouldBeOfType<CreatedResult>().Value.ShouldBeOfType<StoreSummaryDto>();
        summary.AllowedUserGroupKeys.ShouldBeEmpty();
        var copy = (await _stores.GetStoreByIdAsync(summary.Id))!;
        evaluator.HasStoreAccess(administrator, copy).ShouldBeTrue();
        evaluator.HasStoreAccess(CreateUser(isAdministrator: false, AllowedGroup), copy).ShouldBeTrue();
        evaluator.HasStoreAccess(CreateUser(isAdministrator: false, OtherGroup), copy).ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == summary.Id)).AllowedUserGroupKeys.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhoMayNotChangeTheLimit_CannotCopyTheStore()
    {
        var source = await CreateLimitedStoreAsync();
        var storesBefore = (await _stores.GetAllStoresAsync()).Count;

        // May open the store, but only an administrator may change who opens it
        (await CopyAsync(CreateEvaluator(true), CreateUser(isAdministrator: false, AllowedGroup), source.Id)).ShouldBeOfType<ForbidResult>();
        // An administrator who may not open the store, on a site where administrators have no automatic access
        (await CopyAsync(CreateEvaluator(false), CreateUser(isAdministrator: true, OtherGroup), source.Id)).ShouldBeOfType<ForbidResult>();

        (await _stores.GetAllStoresAsync()).Count.ShouldBe(storesBefore);
    }

    [Fact]
    public async Task NewStoreAndCopyOfAnOpenStore_AreOpenToAllStaff()
    {
        var source = await CreateStoreAsync("open");
        var copy = await CreateStoreAsync("open-copy", source.Id);

        source.AllowedUserGroupKeys.ShouldBeEmpty();
        copy.AllowedUserGroupKeys.ShouldBeEmpty();
    }

    private async Task<MerchelloStore> CreateLimitedStoreAsync()
    {
        var store = await CreateStoreAsync("limited");
        var changed = await _stores.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = store.Id,
            AddAllowedUserGroupKeys = [AllowedGroup],
            CanChangeAdministratorFields = true
        });
        changed.Success.ShouldBeTrue();
        return changed.ResultObject!;
    }

    private async Task<MerchelloStore> CreateStoreAsync(string key, Guid? copyOf = null)
    {
        var created = await _stores.CreateStoreAsync(new CreateStoreParameters { DisplayName = key, StoreKey = key, CloneFromStoreId = copyOf });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private Task<IActionResult> CopyAsync(IMerchelloPermissionEvaluator evaluator, IUser user, Guid sourceId)
    {
        var accessor = Mock.Of<IBackOfficeSecurityAccessor>(a => a.BackOfficeSecurity == Mock.Of<IBackOfficeSecurity>(s => s.CurrentUser == user));
        var controller = new StoresApiController(_stores, evaluator, accessor, _fixture.GetService<ICurrencyService>());
        return controller.CreateStore(new CreateStoreDto { DisplayName = "Copy", StoreKey = "copy", CloneFromStoreId = sourceId });
    }

    private static MerchelloPermissionEvaluator CreateEvaluator(bool administratorsBypass) =>
        new(Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(m =>
            m.CurrentValue == new MerchelloAuthorizationOptions { AdministratorsBypassGranularPermissions = administratorsBypass }));

    private static IUser CreateUser(bool isAdministrator, Guid groupKey)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Key).Returns(groupKey);
        group.SetupGet(g => g.Alias).Returns(isAdministrator ? Umbraco.Cms.Core.Constants.Security.AdminGroupAlias : "staff");
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
