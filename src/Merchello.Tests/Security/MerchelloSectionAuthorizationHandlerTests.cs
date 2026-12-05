using System.Security.Claims;
using Merchello.Authorization;
using Merchello.Core;
using Microsoft.AspNetCore.Authorization;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;
using Xunit;

namespace Merchello.Tests.Security;

public class MerchelloSectionAuthorizationHandlerTests
{
    [Fact]
    public async Task HandleAsync_Succeeds_WhenUserHasMerchelloSection()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello, "content"]);

        IUser? outUser = user.Object;
        var helper = new Mock<IAuthorizationHelper>();
        helper.Setup(h => h.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser))
            .Returns(true);

        var requirement = new MerchelloSectionRequirement();
        var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), resource: null);
        var handler = new MerchelloSectionAuthorizationHandler(helper.Object);

        await handler.HandleAsync(context);

        context.HasSucceeded.ShouldBeTrue();
        context.HasFailed.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_Succeeds_CaseInsensitivelyForMerchelloSection()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns(["merchello.section"]);

        IUser? outUser = user.Object;
        var helper = new Mock<IAuthorizationHelper>();
        helper.Setup(h => h.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser))
            .Returns(true);

        var requirement = new MerchelloSectionRequirement();
        var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), resource: null);
        var handler = new MerchelloSectionAuthorizationHandler(helper.Object);

        await handler.HandleAsync(context);

        context.HasSucceeded.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_Fails_WhenUserOnlyHasContentSection()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.AllowedSections).Returns(["content", "media"]);

        IUser? outUser = user.Object;
        var helper = new Mock<IAuthorizationHelper>();
        helper.Setup(h => h.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser))
            .Returns(true);

        var requirement = new MerchelloSectionRequirement();
        var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), resource: null);
        var handler = new MerchelloSectionAuthorizationHandler(helper.Object);

        await handler.HandleAsync(context);

        context.HasSucceeded.ShouldBeFalse();
        context.HasFailed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_Fails_WhenPrincipalIsNotAnUmbracoUser()
    {
        IUser? outUser = null;
        var helper = new Mock<IAuthorizationHelper>();
        helper.Setup(h => h.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser))
            .Returns(false);

        var requirement = new MerchelloSectionRequirement();
        var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), resource: null);
        var handler = new MerchelloSectionAuthorizationHandler(helper.Object);

        await handler.HandleAsync(context);

        context.HasSucceeded.ShouldBeFalse();
        context.HasFailed.ShouldBeTrue();
    }
}
