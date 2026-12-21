using System.Security.Claims;
using Merchello.Composers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Security;

public class MerchelloUserGroupPrivilegeGuardHandlerTests
{
    private static MerchelloUserGroupPrivilegeGuardHandler CreateHandler(
        IUser? currentUser,
        IUserGroup? existingGroup = null)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(currentUser);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var groupService = new Mock<IUserGroupService>();
        if (existingGroup != null)
        {
            groupService.Setup(s => s.GetAsync(existingGroup.Key)).ReturnsAsync(existingGroup);
        }

        return new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            groupService.Object,
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>());
    }

    private static IUser CreateUser(
        string groupAlias,
        IEnumerable<string> verbs,
        IEnumerable<IGranularPermission>? granular = null)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns(groupAlias);
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(verbs, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(
            granular != null ? new HashSet<IGranularPermission>(granular) : new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("delegate-manager");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello, "users"]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    private static IUserGroup CreateSavingGroup(
        Guid key,
        bool hasIdentity,
        IEnumerable<string> verbs,
        IEnumerable<IGranularPermission>? granular = null)
    {
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Key).Returns(key);
        group.SetupGet(g => g.Alias).Returns("custom-group");
        group.SetupGet(g => g.HasIdentity).Returns(hasIdentity);
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(verbs, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(
            granular != null ? new HashSet<IGranularPermission>(granular) : new HashSet<IGranularPermission>());
        return group.Object;
    }

    [Fact]
    public async Task HandleAsync_BlocksNonAdminGrantingVerbTheyDoNotHold()
    {
        var actor = CreateUser("support-lead", [MerchelloPermissions.Orders.Read]);
        var saving = CreateSavingGroup(Guid.NewGuid(), false, [MerchelloPermissions.Settings.Write]);
        var handler = CreateHandler(actor);
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_BlocksNonAdminRaisingRefundCapAboveOwnCap()
    {
        var actor = CreateUser(
            "support-lead",
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:100|invoice" }]);

        var existingKey = Guid.NewGuid();
        var existing = CreateSavingGroup(
            existingKey,
            true,
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:50|invoice" }]);
        var saving = CreateSavingGroup(
            existingKey,
            true,
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:500|invoice" }]);

        var handler = CreateHandler(actor, existing);
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_AllowsAdminToGrantAnyVerbAndUnlimitedCap()
    {
        var admin = CreateUser(Umbraco.Cms.Core.Constants.Security.AdminGroupAlias, []);
        var saving = CreateSavingGroup(Guid.NewGuid(), false, MerchelloPermissions.All);
        var handler = CreateHandler(admin);
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_BlocksNonAdminSwitchingOffCumulativeConstraintEvenWithLowerCap()
    {
        // SEC-04: Actor has $100 cumulative cap; switching a group to $99.99 non-cumulative would allow
        // unlimited refunds on one invoice by splitting into multiple calls.
        var actor = CreateUser(
            "support-lead",
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:100|invoice" }]);

        var existingKey = Guid.NewGuid();
        var existing = CreateSavingGroup(
            existingKey,
            true,
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:50|invoice" }]);
        var saving = CreateSavingGroup(
            existingKey,
            true,
            [MerchelloPermissions.Payments.Refund],
            [new MerchelloRefundCapGranularPermission { Permission = "cap:99.99" }]);

        var handler = CreateHandler(actor, existing);
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_FailsClosedWhenExceptionThrownDuringValidation()
    {
        // SEC-04: Any unexpected exception while evaluating privilege boundaries must cancel the save.
        var actor = CreateUser("support-lead", [MerchelloPermissions.Orders.Read]);
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: true, [MerchelloPermissions.Orders.Write]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(actor);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var throwingGroupService = new Mock<IUserGroupService>();
        throwingGroupService
            .Setup(s => s.GetAsync(It.IsAny<Guid>()))
            .ThrowsAsync(new InvalidOperationException("Simulated database failure"));

        var handler = new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            throwingGroupService.Object,
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>());
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_04_HandleAsync_WhenBackOfficeSecurityCurrentUserIsNull_FallsBackToAuthorizationHelperAndBlocksNonAdmin()
    {
        var actor = CreateUser("support-lead", [MerchelloPermissions.Orders.Read]);
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: false, [MerchelloPermissions.Settings.Write]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns((IUser?)null);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "delegate-manager")], "OpenIddict"));
        var httpContext = new DefaultHttpContext { User = principal };
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(httpContext);

        IUser? resolvedUser = actor;
        var authHelper = new Mock<IAuthorizationHelper>();
        authHelper.Setup(h => h.TryGetUmbracoUser(principal, out resolvedUser)).Returns(true);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var handler = new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            Mock.Of<IUserGroupService>(),
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>(),
            httpContextAccessor.Object,
            authHelper.Object);

        var notification = new UserGroupSavingNotification(saving, new EventMessages());
        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_04_HandleAsync_WhenAuthenticatedHttpRequestCannotResolveBackOfficeUser_FailsClosed()
    {
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: false, [MerchelloPermissions.Settings.Write]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns((IUser?)null);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "orphan-bearer")], "OpenIddict"));
        var httpContext = new DefaultHttpContext { User = principal };
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(httpContext);

        IUser? unresolvedUser = null;
        var authHelper = new Mock<IAuthorizationHelper>();
        authHelper.Setup(h => h.TryGetUmbracoUser(principal, out unresolvedUser)).Returns(false);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var handler = new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            Mock.Of<IUserGroupService>(),
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>(),
            httpContextAccessor.Object,
            authHelper.Object);

        var notification = new UserGroupSavingNotification(saving, new EventMessages());
        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_04_HandleAsync_WhenUnauthenticatedHttpRequestTouchesMerchelloPermissions_FailsClosed()
    {
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: false, [MerchelloPermissions.Orders.Read]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns((IUser?)null);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var httpContext = new DefaultHttpContext();
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(httpContext);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var handler = new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            Mock.Of<IUserGroupService>(),
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>(),
            httpContextAccessor.Object,
            Mock.Of<IAuthorizationHelper>());

        var notification = new UserGroupSavingNotification(saving, new EventMessages());
        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_04_HandleAsync_WhenNoHttpContextAndCurrentUserIsNull_AllowsSystemStartupOperation()
    {
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: false, [MerchelloPermissions.Orders.Read]);
        var handler = CreateHandler(currentUser: null);
        var notification = new UserGroupSavingNotification(saving, new EventMessages());

        await handler.HandleAsync(notification, CancellationToken.None);

        notification.Cancel.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_WhenUnauthenticatedHttpRequestRunsInsideTrustedStartupScope_AllowsAndRestoresFailClosedAfterDispose()
    {
        var saving = CreateSavingGroup(Guid.NewGuid(), hasIdentity: true, MerchelloPermissions.All);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns((IUser?)null);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/umbraco/management/api/v1/install/setup";
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(httpContext);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var handler = new MerchelloUserGroupPrivilegeGuardHandler(
            accessor.Object,
            evaluator,
            Mock.Of<IUserGroupService>(),
            Mock.Of<ILogger<MerchelloUserGroupPrivilegeGuardHandler>>(),
            httpContextAccessor.Object,
            Mock.Of<IAuthorizationHelper>());

        // Inside nested trusted startup scopes (e.g., interactive Umbraco installer in-process restart),
        // EnsureAdminSectionAccessHandler / EnsureMerchelloPermissionsHandler must be allowed to seed Administrators.
        using (MerchelloUserGroupPrivilegeGuardHandler.BeginTrustedStartupScope())
        {
            using (MerchelloUserGroupPrivilegeGuardHandler.BeginTrustedStartupScope())
            {
                var nestedNotification = new UserGroupSavingNotification(saving, new EventMessages());
                await handler.HandleAsync(nestedNotification, CancellationToken.None);
                nestedNotification.Cancel.ShouldBeFalse();
            }

            var outerNotification = new UserGroupSavingNotification(saving, new EventMessages());
            await handler.HandleAsync(outerNotification, CancellationToken.None);
            outerNotification.Cancel.ShouldBeFalse();
        }

        // Immediately after the trusted scope exits, unauthenticated HTTP saves touching Merchello permissions fail closed.
        var outsideNotification = new UserGroupSavingNotification(saving, new EventMessages());
        await handler.HandleAsync(outsideNotification, CancellationToken.None);
        outsideNotification.Cancel.ShouldBeTrue();
    }
}
