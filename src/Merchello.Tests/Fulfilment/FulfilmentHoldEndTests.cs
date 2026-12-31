using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// When a 3PL ends a hold, everything that waited for it must follow: the status change is announced once, whichever
/// report ended the hold, and a paid digital item gets its download link.
/// </summary>
[Collection("Integration Tests")]
public class FulfilmentHoldEndTests : IClassFixture<ServiceTestFixture>
{
    private const string Reference = "3PL-END-1";

    private readonly ServiceTestFixture _fixture;
    private readonly RecordingNotificationPublisher _publisher;

    public FulfilmentHoldEndTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _publisher = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderEndsItsHold_MixedOrderPaidMeanwhile_AnnouncesOnceAndCreatesTheLink(bool viaShipment)
    {
        var (invoice, orderId) = await CreateMixedOrderAsync();
        var fulfilment = CreateService();
        await ReportStatusAsync(fulfilment, OrderStatus.OnHold);
        await PayAsync(invoice);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(0);

        if (viaShipment)
            await ReportShipmentAsync(fulfilment);
        await ReportStatusAsync(fulfilment, OrderStatus.Shipped);

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.Shipped);
        AssertHoldEndAnnouncedOnce(OrderStatus.Shipped);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 5)]
    [InlineData(true, 1)]
    public async Task SubmissionFails_WhileOnlyTheWindowHoldsTheOrder_AnnouncesOnceAndCreatesTheLink(bool throws, int maxAttempts)
    {
        var (invoice, orderId) = await CreateMixedOrderAsync();
        await PayAsync(invoice);
        await _fixture.DbContext.DownloadLinks.ExecuteDeleteAsync();
        var service = await CreateSubmittingServiceAsync(orderId, OrderHoldOwner.PostPurchase, throws, maxAttempts);

        await service.SubmitOrderAsync(orderId);
        _fixture.DbContext.ChangeTracker.Clear();

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.FulfilmentFailed);
        AssertHoldEndAnnouncedOnce(OrderStatus.FulfilmentFailed);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task SubmissionFails_WhileStaffHoldTheOrder_AnnouncesOnlyThatItWasSent()
    {
        var (_, orderId) = await CreateMixedOrderAsync();
        var service = await CreateSubmittingServiceAsync(orderId, OrderHoldOwner.Staff, throws: false, maxAttempts: 1);

        await service.SubmitOrderAsync(orderId);
        _fixture.DbContext.ChangeTracker.Clear();

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.OnHold);
        var change = _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem();
        change.OldStatus.ShouldNotBe(OrderStatus.OnHold);
        change.NewStatus.ShouldBe(OrderStatus.Processing);
        change.SuppressCustomerMessages.ShouldBeTrue();
    }

    [Fact]
    public async Task ShipmentReported_OrderNotOnHold_IsAnnouncedOnceWithoutMessagesToTheCustomer()
    {
        await CreateMixedOrderAsync();

        await ReportShipmentAsync(CreateService());

        var change = _publisher.Published.OfType<OrderStatusChangedNotification>().ShouldHaveSingleItem();
        change.OldStatus.ShouldNotBe(OrderStatus.OnHold);
        change.NewStatus.ShouldBe(OrderStatus.Shipped);
        change.SuppressCustomerMessages.ShouldBeTrue();
    }

    [Fact]
    public async Task LatePaymentHold_AfterAnExpiredProviderHold_BelongsToStaff()
    {
        var (invoice, orderId) = await CreateMixedOrderAsync();
        var fulfilment = CreateService();
        await ReportStatusAsync(fulfilment, OrderStatus.OnHold);
        (await _fixture.GetService<IUnpaidInvoiceExpirationService>()
            .ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(1);
        _fixture.DbContext.ChangeTracker.Clear();

        await PayAsync(invoice);
        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.OnHold);
        await ReportStatusAsync(fulfilment, OrderStatus.Processing);

        (await GetStatusAsync(orderId)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Webhook_FailsPartWay_IsRefusedAndTheResendIsProcessedOnce(bool withShipment)
    {
        var (invoice, orderId) = await CreateMixedOrderAsync();
        await ReportStatusAsync(CreateService(), OrderStatus.OnHold);
        await PayAsync(invoice);
        _publisher.Published.Clear();

        var failOnce = new Mock<IOrderStatusHandler>();
        failOnce.SetupSequence(h => h.CanTransitionAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transaction was deadlocked"))
            .ReturnsAsync(true);
        // The shipment already moves the order to Shipped, so report the next status to reach the handler.
        var reported = withShipment ? OrderStatus.Completed : OrderStatus.Shipped;
        var controller = CreateWebhookController(CreateService(failOnce.Object), reported, withShipment);

        (await SendWebhookAsync(controller)).ShouldBe(StatusCodes.Status500InternalServerError);
        (await GetStatusAsync(orderId)).ShouldBe(withShipment ? OrderStatus.Shipped : OrderStatus.OnHold);
        (await SendWebhookAsync(controller)).ShouldBe(StatusCodes.Status200OK);
        (await SendWebhookAsync(controller)).ShouldBe(StatusCodes.Status200OK);

        (await GetStatusAsync(orderId)).ShouldBe(reported);
        _publisher.Published.OfType<OrderStatusChangedNotification>().Count(n => n.OldStatus == OrderStatus.OnHold).ShouldBe(1);
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(1);
        (await _fixture.DbContext.Shipments.CountAsync()).ShouldBe(withShipment ? 1 : 0);
        failOnce.Verify(h => h.CanTransitionAsync(It.IsAny<Order>(), reported, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private void AssertHoldEndAnnouncedOnce(OrderStatus newStatus)
    {
        var holdEnds = _publisher.Published.OfType<OrderStatusChangedNotification>()
            .Where(n => n.OldStatus == OrderStatus.OnHold)
            .ToList();
        holdEnds.Count.ShouldBe(1);
        holdEnds[0].NewStatus.ShouldBe(newStatus);
    }

    private FulfilmentService CreateService(IOrderStatusHandler? statusHandler = null) =>
        statusHandler == null
            ? ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, (IMerchelloNotificationPublisher)_publisher)
            : ActivatorUtilities.CreateInstance<FulfilmentService>(
                _fixture.ServiceProvider, (IMerchelloNotificationPublisher)_publisher, statusHandler);

    /// <summary>A service whose 3PL refuses the order, and where a hold is placed while the submission runs.</summary>
    private async Task<FulfilmentService> CreateSubmittingServiceAsync(Guid orderId, OrderHoldOwner holdOwner, bool throws, int maxAttempts)
    {
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s
            .SetProperty(o => o.Status, OrderStatus.ReadyToFulfill)
            .SetProperty(o => o.FulfilmentProviderConfigurationId, (Guid?)null)
            .SetProperty(o => o.FulfilmentProviderReference, (string?)null));
        var config = await _fixture.DbContext.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().SingleAsync();
        (await _fixture.DbContext.Warehouses.SingleAsync()).FulfilmentProviderConfigurationId = config.Id;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var provider = CreateProvider();
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
                {
                    OrderId = orderId,
                    NewStatus = OrderStatus.OnHold,
                    RequestedBy = holdOwner
                })).ResultObject.ShouldBeTrue();
                _fixture.DbContext.ChangeTracker.Clear();
                return throws
                    ? throw new HttpRequestException("No connection")
                    : new FulfilmentOrderResult { Success = false, ErrorCode = "ConfigurationError", ErrorMessage = "Bad address" };
            });
        return ActivatorUtilities.CreateInstance<FulfilmentService>(
            _fixture.ServiceProvider,
            (IMerchelloNotificationPublisher)_publisher,
            CreateProviderManager(provider, config),
            Options.Create(new FulfilmentSettings { MaxRetryAttempts = maxAttempts }));
    }

    private FulfilmentWebhookController CreateWebhookController(IFulfilmentService service, OrderStatus reported, bool withShipment)
    {
        var provider = CreateProvider();
        provider.Setup(p => p.ValidateWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        provider.Setup(p => p.ProcessWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FulfilmentWebhookResult
            {
                Success = true,
                EventType = "order.updated",
                StatusUpdates = [CreateStatusUpdate(reported)],
                ShipmentUpdates = withShipment ? [CreateShipmentUpdate()] : []
            });
        var config = _fixture.DbContext.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().AsNoTracking().Single();
        return new FulfilmentWebhookController(
            CreateProviderManager(provider, config), service, NullLogger<FulfilmentWebhookController>.Instance);
    }

    private async Task<int?> SendWebhookAsync(FulfilmentWebhookController controller)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"topic":"order.updated"}"""));
        context.Request.Headers["webhook-id"] = "msg-resent";
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        var response = await controller.HandleWebhook("shipbob", CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        return response.ShouldBeAssignableTo<ObjectResult>()!.StatusCode;
    }

    private static Mock<IFulfilmentProvider> CreateProvider()
    {
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderSubmission = true,
            SupportsWebhooks = true
        });
        return provider;
    }

    private static IFulfilmentProviderManager CreateProviderManager(Mock<IFulfilmentProvider> provider, FulfilmentProviderConfiguration config)
    {
        var registered = new RegisteredFulfilmentProvider(provider.Object, config);
        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        manager.Setup(m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        return manager.Object;
    }

    private static FulfilmentStatusUpdate CreateStatusUpdate(OrderStatus status) => new()
    {
        ProviderReference = Reference,
        ProviderStatus = status.ToString(),
        MappedStatus = status,
        StatusDate = DateTime.UtcNow
    };

    private static FulfilmentShipmentUpdate CreateShipmentUpdate() => new()
    {
        ProviderReference = Reference,
        ProviderShipmentId = "SHIP-1",
        TrackingNumber = "TRACK-1",
        ShippedDate = DateTime.UtcNow
    };

    private async Task ReportStatusAsync(IFulfilmentService fulfilment, OrderStatus status)
    {
        (await fulfilment.ProcessStatusUpdateAsync(CreateStatusUpdate(status))).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ReportShipmentAsync(IFulfilmentService fulfilment)
    {
        (await fulfilment.ProcessShipmentUpdateAsync(CreateShipmentUpdate())).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task PayAsync(Invoice invoice)
    {
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = "txn-late",
            Amount = invoice.Total,
            AllowRecordOnExpiredInvoice = true
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<OrderStatus> GetStatusAsync(Guid orderId) =>
        await _fixture.DbContext.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).SingleAsync();

    private async Task<(Invoice Invoice, Guid OrderId)> CreateMixedOrderAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Warehouse", "GB");
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var product = builder.CreateProduct("Physical Variant", builder.CreateProductRoot("Physical", taxGroup), price: 10m);
        builder.CreateProductWarehouse(product, warehouse, stock: 10).ReservedStock = 1;
        var digitalRoot = builder.CreateProductRoot("Digital", taxGroup);
        digitalRoot.IsDigitalProduct = true;
        digitalRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
        digitalRoot.SetDigitalFileIds([Guid.NewGuid().ToString()]);
        var digital = builder.CreateProduct("Digital Variant", digitalRoot, price: 5m);
        var config = builder.CreateFulfilmentProviderConfiguration();

        var invoice = builder.CreateInvoice(customer: builder.CreateCustomer(email: "mixed@example.com"), total: 15m);
        invoice.SubTotal = 15m;
        invoice.Tax = 0m;
        invoice.BasketId = Guid.NewGuid();
        invoice.DateCreated = DateTime.UtcNow.AddDays(-5);
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        builder.CreateLineItem(order, product: product, name: "Physical", quantity: 1, amount: 10m);
        builder.CreateLineItem(order, product: digital, name: "Digital", quantity: 1, amount: 5m)
            .ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, order.Id);
    }
}
