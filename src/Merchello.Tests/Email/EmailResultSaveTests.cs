using Merchello.Core;
using Merchello.Core.Email.Services;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Xunit;

namespace Merchello.Tests.Email;

/// <summary>
/// When the result of a send cannot be saved at once, only the save is done again, never the send.
/// </summary>
[Collection("Integration Tests")]
public class EmailResultSaveTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IEmailSender> _emailSender;
    private bool _mailServerIsDown;
    private int _sends;

    public EmailResultSaveTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emailSender = Mock.Get(_fixture.GetService<IEmailSender>());
        _emailSender
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Returns(() =>
            {
                _sends++;
                return _mailServerIsDown ? Task.FromException(new InvalidOperationException("Mail server unavailable")) : Task.CompletedTask;
            });
    }

    public void Dispose() => _emailSender
        .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
        .Returns(Task.CompletedTask);

    [Theory]
    [InlineData(false, OutboundDeliveryStatus.Succeeded)]
    [InlineData(true, OutboundDeliveryStatus.Retrying)]
    public async Task DeadlockWhileSavingTheResult_DoesNotSendTheEmailAgain(bool mailServerIsDown, OutboundDeliveryStatus expected)
    {
        _mailServerIsDown = mailServerIsDown;
        var row = new OutboundDelivery
        {
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.OrderCreated,
            AttemptNumber = 0,
            EmailRecipients = "buyer@example.com",
            EmailFrom = "shop@example.com",
            EmailSubject = "Order",
            EmailBody = "<p>Thank you</p>"
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(row);
            await db.SaveChangesAsync();
        }

        var interceptor = new DeadlockOnDeliveryUpdate(() => _sends > 0);
        var service = ActivatorUtilities.CreateInstance<EmailService>(_fixture.ServiceProvider, _fixture.CreateScopeProvider(interceptor));

        (await service.DeliverAsync(row.Id)).ShouldBe(!mailServerIsDown);

        interceptor.Deadlocks.ShouldBe(1);
        _sends.ShouldBe(1);
        await using var after = _fixture.CreateDbContext();
        (await after.OutboundDeliveries.SingleAsync()).Status.ShouldBe(expected);
    }
}
