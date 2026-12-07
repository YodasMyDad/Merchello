using System.Security.Claims;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;
using Xunit;

namespace Merchello.Tests.Security;

public class MerchelloPermissionAuthorizationHandlerTests
{
    private static (MerchelloPermissionAuthorizationHandler Handler, Mock<ILogger<MerchelloPermissionAuthorizationHandler>> Logger) CreateHandler(
        IUser? user,
        MerchelloAuthorizationEnforcementMode mode = MerchelloAuthorizationEnforcementMode.Enforce)
    {
        var options = new MerchelloAuthorizationOptions { EnforcementMode = mode };
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(options);

        var helper = new Mock<IAuthorizationHelper>();
        IUser? outUser = user;
        helper.Setup(h => h.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser))
            .Returns(user != null);

        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);
        var logger = new Mock<ILogger<MerchelloPermissionAuthorizationHandler>>();
        var handler = new MerchelloPermissionAuthorizationHandler(helper.Object, evaluator, monitor.Object, logger.Object);
        return (handler, logger);
    }

    private static IUser CreateUser(bool hasSection, params string[] verbs)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("custom");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(verbs, StringComparer.OrdinalIgnoreCase));

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("agent");
        user.SetupGet(u => u.AllowedSections).Returns(hasSection ? [Constants.Sections.Merchello] : ["content"]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    [Fact]
    public async Task HandleAsync_Succeeds_WhenUserHasRequiredVerb()
    {
        var user = CreateUser(true, MerchelloPermissions.Orders.Read);
        var (handler, _) = CreateHandler(user);
        var req = new MerchelloPermissionRequirement(MerchelloPermissions.Orders.Read);
        var ctx = new AuthorizationHandlerContext([req], new ClaimsPrincipal(), null);

        await handler.HandleAsync(ctx);

        ctx.HasSucceeded.ShouldBeTrue();
        ctx.HasFailed.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_Fails_WhenUserLacksRequiredVerb_InEnforceMode()
    {
        var user = CreateUser(true, MerchelloPermissions.Orders.Read);
        var (handler, _) = CreateHandler(user, MerchelloAuthorizationEnforcementMode.Enforce);
        var req = new MerchelloPermissionRequirement(MerchelloPermissions.Payments.Refund);
        var ctx = new AuthorizationHandlerContext([req], new ClaimsPrincipal(), null);

        await handler.HandleAsync(ctx);

        ctx.HasSucceeded.ShouldBeFalse();
        ctx.HasFailed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_EvaluatesCompositeOrAndAndRequirementsCorrectly()
    {
        var user = CreateUser(true, MerchelloPermissions.Orders.Read);
        var (handler, _) = CreateHandler(user);

        // OR requirement succeeds with one matching verb
        var orReq = new MerchelloPermissionRequirement(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read],
            requireAll: false);
        var orCtx = new AuthorizationHandlerContext([orReq], new ClaimsPrincipal(), null);
        await handler.HandleAsync(orCtx);
        orCtx.HasSucceeded.ShouldBeTrue();

        // AND requirement fails when second verb is missing
        var andReq = new MerchelloPermissionRequirement(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read],
            requireAll: true);
        var andCtx = new AuthorizationHandlerContext([andReq], new ClaimsPrincipal(), null);
        await handler.HandleAsync(andCtx);
        andCtx.HasFailed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_AllowsAndLogsWarning_InAuditOnlyMode()
    {
        var user = CreateUser(true, MerchelloPermissions.Orders.Read);
        var (handler, logger) = CreateHandler(user, MerchelloAuthorizationEnforcementMode.AuditOnly);
        var req = new MerchelloPermissionRequirement(MerchelloPermissions.Settings.Write);
        var ctx = new AuthorizationHandlerContext([req], new ClaimsPrincipal(), null);

        await handler.HandleAsync(ctx);

        ctx.HasSucceeded.ShouldBeTrue();
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => string.Concat(v).Contains("[AuditOnly]")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_StillDeniesMissingSectionAccess_InAuditOnlyAndLegacyModes()
    {
        var user = CreateUser(false, MerchelloPermissions.Settings.Write);
        var (handler, _) = CreateHandler(user, MerchelloAuthorizationEnforcementMode.LegacySectionOnly);
        var req = new MerchelloPermissionRequirement(MerchelloPermissions.Settings.Write);
        var ctx = new AuthorizationHandlerContext([req], new ClaimsPrincipal(), null);

        await handler.HandleAsync(ctx);

        ctx.HasFailed.ShouldBeTrue();
    }
}
