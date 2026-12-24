using System.Diagnostics;
using System.Net;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Notifications;

/// <summary>
/// One request or notification waits for emails and webhooks for one overall time, whatever the number of them.
/// This class uses the real limit of five seconds. Tests with a short limit are in
/// <see cref="Merchello.Tests.Webhooks.WebhookSlowReceiverTests"/>.
/// </summary>
[Collection("Integration Tests")]
public class PublishDeliveryTimeLimitTests : IDisposable
{
    private static readonly TimeSpan SlowServer = TimeSpan.FromSeconds(7);
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;
    private readonly Mock<IEmailSender> _emailSender;
    private readonly MockHttpMessageHandler _http;

    public PublishDeliveryTimeLimitTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _fixture.ResetDatabase();
        _emailSender = Mock.Get(_fixture.GetService<IEmailSender>());
        _http = _fixture.GetService<MockHttpMessageHandler>();
        SetEmailDelay(SlowServer);
        _http.CustomResponder = async (_, ct) =>
        {
            await Task.Delay(SlowServer, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        };
    }

    public void Dispose()
    {
        SetEmailDelay(TimeSpan.Zero);
        _http.CustomResponder = null;
    }

    [Fact]
    public async Task Publish_WithSlowMailServerAndSlowReceivers_WaitsForOneLimitInTotal()
    {
        var invoice = await SeedAsync(emails: 2, webhooks: 1);
        var publisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        var stopwatch = Stopwatch.StartNew();
        await publisher.PublishAsync(new InvoiceSavedNotification(invoice));
        await publisher.PublishAsync(new InvoiceSavedNotification(invoice));
        stopwatch.Stop();
        _output.WriteLine($"Two notifications in one request, slow server: {stopwatch.ElapsedMilliseconds} ms");

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6.5));

        await using var db = _fixture.CreateDbContext();
        (await db.OutboundDeliveries.CountAsync()).ShouldBe(6);

        // The attempt that was under way ends well after the request, and nothing is sent twice.
        await WaitUntilAsync(async () =>
        {
            await using var check = _fixture.CreateDbContext();
            return !await check.OutboundDeliveries.AnyAsync(d => d.Status == OutboundDeliveryStatus.Sending);
        });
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

    private void SetEmailDelay(TimeSpan delay) => _emailSender
        .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
        .Returns(() => delay == TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100 && !await condition(); i++)
        {
            await Task.Delay(100);
        }
    }
}
