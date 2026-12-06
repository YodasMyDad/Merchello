using Merchello.AI.Security;
using Merchello.Core;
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
}
