using Merchello.Core;
using Merchello.Core.Email.Services;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks;

/// <summary>
/// A deadlock while a delivery is taken for sending is over at once, so the delivery does not wait for the next run of the job.
/// </summary>
[Collection("Integration Tests")]
public class DeliveryDeadlockTests(ServiceTestFixture fixture)
{
    [Theory]
    [InlineData(OutboundDeliveryType.Email)]
    [InlineData(OutboundDeliveryType.Webhook)]
    [InlineData(OutboundDeliveryType.UcpWebhook)]
    public async Task DeadlockWhileTakingADelivery_IsTriedAgain(OutboundDeliveryType type)
    {
        fixture.ResetDatabase();
        fixture.GetService<MockHttpMessageHandler>().Reset();
        var subscription = new WebhookSubscription
        {
            Name = "Receiver", Topic = Constants.WebhookTopics.OrderCreated, TargetUrl = UcpTestAgent.Url, Secret = "secret", IsActive = true
        };
        var row = new OutboundDelivery
        {
            DeliveryType = type,
            ConfigurationId = subscription.Id,
            Topic = Constants.WebhookTopics.OrderCreated,
            EntityType = "Invoice",
            EntityId = Guid.NewGuid(),
            TargetUrl = UcpTestAgent.Url,
            RequestBody = "{}",
            EmailRecipients = "buyer@example.com",
            EmailFrom = "shop@example.com",
            EmailSubject = "Order",
            EmailBody = "<p>Thank you</p>",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0
        };
        await using (var db = fixture.CreateDbContext())
        {
            db.WebhookSubscriptions.Add(subscription);
            db.OutboundDeliveries.Add(row);
            await db.SaveChangesAsync();
        }

        var interceptor = new DeadlockOnDeliveryUpdate(() => true);
        var scopes = fixture.CreateScopeProvider(interceptor);
        var services = fixture.ServiceProvider;
        var hasSucceeded = type switch
        {
            OutboundDeliveryType.Email => await ActivatorUtilities.CreateInstance<EmailService>(services, scopes).DeliverAsync(row.Id),
            OutboundDeliveryType.Webhook => (await ActivatorUtilities.CreateInstance<WebhookService>(services, scopes).DeliverAsync(row.Id)).Success,
            _ => await ActivatorUtilities.CreateInstance<UcpWebhookDeliveryService>(services, scopes).DeliverAsync(row.Id)
        };

        hasSucceeded.ShouldBeTrue();
        interceptor.Deadlocks.ShouldBe(1);
        await using var after = fixture.CreateDbContext();
        var saved = await after.OutboundDeliveries.SingleAsync();
        saved.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        saved.AttemptNumber.ShouldBe(1);
    }
}
