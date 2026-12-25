using Merchello.Composers;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// Who could issue gift cards with an AI assistant before the gift card permissions existed can still do that after
/// the upgrade. An assistant has the permissions of its user, so the user group needs the new permission.
/// </summary>
[Collection("Integration Tests")]
public class McpGiftCardPermissionBackfillTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Dictionary<string, string> _keyValues = [];
    private readonly IUserGroup _orderDesk = Group(MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write);
    private readonly IUserGroup _readers = Group(MerchelloPermissions.Orders.Read);
    private bool _savingFails;

    public McpGiftCardPermissionBackfillTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task AssistantsMayProposeChanges_GroupsThatChangeOrdersGetManageOnce()
    {
        await AddStoreAsync("closed", isEnabled: false, allowsProposals: false);
        await AddStoreAsync("open", isEnabled: true, allowsProposals: true);

        await StartSiteAsync();

        _orderDesk.Permissions.ShouldBe(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write, MerchelloPermissions.GiftCards.Manage],
            ignoreOrder: true);
        _readers.Permissions.ShouldBe([MerchelloPermissions.Orders.Read]);

        // What an administrator takes away afterwards stays away
        _orderDesk.Permissions.Remove(MerchelloPermissions.GiftCards.Manage);
        await StartSiteAsync();
        _orderDesk.Permissions.ShouldNotContain(MerchelloPermissions.GiftCards.Manage);
    }

    /// <summary>
    /// Nobody could issue a card this way, so nobody loses anything, and the permission allows more than that.
    /// </summary>
    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public async Task AssistantsMayNotProposeChanges_NobodyGetsMore(bool isEnabled, bool allowsProposals, bool isActive, bool hostAllowsMcp)
    {
        await AddStoreAsync("main", isEnabled, allowsProposals, isActive);

        await StartSiteAsync(hostAllowsMcp);

        _orderDesk.Permissions.ShouldNotContain(MerchelloPermissions.GiftCards.Manage);

        // Also not when assistants are allowed later
        await AddStoreAsync("later", isEnabled: true, allowsProposals: true);
        await StartSiteAsync();
        _orderDesk.Permissions.ShouldNotContain(MerchelloPermissions.GiftCards.Manage);
    }

    [Fact]
    public async Task GroupThatCouldNotBeSaved_IsTriedAgain()
    {
        await AddStoreAsync("open", isEnabled: true, allowsProposals: true);
        _savingFails = true;
        await StartSiteAsync();
        _orderDesk.Permissions.Remove(MerchelloPermissions.GiftCards.Manage);

        _savingFails = false;
        await StartSiteAsync();

        _orderDesk.Permissions.ShouldContain(MerchelloPermissions.GiftCards.Manage);
    }

    private async Task StartSiteAsync(bool hostAllowsMcp = true)
    {
        var groups = new Mock<IUserGroupService>();
        groups.Setup(s => s.GetAllAsync(0, 200)).ReturnsAsync(new PagedModel<IUserGroup>(2, [_orderDesk, _readers]));
        groups.Setup(s => s.GetAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid key) => new[] { _orderDesk, _readers }.SingleOrDefault(g => g.Key == key));
        groups.Setup(s => s.UpdateAsync(It.IsAny<IUserGroup>(), It.IsAny<Guid>()))
            .ReturnsAsync((IUserGroup group, Guid _) => _savingFails
                ? Attempt<IUserGroup, UserGroupOperationStatus>.Fail(UserGroupOperationStatus.CancelledByNotification, group)
                : Attempt<IUserGroup, UserGroupOperationStatus>.Succeed(UserGroupOperationStatus.Success, group));
        var keyValues = new Mock<IKeyValueService>();
        keyValues.Setup(k => k.GetValue(It.IsAny<string>())).Returns((string key) => _keyValues.GetValueOrDefault(key));
        keyValues.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) => _keyValues[key] = value);
        var handler = ActivatorUtilities.CreateInstance<EnsureMcpGiftCardPermissionsHandler>(
            _fixture.GetService<IServiceProvider>(),
            groups.Object,
            keyValues.Object,
            Mock.Of<IOptionsMonitor<McpOptions>>(o => o.CurrentValue == new McpOptions { AllowEnable = hostAllowsMcp }),
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run));

        await handler.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
        _keyValues[EnsureMcpGiftCardPermissionsHandler.BackfillStateKey].ShouldBe("true");
    }

    private async Task AddStoreAsync(string key, bool isEnabled, bool allowsProposals, bool isActive = true)
    {
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = key,
            DisplayName = key,
            IsActive = isActive,
            Mcp = new MerchelloStoreMcpSettings { Enabled = isEnabled, AllowWriteProposals = allowsProposals }
        });
        await db.SaveChangesAsync();
    }

    private static IUserGroup Group(params string[] permissions)
    {
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Key).Returns(Guid.NewGuid());
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        return group.Object;
    }
}
