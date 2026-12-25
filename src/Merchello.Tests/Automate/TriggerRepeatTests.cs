using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Discounts.Models;
using Merchello.Core.ExchangeRates.Notifications;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Umbraco Automate drops a trigger event whose idempotency key it has seen recently. An event that happens again
/// therefore needs a new key, and the same event handled again must keep its key.
/// </summary>
[Collection("Integration Tests")]
public class TriggerRepeatTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private readonly List<INotification> _published = [];

    public Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// Each factory returns a new notification about the same entity with the same values.
    /// </summary>
    private static readonly Dictionary<string, Func<INotification>> RepeatableEvents = CreateRepeatableEvents();

    public static TheoryData<string> RepeatableEventNames => new(RepeatableEvents.Keys);

    [Theory]
    [MemberData(nameof(RepeatableEventNames))]
    public async Task EventThatHappensAgainWithTheSameValues_GetsANewKey_AndRedeliveryKeepsItsKey(string eventName)
    {
        var first = RepeatableEvents[eventName]();
        var second = RepeatableEvents[eventName]();

        var firstKey = await GetTriggerKeyAsync(first);
        var redeliveredKey = await GetTriggerKeyAsync(first);
        var secondKey = await GetTriggerKeyAsync(second);

        redeliveredKey.ShouldBe(firstKey);
        secondKey.ShouldNotBe(firstKey);
    }

    [Fact]
    public async Task InvoicePaid_ExtraPaymentAndCaptureEvent_KeepTheKey()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await RecordPaymentAsync(invoice.Id, 100m);
        var firstKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(payment));

        var captureKey = await GetTriggerKeyAsync(new PaymentCapturedNotification(payment, 100m));
        var extraPayment = await RecordPaymentAsync(invoice.Id, 25m);
        var extraKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(extraPayment));

        captureKey.ShouldBe(firstKey);
        extraKey.ShouldBe(firstKey);
    }

    [Fact]
    public async Task InvoicePaid_TwoPartPaymentsHandledLate_ShareOneKey()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var firstHalf = await RecordPaymentAsync(invoice.Id, 50m);
        var secondHalf = await RecordPaymentAsync(invoice.Id, 50m);

        var firstKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(firstHalf));
        var secondKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(secondHalf));

        secondKey.ShouldBe(firstKey);
    }

    [Fact]
    public async Task InvoicePaid_AgainAfterAnItemWasAdded_GetsANewKey()
    {
        var invoice = await CreateInvoiceAsync(100m);
        var payment = await RecordPaymentAsync(invoice.Id, 100m);
        var firstKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(payment));

        var stored = await fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        stored.Total = 120m;
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var remainder = await RecordPaymentAsync(invoice.Id, 20m);
        var secondKey = await GetTriggerKeyAsync(new PaymentCreatedNotification(remainder));

        secondKey.ShouldNotBe(firstKey);
    }

    private static Dictionary<string, Func<INotification>> CreateRepeatableEvents()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), InvoiceNumber = "INV-1", CurrencyCode = "GBP", StoreCurrencyCode = "GBP" };
        var order = new Order { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Invoice = invoice, DateUpdated = DateTime.UtcNow, FulfilmentRetryCount = 3 };
        var shipment = new Shipment { Id = Guid.NewGuid(), OrderId = order.Id, Order = order };
        var discount = new Discount { Id = Guid.NewGuid(), Name = "Ten off", Code = "TEN" };
        var basket = new Basket { Id = Guid.NewGuid() };
        var product = new ProductRoot { Id = Guid.NewGuid(), RootName = "Mug" };
        var customer = new Customer { Id = Guid.NewGuid(), Email = "shopper@example.com", DateUpdated = DateTime.UtcNow };
        var packed = new CustomOrderStatus { Id = Guid.NewGuid(), Alias = "packed", Name = "Packed" };
        var provider = new FulfilmentProviderConfiguration { ProviderKey = "shipbob", DisplayName = "ShipBob" };
        var productId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        return new()
        {
            ["Low stock"] = () => new LowStockNotification(productId, warehouseId, "Mug", 2, 5),
            ["Stock adjusted"] = () => new StockAdjustedNotification(productId, warehouseId, 5, 2, "Count"),
            ["Exchange rate fetch failed"] = () => new ExchangeRateFetchFailedNotification("frankfurter", "GBP", "Timeout", 1),
            ["Shipment status changed"] = () => new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Preparing, ShipmentStatus.Shipped),
            ["Order status changed"] = () => new OrderStatusChangedNotification(order, OrderStatus.OnHold, OrderStatus.Processing),
            ["Order custom status changed"] = () => new OrderCustomStatusChangedNotification(order, null, packed),
            ["Fulfilment submission failed"] = () => new FulfilmentSubmissionFailedNotification(order, provider, "Rejected"),
            ["Invoice cancelled"] = () => new InvoiceCancelledNotification(invoice, "No payment", 1),
            ["Payment failed"] = () => new PaymentFailedNotification(invoice.Id, "stripe", "pi_1", isCancelled: false, "Declined"),
            ["Product saved"] = () => new ProductSavedNotification(product),
            ["Customer updated"] = () => new CustomerSavedNotification(customer),
            ["Discount code applied"] = () => new DiscountCodeAppliedNotification(basket, discount),
            ["Discount status changed"] = () => new DiscountStatusChangedNotification(discount, DiscountStatus.Disabled, DiscountStatus.Active),
            ["Digital product delivered"] = () => new DigitalProductDeliveredNotification(invoice, new List<DownloadLink>()),
        };
    }

    /// <summary>
    /// Sends the notification through the bridge and returns the key of the trigger event that Automate receives.
    /// </summary>
    private async Task<string> GetTriggerKeyAsync(INotification notification)
    {
        _published.Clear();
        var handler = CreateBridgeHandler();
        await (Task)typeof(INotificationAsyncHandler<>)
            .MakeGenericType(notification.GetType())
            .GetMethod(nameof(INotificationAsyncHandler<INotification>.HandleAsync), [notification.GetType(), typeof(CancellationToken)])!
            .Invoke(handler, [notification, CancellationToken.None])!;

        var bridged = _published.ShouldHaveSingleItem();
        var triggerType = typeof(InvoicePaidTrigger).Assembly.GetTypes().Single(t =>
            !t.IsAbstract &&
            t.BaseType is { IsGenericType: true } baseType &&
            baseType.GetGenericTypeDefinition() == typeof(MerchelloNotificationTriggerBase<,,>) &&
            baseType.GetGenericArguments()[2] == bridged.GetType());
        var trigger = Activator.CreateInstance(triggerType, new TriggerInfrastructure(Mock.Of<IEditableModelResolver>()))!;
        var mapEvent = triggerType.GetMethod("MapEvent", [bridged.GetType()])!;
        var triggerEvent = ((IEnumerable<object>)mapEvent.Invoke(trigger, [bridged])!).ShouldHaveSingleItem();

        return (string)triggerEvent.GetType().GetProperty("IdempotencyKey")!.GetValue(triggerEvent)!;
    }

    private MerchelloAutomateNotificationBridgeHandler CreateBridgeHandler()
    {
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => _published.Add(n))
            .Returns(Task.CompletedTask);

        return new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IOptionsMonitor<MerchelloAutomateOptions>>(o => o.CurrentValue == new MerchelloAutomateOptions { Enabled = true }),
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);
    }

    private async Task<Invoice> CreateInvoiceAsync(decimal total)
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: total);
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task<Payment> RecordPaymentAsync(Guid invoiceId, decimal amount)
    {
        var result = await fixture.GetService<IPaymentService>().RecordManualPaymentAsync(
            new RecordManualPaymentParameters { InvoiceId = invoiceId, Amount = amount, PaymentMethod = "Bank transfer" });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }
}
