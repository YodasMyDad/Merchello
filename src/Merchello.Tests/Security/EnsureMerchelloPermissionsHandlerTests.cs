using Merchello.Composers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Xunit;

namespace Merchello.Tests.Security;

public class EnsureMerchelloPermissionsHandlerTests
{
    private static Mock<IUserGroup> CreateMockGroup(
        string alias,
        IEnumerable<string> sections,
        IEnumerable<string> permissions)
    {
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Alias).Returns(alias);
        group.SetupGet(g => g.AllowedSections).Returns(sections.ToList());
        var permSet = new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase);
        group.SetupGet(g => g.Permissions).Returns(permSet);
        return group;
    }

    [Fact]
    public async Task HandleAsync_BackfillsExistingMerchelloGroupsOnceAndSetsMarker()
    {
        var merchelloGroup = CreateMockGroup("store-staff", [Merchello.Core.Constants.Sections.Merchello], ["A"]);
        var alreadyConfiguredGroup = CreateMockGroup("support", [Merchello.Core.Constants.Sections.Merchello], [MerchelloPermissions.Orders.Read]);
        var unrelatedGroup = CreateMockGroup("writers", ["content"], ["A"]);

        var userGroupService = new Mock<IUserGroupService>();
        userGroupService
            .Setup(s => s.GetAllAsync(0, 200))
            .ReturnsAsync(new PagedModel<IUserGroup>(3, [merchelloGroup.Object, alreadyConfiguredGroup.Object, unrelatedGroup.Object]));
        userGroupService
            .Setup(s => s.UpdateAsync(It.IsAny<IUserGroup>(), It.IsAny<Guid>()))
            .ReturnsAsync((IUserGroup g, Guid _) => Attempt<IUserGroup, UserGroupOperationStatus>.Succeed(UserGroupOperationStatus.Success, g));

        string? storedValue = null;
        var keyValueService = new Mock<IKeyValueService>();
        keyValueService.Setup(k => k.GetValue(EnsureMerchelloPermissionsHandler.KeyValueKey))
            .Returns(() => storedValue);
        keyValueService.Setup(k => k.SetValue(EnsureMerchelloPermissionsHandler.KeyValueKey, It.IsAny<string>()))
            .Callback<string, string>((_, v) => storedValue = v);

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Run);

        var handler = new EnsureMerchelloPermissionsHandler(
            userGroupService.Object,
            keyValueService.Object,
            runtimeState.Object,
            Mock.Of<ILogger<EnsureMerchelloPermissionsHandler>>());

        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        // store-staff gets all 18 verbs backfilled; support keeps its single verb; writers untouched
        merchelloGroup.Object.Permissions.Count(MerchelloPermissions.IsMerchelloPermission).ShouldBe(18);
        alreadyConfiguredGroup.Object.Permissions.Count(MerchelloPermissions.IsMerchelloPermission).ShouldBe(1);
        unrelatedGroup.Object.Permissions.Any(MerchelloPermissions.IsMerchelloPermission).ShouldBeFalse();
        userGroupService.Verify(s => s.UpdateAsync(merchelloGroup.Object, It.IsAny<Guid>()), Times.Once);
        storedValue.ShouldBe("true");

        // Second run is a no-op because marker is set (manual revocations respected!)
        merchelloGroup.Object.Permissions.Remove(MerchelloPermissions.Settings.Write);
        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        merchelloGroup.Object.Permissions.ShouldNotContain(MerchelloPermissions.Settings.Write);
        userGroupService.Verify(s => s.GetAllAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Once);
    }
}
