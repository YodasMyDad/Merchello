using System.Net;
using Merchello.Core;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// A subscription is switched off after too many failures, at the moment that a request stores an event for it.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class WebhookCircuitBreakerConcurrencyTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task EventStoredWhileTheSubscriptionIsSwitchedOff_DoesNotDeadlock()
    {
        var services = fixture.ResetServices();
        var receiver = services.GetService<MockHttpMessageHandler>();
        receiver.Reset();
        receiver.ResponseStatusCode = HttpStatusCode.InternalServerError;
        var subscription = new WebhookSubscription
        {
            Name = "Receiver",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = UcpTestAgent.Url,
            Secret = "secret",
            IsActive = true,
            ConsecutiveFailures = 9
        };
        var lastFailure = CreateRow(subscription);
        var waiting = CreateRow(subscription);
        waiting.Status = OutboundDeliveryStatus.Retrying;
        waiting.AttemptNumber = 1;
        waiting.NextRetryUtc = DateTime.UtcNow.AddHours(1);
        await using (var db = services.CreateDbContext())
        {
            db.WebhookSubscriptions.Add(subscription);
            db.OutboundDeliveries.AddRange(lastFailure, waiting);
            await db.SaveChangesAsync();
        }

        using var deadlocks = new SqlServerDeadlockCounter();

        // What a request does: store the new event, then note the time on the subscription.
        await using var request = services.CreateDbContext();
        await using var transaction = await request.Database.BeginTransactionAsync();
        var stored = CreateRow(subscription);
        request.OutboundDeliveries.Add(stored);
        await request.SaveChangesAsync();

        var switchingOff = Task.Run(async () =>
        {
            using var scope = services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWebhookService>().DeliverAsync(lastFailure.Id);
        });
        await Task.Delay(TimeSpan.FromSeconds(1));
        await request.WebhookSubscriptions
            .Where(s => s.Id == subscription.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastTriggeredUtc, DateTime.UtcNow));
        await transaction.CommitAsync();
        await switchingOff;

        deadlocks.Count.ShouldBe(0);
        await using var after = services.CreateDbContext();
        (await after.WebhookSubscriptions.SingleAsync()).IsActive.ShouldBeFalse();
        (await after.OutboundDeliveries.Select(d => d.Status).ToListAsync())
            .ShouldBe(Enumerable.Repeat(OutboundDeliveryStatus.Abandoned, 3));
    }

    private static OutboundDelivery CreateRow(WebhookSubscription subscription) => new()
    {
        DeliveryType = OutboundDeliveryType.Webhook,
        ConfigurationId = subscription.Id,
        Topic = subscription.Topic,
        EntityType = "Order",
        EntityId = Guid.NewGuid(),
        TargetUrl = subscription.TargetUrl,
        RequestBody = "{}",
        Status = OutboundDeliveryStatus.Pending,
        AttemptNumber = 0
    };
}
