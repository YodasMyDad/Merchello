using Merchello.AI.Security;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.AI;

public class MerchelloAIToolAuthorizerTests
{
    [Fact]
    public void CanAccessMerchello_ReturnsFalse_WhenBackOfficeSecurityIsNull()
    {
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns((IBackOfficeSecurity?)null);

        var authorizer = new MerchelloAIToolAuthorizer(accessor.Object);

        authorizer.CanAccessMerchello().ShouldBeFalse();
    }

    [Fact]
    public void CanAccessMerchello_ReturnsFalse_WhenCurrentUserIsNull()
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns((IUser?)null);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var authorizer = new MerchelloAIToolAuthorizer(accessor.Object);

        authorizer.CanAccessMerchello().ShouldBeFalse();
    }

    [Fact]
    public void CanAccessMerchello_ReturnsFalse_WhenUserLacksMerchelloSection()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns(["content", "media", "settings"]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user.Object);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var authorizer = new MerchelloAIToolAuthorizer(accessor.Object);

        authorizer.CanAccessMerchello().ShouldBeFalse();
    }

    [Fact]
    public void CanAccessMerchello_ReturnsTrue_WhenUserHasMerchelloSection()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns(["content", Constants.Sections.Merchello]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user.Object);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var authorizer = new MerchelloAIToolAuthorizer(accessor.Object);

        authorizer.CanAccessMerchello().ShouldBeTrue();
    }

    [Fact]
    public void HasPermission_DelegatesToPermissionEvaluator_WhenProvided()
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("catalog-only");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>([MerchelloPermissions.Catalog.Read], StringComparer.OrdinalIgnoreCase));

        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user.Object);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new MerchelloAuthorizationOptions());
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        var authorizer = new MerchelloAIToolAuthorizer(accessor.Object, evaluator);

        authorizer.CanAccessMerchello().ShouldBeTrue();
        authorizer.HasPermission(MerchelloPermissions.Catalog.Read).ShouldBeTrue();
        authorizer.HasPermission(MerchelloPermissions.Customers.Read).ShouldBeFalse();
        authorizer.HasPermission(MerchelloPermissions.Orders.Read).ShouldBeFalse();
    }
}
