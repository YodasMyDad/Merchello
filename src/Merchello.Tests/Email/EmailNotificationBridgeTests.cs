using Merchello.Core;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Email;

[Collection("Integration")]
public class EmailNotificationBridgeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloNotificationPublisher _notificationPublisher;

    public EmailNotificationBridgeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _notificationPublisher = fixture.GetService<IMerchelloNotificationPublisher>();
    }

    [Fact]
    public async Task CustomerSavedNotification_QueuesCustomerUpdatedEmailTopic()
    {
        await CreateEmailConfigurationAsync(Constants.EmailTopics.CustomerUpdated, "Customer Updated");
        var customer = _fixture.CreateDataBuilder().CreateCustomer(email: "customer.updated@example.com");
        await _fixture.DbContext.SaveChangesAsync();

        await _notificationPublisher.PublishAsync(new CustomerSavedNotification(customer));

        using var verifyContext = _fixture.CreateDbContext();
        var deliveries = await verifyContext.OutboundDeliveries
            .AsNoTracking()
            .Where(x => x.DeliveryType == OutboundDeliveryType.Email)
            .ToListAsync();

        deliveries.Count.ShouldBe(1);
        deliveries[0].Topic.ShouldBe(Constants.EmailTopics.CustomerUpdated);
    }

    [Fact]
    public async Task ShipmentCreatedNotification_QueuesShipmentCreatedAndPreparingTopics()
    {
        await CreateEmailConfigurationAsync(Constants.EmailTopics.ShipmentCreated, "Shipment Created");
        await CreateEmailConfigurationAsync(Constants.EmailTopics.ShipmentPreparing, "Shipment Preparing");

        var builder = _fixture.CreateDataBuilder();
        var order = builder.CreateOrder();
        var shipment = builder.CreateShipment(order);
        await builder.SaveChangesAsync();

        await _notificationPublisher.PublishAsync(new ShipmentCreatedNotification(shipment));

        using var verifyContext = _fixture.CreateDbContext();
        var topics = await verifyContext.OutboundDeliveries
            .AsNoTracking()
            .Where(x => x.DeliveryType == OutboundDeliveryType.Email)
            .Select(x => x.Topic)
            .ToListAsync();

        topics.ShouldContain(Constants.EmailTopics.ShipmentCreated);
        topics.ShouldContain(Constants.EmailTopics.ShipmentPreparing);
    }

    [Fact]
    public async Task ShipmentCreatedNotification_WhenAlreadyShipped_DoesNotQueuePreparingTopic()
    {
        await CreateEmailConfigurationAsync(Constants.EmailTopics.ShipmentCreated, "Shipment Created");
        await CreateEmailConfigurationAsync(Constants.EmailTopics.ShipmentPreparing, "Shipment Preparing");

        var builder = _fixture.CreateDataBuilder();
        var order = builder.CreateOrder();
        var shipment = builder.CreateShipment(order);
        shipment.Status = ShipmentStatus.Shipped;
        await builder.SaveChangesAsync();

        await _notificationPublisher.PublishAsync(new ShipmentCreatedNotification(shipment));

        using var verifyContext = _fixture.CreateDbContext();
        var topics = await verifyContext.OutboundDeliveries
            .AsNoTracking()
            .Where(x => x.DeliveryType == OutboundDeliveryType.Email)
            .Select(x => x.Topic)
            .ToListAsync();

        topics.ShouldContain(Constants.EmailTopics.ShipmentCreated);
        topics.ShouldNotContain(Constants.EmailTopics.ShipmentPreparing);
    }

    [Fact]
    public async Task PaymentFailedNotification_QueuesPaymentFailedEmailTopic()
    {
        await CreateEmailConfigurationAsync(Constants.EmailTopics.PaymentFailed, "Payment Failed");
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "failed@example.com", total: 95m);
        await builder.SaveChangesAsync();

        await _notificationPublisher.PublishAsync(new PaymentFailedNotification(
            invoice.Id,
            "stripe",
            "pi_failed_001",
            isCancelled: false,
            reason: "Card declined",
            amount: invoice.Total,
            currencyCode: invoice.CurrencyCode,
            invoice: invoice));

        using var verifyContext = _fixture.CreateDbContext();
        var deliveries = await verifyContext.OutboundDeliveries
            .AsNoTracking()
            .Where(x => x.DeliveryType == OutboundDeliveryType.Email)
            .ToListAsync();

        deliveries.Count.ShouldBe(1);
        deliveries[0].Topic.ShouldBe(Constants.EmailTopics.PaymentFailed);
    }

    [Fact]
    public async Task CheckoutAbandonedFirstNotification_SetsEmailsQueuedStateCounter()
    {
        await CreateEmailConfigurationAsync(Constants.EmailTopics.CheckoutAbandonedFirst, "Abandoned Cart 1");
        var notification = new CheckoutAbandonedFirstNotification
        {
            AbandonedCheckoutId = Guid.NewGuid(),
            CustomerEmail = "shopper@example.com",
            BasketTotal = 49.99m,
            CurrencyCode = "USD"
        };

        await _notificationPublisher.PublishAsync(notification);

        notification.State.ShouldContainKey("EmailsQueued");
        ((int)notification.State["EmailsQueued"]!).ShouldBe(1);
    }

    private async Task CreateEmailConfigurationAsync(string topic, string name)
    {
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = name,
            Topic = topic,
            Enabled = true,
            TemplatePath = "TestTemplate.cshtml",
            ToExpression = "test@example.com",
            SubjectExpression = "Test Subject"
        });

        await _fixture.DbContext.SaveChangesAsync();
    }
}
