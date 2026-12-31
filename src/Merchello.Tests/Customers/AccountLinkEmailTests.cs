using Merchello.Core;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// The shop front says that a link was sent only when the shop has the emails for it. That depends on the shop, never on
/// the address.
/// </summary>
public class AccountLinkEmailTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task AccountLinks_NeedBothEmails(bool hasReset, bool hasActivation, bool sendsLinks)
    {
        var emails = new Mock<IEmailConfigurationService>();
        SetUp(Constants.EmailTopics.CustomerPasswordReset, hasReset);
        SetUp(Constants.EmailTopics.CustomerAccountActivation, hasActivation);
        var service = new CheckoutMemberService(
            Mock.Of<IMemberManager>(),
            Mock.Of<IMemberSignInManager>(),
            Mock.Of<IMemberGroupService>(),
            Mock.Of<ICustomerService>(),
            new CustomerFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            new HttpContextAccessor(),
            NullLogger<CheckoutMemberService>.Instance,
            emailConfigurationService: emails.Object);

        (await service.SendsPasswordResetEmailsAsync()).ShouldBe(hasReset);
        (await service.SendsAccountLinkEmailsAsync()).ShouldBe(sendsLinks);

        void SetUp(string topic, bool isEnabled) =>
            emails.Setup(e => e.GetEnabledByTopicAsync(topic, It.IsAny<CancellationToken>()))
                .ReturnsAsync(isEnabled ? [new EmailConfiguration { Name = topic, Topic = topic }] : []);
    }
}
