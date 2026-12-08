using Merchello.Core;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Email.Services;

[Collection("Integration Tests")]
public class SampleNotificationFactoryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ISampleNotificationFactory _factory;
    private readonly IEmailTopicRegistry _topicRegistry;
    private readonly IEmailTokenResolver _tokenResolver;

    public SampleNotificationFactoryTests(ServiceTestFixture fixture)
    {
        _factory = fixture.GetService<ISampleNotificationFactory>();
        _topicRegistry = fixture.GetService<IEmailTopicRegistry>();
        _tokenResolver = fixture.GetService<IEmailTokenResolver>();
    }

    [Fact]
    public void AllRegisteredTopics_HaveSampleNotificationMatchingTopicNotificationTypeAndTokens()
    {
        var topics = _topicRegistry.GetAllTopics();
        topics.ShouldNotBeEmpty();

        foreach (var topic in topics)
        {
            var sample = _factory.CreateSampleNotification(topic.Topic);
            sample.ShouldNotBeNull($"Topic '{topic.Topic}' must return a sample notification.");
            topic.NotificationType.IsInstanceOfType(sample).ShouldBeTrue(
                $"Sample for topic '{topic.Topic}' should be assignable to {topic.NotificationType.Name} but was {sample!.GetType().Name}.");

            var tokens = _tokenResolver.GetAvailableTokens(topic.Topic);
            tokens.ShouldNotBeEmpty($"Topic '{topic.Topic}' should expose available email tokens.");
        }
    }

    [Fact]
    public void CreateSampleNotification_InvoiceCreated_IncludesPurchaseOrder()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.InvoiceCreated);

        var invoiceNotification = notification.ShouldBeOfType<InvoiceSavedNotification>();
        invoiceNotification.Invoice.PurchaseOrder.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void CreateSampleNotification_OrderCreated_IncludesBiDirectionalInvoiceLinkAndPurchaseOrder()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.OrderCreated);

        var orderNotification = notification.ShouldBeOfType<OrderCreatedNotification>();
        var invoice = orderNotification.Order.Invoice;
        invoice.ShouldNotBeNull();
        invoice!.PurchaseOrder.ShouldNotBeNullOrWhiteSpace();
        invoice.Orders.ShouldNotBeNull();
        invoice.Orders!.ShouldContain(o => o.Id == orderNotification.Order.Id);
    }

    [Fact]
    public void CreateSampleNotification_ShipmentShipped_IncludesOrderAndInvoiceNavigation()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.ShipmentShipped);

        var shipmentNotification = notification.ShouldBeOfType<ShipmentStatusChangedNotification>();
        shipmentNotification.Shipment.Order.ShouldNotBeNull();
        shipmentNotification.Shipment.Order!.Invoice.ShouldNotBeNull();
        shipmentNotification.Shipment.Order.Invoice!.BillingAddress.Email.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void CreateSampleNotification_PaymentFailed_ReturnsPaymentFailedNotification()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.PaymentFailed);

        var failed = notification.ShouldBeOfType<PaymentFailedNotification>();
        failed.Invoice.ShouldNotBeNull();
        failed.Reason.ShouldNotBeNullOrWhiteSpace();
        failed.Amount.ShouldNotBeNull();
        failed.Amount!.Value.ShouldBeGreaterThan(0m);
    }

    [Fact]
    public void CreateSampleNotification_PaymentRefunded_LinksRefundPaymentToInvoice()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.PaymentRefunded);

        var refunded = notification.ShouldBeOfType<PaymentRefundedNotification>();
        refunded.RefundPayment.Invoice.ShouldNotBeNull();
        refunded.RefundPayment.InvoiceId.ShouldBe(refunded.RefundPayment.Invoice!.Id);
    }

    [Fact]
    public void CreateSampleNotification_AbandonedCart_IncludesLineItemsAndUnsubscribeLink()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.CheckoutAbandonedFirst);

        var abandoned = notification.ShouldBeOfType<CheckoutAbandonedFirstNotification>();
        abandoned.LineItems.ShouldNotBeEmpty();
        abandoned.UnsubscribeLink.ShouldNotBeNullOrWhiteSpace();
        abandoned.RecoveryLink.ShouldNotBeNullOrWhiteSpace();
        abandoned.RecoveryLink!.ShouldContain("/checkout/recover/");
    }

    [Fact]
    public void CreateSampleNotification_FulfilmentSupplierOrder_ReturnsSupplierOrderNotification()
    {
        var notification = _factory.CreateSampleNotification(Constants.EmailTopics.FulfilmentSupplierOrder);

        var supplierOrderNotification = notification.ShouldBeOfType<SupplierOrderNotification>();
        supplierOrderNotification.SupplierEmail.ShouldBe("supplier@example.com");
        supplierOrderNotification.OrderNumber.ShouldBe("ORD-00001");
    }
}
