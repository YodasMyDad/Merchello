using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Merchello.Core;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks.Services;

[Collection("Integration Tests")]
public class WebhookServiceReliabilityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IWebhookService _webhookService;
    private readonly MockHttpMessageHandler _httpHandler;

    public WebhookServiceReliabilityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _webhookService = fixture.GetService<IWebhookService>();
        _httpHandler = fixture.GetService<MockHttpMessageHandler>();
    }

    [Fact]
    public async Task DeliverAsync_FirstFailure_UsesFirstRetryDelayAndAttemptOne()
    {
        _httpHandler.ExceptionToThrow = new HttpRequestException("simulated failure");
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.OrderCreated);

        var deliveryId = await _webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { id = Guid.NewGuid() });

        var delivery = await _webhookService.GetDeliveryAsync(deliveryId);
        delivery.ShouldNotBeNull();
        delivery.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
        delivery.AttemptNumber.ShouldBe(1);
        delivery.NextRetryUtc.ShouldNotBeNull();

        var secondsUntilRetry = (delivery.NextRetryUtc!.Value - DateTime.UtcNow).TotalSeconds;
        secondsUntilRetry.ShouldBeGreaterThanOrEqualTo(50);
        secondsUntilRetry.ShouldBeLessThanOrEqualTo(70);
    }

    [Fact]
    public async Task DeliverAsync_AttemptNumberIncrementsAcrossFailures()
    {
        _httpHandler.ExceptionToThrow = new HttpRequestException("simulated failure");
        await CreateSubscriptionAsync(Constants.WebhookTopics.OrderUpdated);

        var deliveryId = await _webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderUpdated,
            new { id = Guid.NewGuid() });

        var firstAttempt = await _webhookService.GetDeliveryAsync(deliveryId);
        firstAttempt.ShouldNotBeNull();
        firstAttempt.AttemptNumber.ShouldBe(1);
        firstAttempt.Status.ShouldBe(OutboundDeliveryStatus.Retrying);

        await _webhookService.RetryDeliveryAsync(deliveryId);

        var secondAttempt = await _webhookService.GetDeliveryAsync(deliveryId);
        secondAttempt.ShouldNotBeNull();
        secondAttempt.AttemptNumber.ShouldBe(2);
        secondAttempt.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
    }

    [Fact]
    public async Task DeliverAsync_MissingSubscription_DoesNotThrowAndMarksAbandoned()
    {
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.CustomerUpdated);
        await _webhookService.DeleteSubscriptionAsync(subscription.Id);

        // Simulate a Pending delivery orphaned after concurrent subscription deletion
        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            RequestBody = """{"test":true}""",
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow
        };

        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _webhookService.DeliverAsync(delivery.Id);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Subscription");

        var persisted = await _webhookService.GetDeliveryAsync(delivery.Id);
        persisted.ShouldNotBeNull();
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        persisted.DateCompleted.ShouldNotBeNull();
        persisted.ErrorMessage.ShouldNotBeNull();
        persisted.ErrorMessage.ShouldContain("Subscription");
    }

    [Fact]
    public async Task ProcessPendingRetriesAsync_ProcessesPendingWebhookRows()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.ProductUpdated);

        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            RequestBody = """{"id":"abc"}""",
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow.AddMinutes(-5)
        };

        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        await _webhookService.ProcessPendingRetriesAsync();

        var persisted = await _webhookService.GetDeliveryAsync(delivery.Id);
        persisted.ShouldNotBeNull();
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task ProcessPendingRetriesAsync_RequeuesStaleSendingRows()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.ProductUpdated);

        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            RequestBody = """{"id":"stale-sending"}""",
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Sending,
            AttemptNumber = 1,
            DateCreated = DateTime.UtcNow.AddMinutes(-20),
            DateSent = DateTime.UtcNow.AddMinutes(-20)
        };

        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        await _webhookService.ProcessPendingRetriesAsync();

        var persisted = await _webhookService.GetDeliveryAsync(delivery.Id);
        persisted.ShouldNotBeNull();
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        persisted.AttemptNumber.ShouldBe(2);
        _httpHandler.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DeliverAsync_ConcurrentCalls_DoNotSendDuplicateRequests()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.InventoryAdjusted);
        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            RequestBody = """{"sku":"ABC"}""",
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow
        };

        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        await Task.WhenAll(
            Task.Run(() => _webhookService.DeliverAsync(delivery.Id)),
            Task.Run(() => _webhookService.DeliverAsync(delivery.Id)));

        _httpHandler.ReceivedRequests.Count.ShouldBe(1);
        var persisted = await _webhookService.GetDeliveryAsync(delivery.Id);
        persisted.ShouldNotBeNull();
        persisted.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task QueueDeliveryAsync_PayloadOverLimit_IsRejectedWithoutSending()
    {
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.DiscountUpdated);
        var oversizedPayload = new { content = new string('x', 1_100_000) };

        var deliveryId = await _webhookService.QueueDeliveryAsync(
            subscription.Topic,
            oversizedPayload,
            Guid.NewGuid(),
            "Discount");

        deliveryId.ShouldNotBe(Guid.Empty);
        _httpHandler.ReceivedRequests.Count.ShouldBe(0);

        var delivery = await _webhookService.GetDeliveryAsync(deliveryId);
        delivery.ShouldNotBeNull();
        delivery.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        delivery.ErrorMessage.ShouldNotBeNull();
        delivery.ErrorMessage.ShouldContain("Payload exceeds max size");
    }

    [Fact]
    public async Task OutboundDeliveryCleanup_RemovesOnlyOldTerminalRows()
    {
        var now = DateTime.UtcNow;
        _fixture.DbContext.OutboundDeliveries.AddRange(
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = "webhook.old.succeeded",
                Status = OutboundDeliveryStatus.Succeeded,
                DateCreated = now.AddDays(-40),
                DateCompleted = now.AddDays(-40)
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = "webhook.old.retrying",
                Status = OutboundDeliveryStatus.Retrying,
                NextRetryUtc = now.AddMinutes(5),
                DateCreated = now.AddDays(-40)
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "email.old.failed",
                Status = OutboundDeliveryStatus.Failed,
                DateCreated = now.AddDays(-40),
                DateCompleted = now.AddDays(-40)
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "email.old.pending",
                Status = OutboundDeliveryStatus.Pending,
                DateCreated = now.AddDays(-40)
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = "webhook.recent.succeeded",
                Status = OutboundDeliveryStatus.Succeeded,
                DateCreated = now.AddDays(-2),
                DateCompleted = now.AddDays(-2)
            });

        await _fixture.DbContext.SaveChangesAsync();

        var seedDataState = new Mock<ISeedDataInstallationState>();
        seedDataState.SetupGet(x => x.IsInstalling).Returns(false);

        var job = new OutboundDeliveryJob(
            _fixture.GetService<IServiceScopeFactory>(),
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<MerchelloDbContext>>(),
            seedDataState.Object,
            _fixture.GetService<IOptions<WebhookSettings>>(),
            _fixture.GetService<IOptions<EmailSettings>>(),
            new Mock<Umbraco.Cms.Core.Services.IRuntimeState>().Object,
            NullLogger<OutboundDeliveryJob>.Instance);

        var cleanupMethod = typeof(OutboundDeliveryJob).GetMethod(
            "CleanupOldDeliveriesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        cleanupMethod.ShouldNotBeNull();

        var cleanupTask = cleanupMethod!.Invoke(job, [CancellationToken.None]) as Task;
        Assert.NotNull(cleanupTask);
        await cleanupTask!;

        using var verifyContext = _fixture.CreateDbContext();
        var remainingTopics = await verifyContext.OutboundDeliveries
            .AsNoTracking()
            .Select(x => x.Topic)
            .ToListAsync();

        remainingTopics.ShouldNotContain("webhook.old.succeeded");
        remainingTopics.ShouldNotContain("email.old.failed");
        remainingTopics.ShouldContain("webhook.old.retrying");
        remainingTopics.ShouldContain("email.old.pending");
        remainingTopics.ShouldContain("webhook.recent.succeeded");
    }

    [Fact]
    public async Task SendTestAsync_OnFailure_MarksTerminalFailedWithoutAutoRetryAndRecordsMetadata()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.InternalServerError;
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.OrderCreated);

        var result = await _webhookService.SendTestAsync(subscription.Id);

        result.Success.ShouldBeFalse();
        result.StatusCode.ShouldBe(500);
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("500");
        result.DeliveryId.ShouldNotBeNull();

        var delivery = await _webhookService.GetDeliveryAsync(result.DeliveryId!.Value);
        delivery.ShouldNotBeNull();
        delivery!.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.DateCompleted.ShouldNotBeNull();
        delivery.NextRetryUtc.ShouldBeNull();
        delivery.RequestHeaders.ShouldNotBeNull();
        delivery.RequestHeaders.ShouldContain("X-Merchello-Topic");

        var updatedSub = await _webhookService.GetSubscriptionAsync(subscription.Id);
        updatedSub!.LastTriggeredUtc.ShouldNotBeNull();
        updatedSub.LastErrorMessage.ShouldNotBeNull();
        updatedSub.LastErrorMessage.ShouldContain("500");
    }

    [Fact]
    public async Task RetryDeliveryAsync_UpdatesTargetUrlAndIgnoresEmailOrSendingDeliveries()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.BadGateway;
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.OrderCreated);

        var deliveryId = await _webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { id = Guid.NewGuid() });

        // Update subscription URL before retrying
        await _webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            TargetUrl = "https://example.com/webhook-v2"
        });

        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        await _webhookService.RetryDeliveryAsync(deliveryId);

        var retried = await _webhookService.GetDeliveryAsync(deliveryId);
        retried.ShouldNotBeNull();
        retried!.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        retried.TargetUrl.ShouldBe("https://example.com/webhook-v2");
        retried.RequestHeaders.ShouldNotBeNull();
        retried.RequestHeaders.ShouldContain("X-Merchello-Delivery-Id");

        // Email delivery must not be returned by GetDeliveryAsync or altered by RetryDeliveryAsync
        var emailDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = "order.created",
            Status = OutboundDeliveryStatus.Failed,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.OutboundDeliveries.Add(emailDelivery);
        await _fixture.DbContext.SaveChangesAsync();

        (await _webhookService.GetDeliveryAsync(emailDelivery.Id)).ShouldBeNull();
        await _webhookService.RetryDeliveryAsync(emailDelivery.Id);

        using var verifyContext = _fixture.CreateDbContext();
        var persistedEmail = await verifyContext.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == emailDelivery.Id);
        persistedEmail.Status.ShouldBe(OutboundDeliveryStatus.Failed);
    }

    [Fact]
    public async Task DeleteSubscriptionAsync_AbandonsPendingAndRetryingDeliveries()
    {
        var subscription = await CreateSubscriptionAsync(Constants.WebhookTopics.ProductCreated);
        var pending = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            Status = OutboundDeliveryStatus.Retrying,
            NextRetryUtc = DateTime.UtcNow.AddMinutes(5),
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.OutboundDeliveries.Add(pending);
        await _fixture.DbContext.SaveChangesAsync();

        var deleted = await _webhookService.DeleteSubscriptionAsync(subscription.Id);
        deleted.ShouldBeTrue();

        var persisted = await _webhookService.GetDeliveryAsync(pending.Id);
        persisted.ShouldNotBeNull();
        persisted!.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        persisted.ErrorMessage.ShouldBe("Subscription deleted");
        persisted.NextRetryUtc.ShouldBeNull();
    }

    [Fact]
    public async Task GetStatsAsync_CountsSendingAsPendingAndExcludesUnattemptedFromAvgDuration()
    {
        var now = DateTime.UtcNow;
        _fixture.DbContext.OutboundDeliveries.AddRange(
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = Constants.WebhookTopics.OrderCreated,
                Status = OutboundDeliveryStatus.Succeeded,
                DurationMs = 200,
                DateCreated = now,
                DateSent = now,
                DateCompleted = now
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = Constants.WebhookTopics.OrderCreated,
                Status = OutboundDeliveryStatus.Sending,
                DurationMs = 0,
                DateCreated = now,
                DateSent = null
            },
            new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = Constants.WebhookTopics.OrderCreated,
                Status = OutboundDeliveryStatus.Pending,
                DurationMs = 0,
                DateCreated = now,
                DateSent = null
            });
        await _fixture.DbContext.SaveChangesAsync();

        var stats = await _webhookService.GetStatsAsync();
        stats.TotalDeliveries.ShouldBe(3);
        stats.SuccessfulDeliveries.ShouldBe(1);
        stats.PendingDeliveries.ShouldBe(2);
        stats.AverageResponseTimeMs.ShouldBe(200);
    }

    [Fact]
    public async Task WebhookNotificationHandler_ShipmentStatusChanged_DispatchesShipmentStatusChangedWebhook()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        await CreateSubscriptionAsync(Constants.WebhookTopics.ShipmentStatusChanged);

        var handler = new WebhookNotificationHandler(
            _webhookService,
            _fixture.GetService<IOptions<WebhookSettings>>(),
            NullLogger<WebhookNotificationHandler>.Instance);

        var shipment = new Shipment
        {
            Id = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            Status = ShipmentStatus.Shipped,
            Carrier = "UPS",
            TrackingNumber = "1Z999AA1",
            TrackingUrl = "https://ups.example.com/1Z999AA1",
            ShippedDate = DateTime.UtcNow
        };

        await handler.HandleAsync(
            new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Preparing, ShipmentStatus.Shipped),
            CancellationToken.None);

        var deliveries = await _webhookService.QueryDeliveriesAsync(new OutboundDeliveryQueryParameters
        {
            DeliveryType = OutboundDeliveryType.Webhook,
            Topic = Constants.WebhookTopics.ShipmentStatusChanged
        });

        deliveries.Items.Count().ShouldBe(1);
        var delivery = deliveries.Items.Single();
        delivery.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        delivery.RequestBody.ShouldNotBeNull();
        delivery.RequestBody.ShouldContain("Preparing");
        delivery.RequestBody.ShouldContain("Shipped");
        delivery.RequestBody.ShouldContain("1Z999AA1");
    }

    [Fact]
    public async Task QueueDeliveryAsync_When429IncludesRetryAfter_HonorsLongerBackoffDelay()
    {
        _httpHandler.CustomResponder = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(240));
            return Task.FromResult(response);
        };

        await CreateSubscriptionAsync(Constants.WebhookTopics.OrderCreated);

        var deliveryId = await _webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { id = Guid.NewGuid() });

        var delivery = await _webhookService.GetDeliveryAsync(deliveryId);
        delivery.ShouldNotBeNull();
        delivery!.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
        delivery.ResponseStatusCode.ShouldBe(429);
        delivery.ErrorMessage.ShouldNotBeNull();
        delivery.ErrorMessage.ShouldContain("429");
        delivery.NextRetryUtc.ShouldNotBeNull();

        var delaySeconds = (delivery.NextRetryUtc!.Value - DateTime.UtcNow).TotalSeconds;
        delaySeconds.ShouldBeGreaterThanOrEqualTo(225);
        delaySeconds.ShouldBeLessThanOrEqualTo(255);
    }

    [Fact]
    public async Task QueueDeliveryAsync_MultipleSubscriptions_PersistsAndDeliversAll()
    {
        _httpHandler.ResponseStatusCode = HttpStatusCode.OK;
        var sub1 = await CreateSubscriptionAsync(Constants.WebhookTopics.CustomerCreated);
        var sub2 = await CreateSubscriptionAsync(Constants.WebhookTopics.CustomerCreated);

        var firstDeliveryId = await _webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.CustomerCreated,
            new { id = Guid.NewGuid(), email = "multi@example.com" });

        firstDeliveryId.ShouldNotBe(Guid.Empty);
        _httpHandler.ReceivedRequests.Count.ShouldBe(2);

        var deliveries = await _webhookService.QueryDeliveriesAsync(new OutboundDeliveryQueryParameters
        {
            DeliveryType = OutboundDeliveryType.Webhook,
            Topic = Constants.WebhookTopics.CustomerCreated
        });

        deliveries.Items.Count().ShouldBe(2);
        deliveries.Items.Select(d => d.ConfigurationId).ShouldBe([sub1.Id, sub2.Id], ignoreOrder: true);
        deliveries.Items.ShouldAllBe(d => d.Status == OutboundDeliveryStatus.Succeeded);
    }

    private async Task<WebhookSubscription> CreateSubscriptionAsync(string topic)
    {
        var result = await _webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = $"Test {topic}",
            Topic = topic,
            TargetUrl = "https://example.com/webhook"
        });

        result.ResultObject.ShouldNotBeNull();
        return result.ResultObject!;
    }
}
