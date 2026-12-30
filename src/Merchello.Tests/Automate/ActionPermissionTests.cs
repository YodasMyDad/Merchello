using Merchello.Authorization.Services.Interfaces;
using Merchello.Automate.Actions.Extensibility;
using Merchello.Automate.Security;
using Merchello.Controllers;
using Merchello.Core.Actions.Dtos;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Testing;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// An action that names no permission needs the one of the page it is on. That is the same whether a member of staff clicks it
/// or an automation runs it.
/// </summary>
public class ActionPermissionTests
{
    public static TheoryData<ActionCategory> Categories => new(Enum.GetValues<ActionCategory>());

    [Theory]
    [MemberData(nameof(Categories))]
    public async Task AutomationNeedsThePermissionThatStaffNeed(ActionCategory category)
    {
        var action = new Mock<IMerchelloAction>();
        action.SetupGet(a => a.Metadata).Returns(new ActionMetadata
        {
            Key = "demo.run",
            DisplayName = "Run",
            Category = category,
            Behavior = ActionBehavior.ServerSide
        });
        var resolver = new Mock<IActionResolver>();
        resolver.Setup(r => r.GetAction("demo.run")).Returns(action.Object);

        var askedOfAutomation = new List<string>();
        var authorizer = new Mock<IMerchelloAutomateAuthorizer>();
        authorizer.Setup(a => a.AuthorizeActionAsync(
                It.IsAny<Umbraco.Automate.Core.Actions.ActionContext>(),
                It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback((Umbraco.Automate.Core.Actions.ActionContext _, IReadOnlyList<string> permissions, bool _, CancellationToken _) =>
                askedOfAutomation.AddRange(permissions))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("No"));
        await ActionTestHarness.For<InvokeMerchelloActionAction>()
            .WithService(resolver.Object)
            .WithService(authorizer.Object)
            .WithSettings(new InvokeMerchelloActionActionSettings { ActionKey = "demo.run" })
            .ExecuteAsync();

        var askedOfStaff = new List<string>();
        var staff = new Mock<IMerchelloCurrentUserPermissionService>();
        staff.Setup(p => p.HasPermission(Capture.In(askedOfStaff))).Returns(false);
        (await new ActionsApiController(resolver.Object, staff.Object)
            .ExecuteAction(new ExecuteActionDto { ActionKey = "demo.run" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        askedOfAutomation.ShouldHaveSingleItem().ShouldBe(askedOfStaff.ShouldHaveSingleItem());
    }
}
