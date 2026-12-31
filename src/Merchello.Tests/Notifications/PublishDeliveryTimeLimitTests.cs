using System.Net;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// One request or notification waits for emails and webhooks for one overall time, whatever the number of them.
/// This class uses the real limit of five seconds. Tests with a short limit are in
/// <see cref="Merchello.Tests.Webhooks.WebhookSlowReceiverTests"/>.
/// </summary>
[Collection("Integration Tests")]
public class PublishDeliveryTimeLimitTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IEmailSender> _emailSender;
    private readonly MockHttpMessageHandler _http;

    // The servers answer when the test says so, not after a time that a busy computer could need for itself.
    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Task> _threeLimits = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _emailsStarted;

    public PublishDeliveryTimeLimitTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emailSender = Mock.Get(_fixture.GetService<IEmailSender>());
        _http = _fixture.GetService<MockHttpMessageHandler>();
        SetEmailServer(() =>
        {
            Interlocked.Increment(ref _emailsStarted);
            _threeLimits.TrySetResult(Task.Delay(InlineDeliveryBudget.DefaultLimit * 3));
            return _answer.Task;
        });
        _http.Reset();
        _http.CustomResponder = async (_, ct) =>
        {
            await _answer.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        };
    }

    public void Dispose()
    {
        _answer.TrySetResult();
        SetEmailServer(() => Task.CompletedTask);
        _http.Reset();
    }

    [Fact]
    public async Task Publish_WithSlowMailServerAndSlowReceivers_WaitsForOneLimitInTotal()
    {
        var invoice = await SeedAsync(emails: 2, webhooks: 1);
        var publisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        InlineDeliveryBudget.DefaultLimit.ShouldBe(TimeSpan.FromSeconds(5));

        // The first notification uses up the limit, and comes back although the mail server never answered. The clock starts
        // when that server gets the first email and leaves plenty of time for a busy computer: a second wait is not
        // found by the clock, but by the number of emails below.
        await publisher.PublishAsync(new InvoiceSavedNotification(invoice)).WaitAsync(TimeSpan.FromMinutes(1));
        _emailsStarted.ShouldBe(1);
        (await _threeLimits.Task).IsCompleted.ShouldBeFalse("the request waited much longer than one limit");
        InlineDeliveryBudget.ForCurrentRequest(_fixture.MockHttpContext).IsSpent.ShouldBeTrue();

        // Every wait starts with a send, so when nothing more is sent, nothing more is waited for either.
        await publisher.PublishAsync(new InvoiceSavedNotification(invoice)).WaitAsync(TimeSpan.FromMinutes(1));
        _emailsStarted.ShouldBe(1);
        _http.ReceivedRequests.ShouldBeEmpty();

        await using var db = _fixture.CreateDbContext();
        (await db.OutboundDeliveries.CountAsync()).ShouldBe(6);
        (await db.OutboundDeliveries.CountAsync(d => d.Status == OutboundDeliveryStatus.Sending)).ShouldBe(1);

        // The attempt that was under way ends well after the request, and nothing is sent twice.
        _answer.SetResult();
        await Eventually.IsTrueAsync(async () =>
        {
            await using var check = _fixture.CreateDbContext();
            return !await check.OutboundDeliveries.AnyAsync(d => d.Status == OutboundDeliveryStatus.Sending);
        });
        _emailsStarted.ShouldBe(1);
        _http.ReceivedRequests.ShouldBeEmpty();
        await using var after = _fixture.CreateDbContext();
        (await after.OutboundDeliveries.CountAsync(d => d.Status == OutboundDeliveryStatus.Succeeded)).ShouldBe(1);
        (await after.OutboundDeliveries.CountAsync(d => d.Status == OutboundDeliveryStatus.Pending)).ShouldBe(5);
    }

    private async Task<Invoice> SeedAsync(int emails, int webhooks)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        await data.SaveChangesAsync();
        await using var db = _fixture.CreateDbContext();
        for (var i = 0; i < emails; i++)
        {
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Name = $"Confirmation {i}",
                Topic = Constants.EmailTopics.InvoiceCreated,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "buyer@example.com",
                SubjectExpression = "Order",
                Enabled = true
            });
        }

        for (var i = 0; i < webhooks; i++)
        {
            db.WebhookSubscriptions.Add(new WebhookSubscription
            {
                Name = $"Receiver {i}",
                Topic = Constants.WebhookTopics.InvoiceCreated,
                TargetUrl = "https://receiver.example.com/hook",
                Secret = "secret",
                IsActive = true,
                TimeoutSeconds = 30
            });
        }

        await db.SaveChangesAsync();
        return invoice;
    }

    private void SetEmailServer(Func<Task> send) => _emailSender
        .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
        .Returns(send);
}
