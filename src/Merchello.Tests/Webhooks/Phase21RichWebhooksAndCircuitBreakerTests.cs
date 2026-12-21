using System.Net;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks;

[Collection("Integration Tests")]
public class Phase21RichWebhooksAndCircuitBreakerTests : IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private readonly IWebhookService _webhookService;
    private readonly IWebhookTopicRegistry _topicRegistry;
    private readonly MockHttpMessageHandler _mockHttpHandler;

    public Phase21RichWebhooksAndCircuitBreakerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _webhookService = fixture.GetService<IWebhookService>();
        _topicRegistry = fixture.GetService<IWebhookTopicRegistry>();
        _mockHttpHandler = fixture.GetService<MockHttpMessageHandler>();
    }

    public Task InitializeAsync()
    {
        _fixture.ResetDatabase();
        _mockHttpHandler.Reset();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TopicRegistry_IncludesAllTenNewPaymentAndReviewTopicsWithSamplePayloads()
    {
        string[] expectedNewTopics =
        [
            Constants.WebhookTopics.PaymentAuthorized,
            Constants.WebhookTopics.PaymentCaptured,
            Constants.WebhookTopics.PaymentFailed,
            Constants.WebhookTopics.PaymentDisputeOpened,
            Constants.WebhookTopics.PaymentDisputeResolved,
            Constants.WebhookTopics.ReviewCreated,
            Constants.WebhookTopics.ReviewApproved,
            Constants.WebhookTopics.ReviewStatusChanged,
            Constants.WebhookTopics.ReviewReplied,
            Constants.WebhookTopics.ReviewDeleted
        ];

        foreach (var topicKey in expectedNewTopics)
        {
            _topicRegistry.TopicExists(topicKey).ShouldBeTrue($"Topic '{topicKey}' should be registered.");
            var topic = _topicRegistry.GetTopic(topicKey);
            topic.ShouldNotBeNull();
            topic.SamplePayload.ShouldNotBeNullOrWhiteSpace();
            using var doc = JsonDocument.Parse(topic.SamplePayload!);
            doc.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
        }

        var categories = (await _webhookService.GetTopicsByCategoryAsync()).ToList();
        categories.ShouldContain(c => c.Name == "Payments");
        categories.ShouldContain(c => c.Name == "Reviews");
    }

    [Fact]
    public async Task WebhookNotificationHandler_EnrichesCorePayloadsAdditively_AndEmitsNewPaymentAndReviewTopics()
    {
        var captured = new List<(string Topic, string PayloadJson, Guid? EntityId, string? EntityType)>();
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(s => s.QueueDeliveryAsync(
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, object, Guid?, string?, CancellationToken>((topic, payload, entityId, entityType, _) =>
            {
                captured.Add((topic, JsonSerializer.Serialize(payload), entityId, entityType));
            })
            .ReturnsAsync(Guid.NewGuid());

        var handler = new WebhookNotificationHandler(
            webhookServiceMock.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance);

        // 1) Enriched order.created preserves legacy keys + adds invoice/lineItems/addresses
        var invoiceId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-2101",
            CurrencyCode = "USD",
            SubTotal = 100m,
            Tax = 10m,
            Total = 110m,
            BillingAddress = new Address { Name = "Ada Lovelace", Email = "ada@example.com", CountryCode = "GB" },
            ShippingAddress = new Address { Name = "Ada Lovelace", CountryCode = "GB" }
        };
        var order = new Order
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            Invoice = invoice,
            WarehouseId = Guid.NewGuid(),
            Status = OrderStatus.Processing,
            ShippingCost = 5m,
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), Sku = "SKU-1", Name = "Widget", Quantity = 2, Amount = 50m }
            ]
        };

        await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        var orderPayload = captured.Single(c => c.Topic == Constants.WebhookTopics.OrderCreated);
        using (var doc = JsonDocument.Parse(orderPayload.PayloadJson))
        {
            // Legacy fields preserved
            doc.RootElement.GetProperty("Id").GetGuid().ShouldBe(order.Id);
            doc.RootElement.GetProperty("InvoiceId").GetGuid().ShouldBe(invoiceId);
            doc.RootElement.GetProperty("StatusName").GetString().ShouldBe("Processing");
            // Rich additive fields present
            doc.RootElement.GetProperty("InvoiceNumber").GetString().ShouldBe("INV-2101");
            doc.RootElement.GetProperty("LineItems").GetArrayLength().ShouldBe(1);
            doc.RootElement.GetProperty("Customer").GetProperty("Email").GetString().ShouldBe("ada@example.com");
        }

        // Enriched invoice.updated includes BillingAddress/ShippingAddress/Orders/LineItems
        invoice.Orders = [order];
        await handler.HandleAsync(new InvoiceSavedNotification(invoice), CancellationToken.None);
        var invPayload = captured.Single(c => c.Topic == Constants.WebhookTopics.InvoiceCreated);
        using (var doc = JsonDocument.Parse(invPayload.PayloadJson))
        {
            doc.RootElement.GetProperty("Id").GetGuid().ShouldBe(invoiceId);
            doc.RootElement.GetProperty("CurrencyCode").GetString().ShouldBe("USD");
            doc.RootElement.GetProperty("BillingAddress").GetProperty("CountryCode").GetString().ShouldBe("GB");
            doc.RootElement.GetProperty("Orders").GetArrayLength().ShouldBe(1);
        }

        // 2) Enriched product.created preserves Id/Name + adds RootUrl/Variants
        var productRoot = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Merino Hoodie",
            RootUrl = "merino-hoodie",
            Products = [new Product { Id = Guid.NewGuid(), Name = "Merino Hoodie - M", Sku = "HOOD-M", Price = 89m }]
        };
        await handler.HandleAsync(new ProductCreatedNotification(productRoot), CancellationToken.None);
        var prodPayload = captured.Single(c => c.Topic == Constants.WebhookTopics.ProductCreated);
        using (var doc = JsonDocument.Parse(prodPayload.PayloadJson))
        {
            doc.RootElement.GetProperty("Id").GetGuid().ShouldBe(productRoot.Id);
            doc.RootElement.GetProperty("RootUrl").GetString().ShouldBe("merino-hoodie");
            doc.RootElement.GetProperty("Variants").GetArrayLength().ShouldBe(1);
        }

        // 3) Enriched customer.created preserves Id/Email + adds FirstName/LastName/Tags
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "grace@example.com",
            FirstName = "Grace",
            LastName = "Hopper"
        };
        customer.Tags.Add("vip");
        await handler.HandleAsync(new CustomerCreatedNotification(customer), CancellationToken.None);
        var custPayload = captured.Single(c => c.Topic == Constants.WebhookTopics.CustomerCreated);
        using (var doc = JsonDocument.Parse(custPayload.PayloadJson))
        {
            doc.RootElement.GetProperty("Id").GetGuid().ShouldBe(customer.Id);
            doc.RootElement.GetProperty("Email").GetString().ShouldBe("grace@example.com");
            doc.RootElement.GetProperty("FirstName").GetString().ShouldBe("Grace");
        }

        // 4) Authorized payment emits payment.created + payment.authorized (NOT payment.captured)
        var authPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            Amount = 110m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Authorized
        };
        await handler.HandleAsync(new PaymentCreatedNotification(authPayment), CancellationToken.None);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentAuthorized);
        captured.ShouldNotContain(c => c.Topic == Constants.WebhookTopics.PaymentCaptured && c.EntityId == authPayment.Id);

        // 5) Manual capture emits payment.captured
        authPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        await handler.HandleAsync(new PaymentCapturedNotification(authPayment, 110m), CancellationToken.None);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentCaptured && c.EntityId == authPayment.Id);

        // 6) Immediate-capture PaymentCreated emits payment.created + payment.captured
        var immediatePayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            Amount = 55m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured
        };
        await handler.HandleAsync(new PaymentCreatedNotification(immediatePayment), CancellationToken.None);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentCaptured && c.EntityId == immediatePayment.Id);

        // 7) Payment failed & disputes
        await handler.HandleAsync(new PaymentFailedNotification(invoiceId, "stripe", "tx-fail", isCancelled: false, reason: "Insufficient funds", amount: 110m, currencyCode: "USD"), CancellationToken.None);
        await handler.HandleAsync(new PaymentDisputeOpenedNotification(immediatePayment, "dp_1", "fraudulent", 55m), CancellationToken.None);
        await handler.HandleAsync(new PaymentDisputeResolvedNotification(immediatePayment, "dp_1", "won", 55m), CancellationToken.None);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentFailed);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentDisputeOpened);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.PaymentDisputeResolved);

        // 8) All 5 review topics
        var review = new ProductReview
        {
            Id = Guid.NewGuid(),
            ProductRootId = productRoot.Id,
            Rating = 5,
            Title = "Great quality",
            AuthorName = "Grace",
            Status = ReviewStatus.Pending
        };
        await handler.HandleAsync(new ReviewCreatedNotification(review), CancellationToken.None);
        await handler.HandleAsync(new ReviewApprovedNotification(review), CancellationToken.None);
        await handler.HandleAsync(new ReviewStatusChangedNotification(review, ReviewStatus.Pending, ReviewStatus.Approved), CancellationToken.None);
        await handler.HandleAsync(new ReviewRepliedNotification(review), CancellationToken.None);
        await handler.HandleAsync(new ReviewDeletedNotification(review.Id, review.ProductRootId, ReviewStatus.Approved, review.StoreId), CancellationToken.None);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.ReviewCreated);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.ReviewApproved);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.ReviewStatusChanged);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.ReviewReplied);
        captured.ShouldContain(c => c.Topic == Constants.WebhookTopics.ReviewDeleted);
    }

    [Fact]
    public async Task CircuitBreaker_AutoDisablesAfterThreshold_AbandonsQueuedRetries_AndResetsOnManualReEnable()
    {
        var createResult = await _webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Flaky Endpoint",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/flaky"
        });
        createResult.Success.ShouldBeTrue();
        var sub = createResult.ResultObject!;

        // Simulate a subscription with 9 consecutive failures + 1 already-retrying sibling delivery
        var siblingDeliveryId = Guid.NewGuid();
        using (var db = _fixture.CreateDbContext())
        {
            var entity = await db.WebhookSubscriptions.FirstAsync(s => s.Id == sub.Id);
            entity.ConsecutiveFailures = 9;
            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = siblingDeliveryId,
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = sub.Id,
                Topic = Constants.WebhookTopics.OrderCreated,
                TargetUrl = sub.TargetUrl,
                RequestBody = "{}",
                Status = OutboundDeliveryStatus.Retrying,
                AttemptNumber = 1,
                NextRetryUtc = DateTime.UtcNow.AddMinutes(5),
                DateCreated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Configure 500 BEFORE queuing so inline delivery records failure #10 and trips circuit breaker
        _mockHttpHandler.ResponseStatusCode = HttpStatusCode.InternalServerError;
        _mockHttpHandler.ResponseContent = "Service down";

        await _webhookService.QueueDeliveryAsync(Constants.WebhookTopics.OrderCreated, new { OrderId = Guid.NewGuid() }, Guid.NewGuid(), "Order");

        using (var db = _fixture.CreateDbContext())
        {
            var updatedSub = await db.WebhookSubscriptions.AsNoTracking().FirstAsync(s => s.Id == sub.Id);
            updatedSub.IsActive.ShouldBeFalse();
            updatedSub.ConsecutiveFailures.ShouldBe(10);
            updatedSub.AutoDisabledAtUtc.ShouldNotBeNull();
            updatedSub.AutoDisabledReason.ShouldNotBeNullOrWhiteSpace();
            updatedSub.AutoDisabledReason!.ShouldContain("10");

            // Queued sibling delivery was abandoned cleanly
            var siblingDelivery = await db.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == siblingDeliveryId);
            siblingDelivery.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);

            // Audit trail entry logged for circuit-breaker deactivation
            var breakerAudit = await db.AuditTrailEntries.AsNoTracking()
                .FirstOrDefaultAsync(a => a.EntityType == "WebhookSubscription" && a.EntityId == sub.Id && a.Action == AuditAction.Deactivated);
            breakerAudit.ShouldNotBeNull();
        }

        // Manual re-enable resets breaker counters cleanly
        var reEnableResult = await _webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = sub.Id,
            IsActive = true
        });
        reEnableResult.Success.ShouldBeTrue();
        reEnableResult.ResultObject!.IsActive.ShouldBeTrue();
        reEnableResult.ResultObject.ConsecutiveFailures.ShouldBe(0);
        reEnableResult.ResultObject.AutoDisabledAtUtc.ShouldBeNull();
        reEnableResult.ResultObject.AutoDisabledReason.ShouldBeNull();
    }

    [Fact]
    public async Task CircuitBreaker_ResetsConsecutiveFailuresOnSuccess_AndTestPingNeverTripsBreaker()
    {
        var createResult = await _webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Recovering Endpoint",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/recover"
        });
        var sub = createResult.ResultObject!;

        // Pre-populate 9 failures (legacy upgrade row simulation: AutoDisabledAtUtc = null)
        using (var db = _fixture.CreateDbContext())
        {
            var entity = await db.WebhookSubscriptions.FirstAsync(s => s.Id == sub.Id);
            entity.ConsecutiveFailures = 9;
            await db.SaveChangesAsync();
        }

        // Failed test ping must NOT trip circuit breaker
        _mockHttpHandler.ResponseStatusCode = HttpStatusCode.BadGateway;
        _mockHttpHandler.ResponseContent = "Bad Gateway";
        var testResult = await _webhookService.SendTestAsync(sub.Id);
        testResult.Success.ShouldBeFalse();

        using (var db = _fixture.CreateDbContext())
        {
            var afterPing = await db.WebhookSubscriptions.AsNoTracking().FirstAsync(s => s.Id == sub.Id);
            afterPing.IsActive.ShouldBeTrue();
            afterPing.AutoDisabledAtUtc.ShouldBeNull();
        }

        // Next real delivery succeeds (set 200 OK BEFORE QueueDeliveryAsync since it delivers inline) -> resets ConsecutiveFailures to 0
        _mockHttpHandler.ResponseStatusCode = HttpStatusCode.OK;
        _mockHttpHandler.ResponseContent = "ok";
        await _webhookService.QueueDeliveryAsync(Constants.WebhookTopics.OrderCreated, new { OrderId = Guid.NewGuid() }, Guid.NewGuid(), "Order");

        using (var db = _fixture.CreateDbContext())
        {
            var recovered = await db.WebhookSubscriptions.AsNoTracking().FirstAsync(s => s.Id == sub.Id);
            recovered.IsActive.ShouldBeTrue();
            recovered.ConsecutiveFailures.ShouldBe(0);
            recovered.AutoDisabledAtUtc.ShouldBeNull();
        }
    }

    [Fact]
    public async Task AuditHardening_DeliverAsync_AbandonsQueuedDeliveryWhenSubscriptionIsInactive()
    {
        var createResult = await _webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Paused Endpoint",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/paused"
        });
        var sub = createResult.ResultObject!;

        // Disable subscription before delivery executes
        var disableResult = await _webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = sub.Id,
            IsActive = false
        });
        disableResult.Success.ShouldBeTrue();

        var deliveryId = Guid.NewGuid();
        using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = deliveryId,
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = sub.Id,
                Topic = Constants.WebhookTopics.OrderCreated,
                TargetUrl = sub.TargetUrl,
                RequestBody = "{}",
                Status = OutboundDeliveryStatus.Pending,
                DateCreated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        _mockHttpHandler.ResponseStatusCode = HttpStatusCode.OK;
        await _webhookService.DeliverAsync(deliveryId);

        _mockHttpHandler.ReceivedRequests.Count.ShouldBe(0);
        using (var db = _fixture.CreateDbContext())
        {
            var delivery = await db.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == deliveryId);
            delivery.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        }
    }
}
