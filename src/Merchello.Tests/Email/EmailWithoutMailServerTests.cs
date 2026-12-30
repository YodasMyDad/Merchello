using Merchello.Core;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Xunit;

namespace Merchello.Tests.Email;

/// <summary>
/// Umbraco drops an email without an error when no mail server is set up. Merchello must not record it as sent, and must not
/// throw away the codes and links in it: the email waits until the mail server is there.
/// </summary>
[Collection("Integration Tests")]
public class EmailWithoutMailServerTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string Code = "GIFT-7H2K-99QX-41MB";

    private readonly ServiceTestFixture _fixture;
    private readonly IEmailService _emails;
    private readonly Mock<IEmailSender> _sender;
    private readonly List<EmailMessage> _sent = [];
    private bool _hasMailServer;

    public EmailWithoutMailServerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emails = _fixture.GetService<IEmailService>();
        _sender = Mock.Get(_fixture.GetService<IEmailSender>());
        _sender.Setup(x => x.CanSendRequiredEmail()).Returns(() => _hasMailServer);
        _sender
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Callback((EmailMessage message, string _, bool _, TimeSpan? _) => _sent.Add(message))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _sender.Setup(x => x.CanSendRequiredEmail()).Returns(true);

    [Fact]
    public async Task Email_Waits_AndIsSentWhenTheMailServerIsThere()
    {
        var delivery = await QueueAsync();

        // More often than an email that fails is tried
        for (var i = 0; i < 5; i++)
        {
            (await _emails.DeliverAsync(delivery.Id)).ShouldBeFalse();
            var waiting = await GetAsync(delivery.Id);
            waiting.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
            waiting.AttemptNumber.ShouldBe(0);
            waiting.ErrorMessage.ShouldNotBeNull().ShouldContain("SMTP is not configured");
            waiting.EmailBody.ShouldNotBe(EmailService.RedactedBodyPlaceholder);
            waiting.NextRetryUtc.ShouldNotBeNull().ShouldBeGreaterThan(DateTime.UtcNow);
            await ChangeAsync(delivery.Id, d => d.NextRetryUtc = DateTime.UtcNow.AddMinutes(-1));
        }

        _sent.ShouldBeEmpty();
        (await GetConfigurationAsync()).ShouldSatisfyAllConditions(c => c.TotalSent.ShouldBe(0), c => c.TotalFailed.ShouldBe(0));

        _hasMailServer = true;
        await _emails.ProcessPendingRetriesAsync();

        _sent.ShouldHaveSingleItem().Subject.ShouldBe($"Your card {Code} ends soon");
        (await GetAsync(delivery.Id)).ShouldSatisfyAllConditions(
            d => d.Status.ShouldBe(OutboundDeliveryStatus.Succeeded),
            d => d.AttemptNumber.ShouldBe(1),
            d => d.ErrorMessage.ShouldBeNull());
        (await GetConfigurationAsync()).TotalSent.ShouldBe(1);
    }

    /// <summary>Nobody wants last month's order confirmations when the mail server is finally set up.</summary>
    [Fact]
    public async Task EmailThatWaitedForAWeek_Fails()
    {
        var delivery = await QueueAsync();
        await ChangeAsync(delivery.Id, d => d.DateCreated = DateTime.UtcNow.AddDays(-8));

        for (var i = 0; i < 3; i++)
        {
            await _emails.DeliverAsync(delivery.Id);
            await ChangeAsync(delivery.Id, d => d.NextRetryUtc = null);
        }

        var failed = await GetAsync(delivery.Id);
        failed.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        failed.ErrorMessage.ShouldNotBeNull().ShouldContain("SMTP is not configured");
        _sent.ShouldBeEmpty();
        (await GetConfigurationAsync()).ShouldSatisfyAllConditions(c => c.TotalSent.ShouldBe(0), c => c.TotalFailed.ShouldBe(1));
    }

    [Fact]
    public async Task TestEmailAndImmediateEmail_AreNotReportedAsSent()
    {
        await QueueAsync();
        var configuration = await GetConfigurationAsync();

        var test = await _emails.SendTestEmailAsync(configuration.Id, "staff@example.com");
        var isSent = await _emails.SendImmediateAsync(configuration, CreateNotification());

        test.Success.ShouldBeFalse();
        test.ErrorMessage.ShouldNotBeNull().ShouldContain("SMTP is not configured");
        isSent.ShouldBeFalse();
        _sent.ShouldBeEmpty();
        (await GetConfigurationAsync()).TotalSent.ShouldBe(0);
    }

    /// <summary>A site can send with its own handler or sender, without SMTP settings in Umbraco.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Status_SaysWhetherEmailsAreSent(bool canSend)
    {
        _hasMailServer = canSend;

        _emails.GetSmtpStatus().IsConfigured.ShouldBe(canSend);
    }

    private async Task<OutboundDelivery> QueueAsync()
    {
        var configuration = new EmailConfiguration
        {
            Name = "Expiring",
            Topic = Constants.EmailTopics.GiftCardExpiring,
            TemplatePath = "GiftCardExpiring.cshtml",
            ToExpression = "holder@example.com",
            SubjectExpression = "Your card {{giftCard.code}} ends soon",
            Enabled = true
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(configuration);
            await db.SaveChangesAsync();
        }

        return await _emails.QueueDeliveryAsync(configuration, CreateNotification(), Guid.NewGuid(), "GiftCard");
    }

    private static GiftCardExpiringNotification CreateNotification() => new(
        new GiftCard
        {
            Code = Code,
            InitialBalance = 50m,
            CurrentBalance = 50m,
            CurrencyCode = "USD",
            ExpirationDate = DateTime.UtcNow.AddDays(7)
        },
        7);

    private async Task<OutboundDelivery> GetAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    private async Task ChangeAsync(Guid id, Action<OutboundDelivery> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.OutboundDeliveries.SingleAsync(d => d.Id == id));
        await db.SaveChangesAsync();
    }

    private async Task<EmailConfiguration> GetConfigurationAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.EmailConfigurations.AsNoTracking().SingleAsync();
    }
}
