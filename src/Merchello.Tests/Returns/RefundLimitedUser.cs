using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Moq;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;

namespace Merchello.Tests.Returns;

/// <summary>
/// A staff member who may refund up to a limit, such as <c>cap:80</c> for each refund or <c>cap:80|invoice</c> for each invoice.
/// </summary>
internal static class RefundLimitedUser
{
    public static IUser Create(string cap)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("support");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>([MerchelloPermissions.Payments.Refund]));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission> { new MerchelloRefundCapGranularPermission { Permission = cap } });
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("support-agent");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
