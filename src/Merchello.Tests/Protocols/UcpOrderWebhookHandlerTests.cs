using System.Net;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Tests for UcpOrderWebhookHandler - sending RFC 9421 signed v2026-08-25 order webhooks to UCP platforms.
/// </summary>
public class UcpOrderWebhookHandlerTests : IDisposable
{
    private readonly InMemoryMerchelloTestHost _host = new();
    private readonly Mock<IInvoiceService> _invoiceServiceMock;
    private readonly UcpOrderMapper _orderMapper;
    private readonly Mock<IUcpHttpMessageSigner> _httpMessageSignerMock;
    private readonly Mock<ISigningKeyStore> _signingKeyStoreMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<IMerchelloNotificationPublisher> _notificationPublisherMock;
    private readonly Mock<ILogger<UcpOrderWebhookHandler>> _loggerMock;
    private readonly UcpOrderWebhookHandler _handler;
    private readonly MockHttpMessageHandler _mockHandler;
    private readonly ProtocolSettings _settings;
    private readonly ICurrencyService _currencyService;
    private readonly InvoiceFactory _invoiceFactory;
    private readonly OrderFactory _orderFactory = new();
    private readonly LineItemFactory _lineItemFactory;
    private readonly ShipmentFactory _shipmentFactory = new();
    private readonly AddressFactory _addressFactory = new();

    public UcpOrderWebhookHandlerTests()
    {
        _invoiceServiceMock = new Mock<IInvoiceService>();
        _httpMessageSignerMock = new Mock<IUcpHttpMessageSigner>();
        _signingKeyStoreMock = new Mock<ISigningKeyStore>();
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        _loggerMock = new Mock<ILogger<UcpOrderWebhookHandler>>();

        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings
        {
            DefaultRounding = MidpointRounding.AwayFromZero,
            StoreCurrencyCode = "USD"
        }));
        _currencyService = currencyService;
        _orderMapper = new UcpOrderMapper(currencyService);
        _invoiceFactory = new InvoiceFactory(currencyService);
        _lineItemFactory = new LineItemFactory(currencyService);

        _mockHandler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(_mockHandler);
        _httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);

        _signingKeyStoreMock.Setup(x => x.GetCurrentKeyIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync("test-key-id");
        _httpMessageSignerMock
            .Setup(x => x.SignRequestAsync(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<byte[]>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback<HttpRequestMessage, byte[], string, CancellationToken>((req, _, kid, _) =>
            {
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.SignatureInput, $"sig1=(\"@method\" \"@authority\" \"@path\" \"content-digest\");keyid=\"{kid}\";alg=\"ecdsa-p256-sha256\"");
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.Signature, "sig1=:TESTSIG:");
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.ContentDigest, "sha-256=:TESTDIGEST:");
            })
            .ReturnsAsync(new UcpSignedHttpHeaders
            {
                KeyId = "test-key-id",
                SignatureInput = "sig1=(\"@method\" \"@authority\" \"@path\" \"content-digest\");keyid=\"test-key-id\";alg=\"ecdsa-p256-sha256\"",
                Signature = "sig1=:TESTSIG:",
                ContentDigest = "sha-256=:TESTDIGEST:"
            });

        _settings = new ProtocolSettings
        {
            PublicBaseUrl = "https://store.example.com",
            Ucp = new UcpSettings
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                WebhookTimeoutSeconds = 30,
                Capabilities = new UcpCapabilitySettings { Order = true }
            }
        };

        _handler = new UcpOrderWebhookHandler(
            _invoiceServiceMock.Object,
            _orderMapper,
            new UcpWebhookDeliveryService(
                _host.ScopeProvider,
                _httpMessageSignerMock.Object,
                _signingKeyStoreMock.Object,
                _httpClientFactoryMock.Object,
                _notificationPublisherMock.Object,
                Options.Create(_settings),
                Options.Create(new MerchelloSettings()),
                Options.Create(new WebhookSettings()),
                NullLogger<UcpWebhookDeliveryService>.Instance),
            _notificationPublisherMock.Object,
            Options.Create(_settings),
            _loggerMock.Object,
            Options.Create(new MerchelloSettings()));
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_SendsRfc9421SignedWebhookForUcpOrder()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        var request = _mockHandler.ReceivedRequests[0];
        request.RequestUri!.ToString().ShouldBe("https://agent.example.com/webhooks/orders");
        request.Headers.Contains(ProtocolHeaders.Signature).ShouldBeTrue();
        request.Headers.Contains(ProtocolHeaders.SignatureInput).ShouldBeTrue();
        request.Headers.Contains(ProtocolHeaders.ContentDigest).ShouldBeTrue();
        request.Headers.Contains(ProtocolHeaders.WebhookId).ShouldBeTrue();
        request.Headers.Contains(ProtocolHeaders.WebhookTimestamp).ShouldBeTrue();
        request.Headers.GetValues(ProtocolHeaders.UcpAgent).First().ShouldContain("https://store.example.com/.well-known/ucp");

        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.shipped");
    }

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_DoesNotSendForNonUcpOrder()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateWebInvoice(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(0);
    }

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_DoesNotSendWhenNoWebhookUrl()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithoutWebhookUrl(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(0);
    }

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_LeavesTransient500ForTheBackgroundJob()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        _mockHandler.ResponseStatusCode = HttpStatusCode.InternalServerError;

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        // One attempt in the request; the background job makes the others.
        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        await ShouldBeStoredAsync(OutboundDeliveryStatus.Retrying);
    }

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_DoesNotRetryNonTransient400()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        _mockHandler.ResponseStatusCode = HttpStatusCode.BadRequest;

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        await ShouldBeStoredAsync(OutboundDeliveryStatus.Abandoned);
    }

    [Fact]
    public async Task HandleAsync_OrderStatusChanged_DoesNotBreakOnHttpException()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        _mockHandler.ExceptionToThrow = new HttpRequestException("Connection refused");

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        await ShouldBeStoredAsync(OutboundDeliveryStatus.Retrying);
    }

    [Fact]
    public async Task HandleAsync_ShipmentCreated_Preparing_DoesNotClaimShipped()
    {
        var orderId = Guid.NewGuid();
        var order = CreateOrder(orderId);
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");

        _invoiceServiceMock.Setup(x => x.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var shipment = CreateShipment(order, ShipmentStatus.Preparing);

        await _handler.HandleAsync(new ShipmentCreatedNotification(shipment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.processing");
    }

    [Fact]
    public async Task HandleAsync_ShipmentCreated_Shipped_SendsOrderShippedWebhook()
    {
        var orderId = Guid.NewGuid();
        var order = CreateOrder(orderId);
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");

        _invoiceServiceMock.Setup(x => x.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var shipment = CreateShipment(order, ShipmentStatus.Shipped);

        await _handler.HandleAsync(new ShipmentCreatedNotification(shipment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.shipped");
    }

    [Fact]
    public async Task HandleAsync_ShipmentStatusChanged_ToDelivered_SendsOrderDeliveredWebhook()
    {
        var orderId = Guid.NewGuid();
        var order = CreateOrder(orderId);
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");

        _invoiceServiceMock.Setup(x => x.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var shipment = CreateShipment(order, ShipmentStatus.Delivered);

        await _handler.HandleAsync(
            new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Shipped, ShipmentStatus.Delivered),
            CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.delivered");
    }

    [Fact]
    public async Task HandleAsync_PaymentRefunded_SendsOrderAdjustedWithAdjustmentsArray()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        var originalPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow.AddMinutes(-5)
        };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -25m,
            PaymentType = PaymentType.PartialRefund,
            PaymentSuccess = true,
            RefundReason = "Damaged item",
            DateCreated = DateTime.UtcNow
        };
        invoice.Payments = [originalPayment, refundPayment];

        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new PaymentRefundedNotification(refundPayment, originalPayment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.adjusted");
        var adjustments = payload.RootElement.GetProperty("adjustments");
        adjustments.GetArrayLength().ShouldBe(1);
        adjustments[0].GetProperty("type").GetString().ShouldBe("refund");
        adjustments[0].GetProperty("totals")[0].GetProperty("amount").GetInt64().ShouldBe(-2500);
        adjustments[0].GetProperty("status").GetString().ShouldBe("completed");
    }

    [Fact]
    public async Task HandleAsync_ShipmentCreated_DoesNotSendWhenOrderNotFound()
    {
        var orderId = Guid.NewGuid();
        _invoiceServiceMock.Setup(x => x.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Order?)null);

        var shipment = CreateShipment(orderId, ShipmentStatus.Shipped);

        await _handler.HandleAsync(new ShipmentCreatedNotification(shipment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(0);
    }

    [Fact]
    public async Task HandleAsync_ShipmentDelivered_SendsWebhook()
    {
        var orderId = Guid.NewGuid();
        var order = CreateOrder(orderId);
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");

        _invoiceServiceMock.Setup(x => x.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(order);
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var shipment = CreateShipment(order, ShipmentStatus.Delivered);

        await _handler.HandleAsync(new ShipmentSavedNotification(shipment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.delivered");
    }

    [Fact]
    public async Task HandleAsync_ShipmentNotDelivered_DoesNotSendWebhook()
    {
        var shipment = CreateShipment(Guid.NewGuid(), ShipmentStatus.Shipped);

        await _handler.HandleAsync(new ShipmentSavedNotification(shipment), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(0);
        _invoiceServiceMock.Verify(x => x.GetOrderWithDetailsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(OrderStatus.Pending, OrderStatus.Processing, "order.processing")]
    [InlineData(OrderStatus.Processing, OrderStatus.Shipped, "order.shipped")]
    [InlineData(OrderStatus.Shipped, OrderStatus.Completed, "order.delivered")]
    [InlineData(OrderStatus.Processing, OrderStatus.Cancelled, "order.canceled")]
    [InlineData(OrderStatus.Pending, OrderStatus.OnHold, "order.updated")]
    public async Task HandleAsync_MapsEventTypeCorrectly(OrderStatus oldStatus, OrderStatus newStatus, string expectedEvent)
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, oldStatus, newStatus), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        using var payload = JsonDocument.Parse(_mockHandler.CapturedRequestBodies[0]);
        payload.RootElement.GetProperty("event").GetString().ShouldBe(expectedEvent);
    }

    [Fact]
    public async Task HandleAsync_OrderChangesWhileItIsRead_LastEventHasTheNewestState()
    {
        var order = CreateOrder(Guid.NewGuid());
        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        // Another server stores its event after this one has read the order: the tax is 20 by then.
        var isFirst = true;
        _notificationPublisherMock
            .Setup(x => x.PublishCancelableAsync(It.IsAny<ProtocolWebhookSendingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (isFirst)
                {
                    isFirst = false;
                    invoice.Tax = 20m;
                    invoice.Total = invoice.SubTotal + 20m;
                    await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Processing), CancellationToken.None);
                }

                return false;
            });

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Processing, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.CapturedRequestBodies.Count.ShouldBe(2);
        _mockHandler.CapturedRequestBodies.ShouldAllBe(body => body.Contains("""{"type":"tax","amount":2000,"""));
        _mockHandler.CapturedRequestBodies[1].ShouldContain("order.shipped");
    }

    [Fact]
    public async Task HandleAsync_PayloadContainsV20260825OrderFields()
    {
        var order = CreateOrder(Guid.NewGuid());
        order.LineItems =
        [
            CreateProductLineItem(order.Id, "TEST-SKU", "Test Product", 2, 19.99m)
        ];

        var invoice = CreateUcpInvoiceWithWebhookUrl(order, "https://agent.example.com/webhooks/orders");
        invoice.SubTotal = 39.98m;
        invoice.Tax = 4.00m;
        invoice.Total = 43.98m;

        _invoiceServiceMock.Setup(x => x.GetInvoiceAsync(order.InvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        await _handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        _mockHandler.ReceivedRequests.Count.ShouldBe(1);
        var content = _mockHandler.CapturedRequestBodies[0];
        using var payload = JsonDocument.Parse(content);

        var ucp = payload.RootElement.GetProperty("ucp");
        ucp.GetProperty("version").GetString().ShouldBe(ProtocolVersions.CurrentUcpVersion);
        ucp.GetProperty("capabilities").ValueKind.ShouldBe(JsonValueKind.Object);
        ucp.GetProperty("capabilities").TryGetProperty(UcpCapabilityNames.Order, out _).ShouldBeTrue();

        payload.RootElement.GetProperty("event").GetString().ShouldBe("order.shipped");
        payload.RootElement.GetProperty("id").GetString().ShouldBe(invoice.Id.ToString());
        payload.RootElement.GetProperty("currency").GetString().ShouldBe("USD");
        payload.RootElement.GetProperty("permalink_url").GetString().ShouldStartWith("https://store.example.com/order/");

        var totals = payload.RootElement.GetProperty("totals");
        totals.ValueKind.ShouldBe(JsonValueKind.Array);
        var totalsByType = totals.EnumerateArray().ToDictionary(
            t => t.GetProperty("type").GetString()!,
            t => t.GetProperty("amount").GetInt64());
        totalsByType["subtotal"].ShouldBe(3998);
        totalsByType["tax"].ShouldBe(400);
        totalsByType["total"].ShouldBe(4398);

        payload.RootElement.TryGetProperty("event_id", out var eventId).ShouldBeTrue();
        Guid.TryParse(eventId.GetString(), out _).ShouldBeTrue();
        payload.RootElement.TryGetProperty("created_time", out var createdTime).ShouldBeTrue();
        DateTimeOffset.TryParse(createdTime.GetString(), out _).ShouldBeTrue();
    }

    private async Task ShouldBeStoredAsync(OutboundDeliveryStatus status)
    {
        await using var db = _host.CreateDbContext();
        var stored = await db.OutboundDeliveries.SingleAsync();
        stored.DeliveryType.ShouldBe(OutboundDeliveryType.UcpWebhook);
        stored.Status.ShouldBe(status);
    }

    private Order CreateOrder(Guid orderId)
    {
        var order = _orderFactory.Create(
            invoiceId: Guid.NewGuid(),
            warehouseId: Guid.NewGuid(),
            shippingOptionId: Guid.NewGuid(),
            status: OrderStatus.Pending);
        order.Id = orderId;
        order.LineItems ??= [];
        return order;
    }

    private Invoice CreateUcpInvoiceWithWebhookUrl(Order order, string webhookUrl)
    {
        return CreateInvoiceForOrder(order, new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp,
            SessionId = "test-session-id",
            Metadata = new Dictionary<string, object>
            {
                [Constants.UcpMetadataKeys.WebhookUrl] = webhookUrl
            }
        });
    }

    private Invoice CreateUcpInvoiceWithoutWebhookUrl(Order order)
    {
        return CreateInvoiceForOrder(order, new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp,
            SessionId = "test-session-id",
            Metadata = new Dictionary<string, object>()
        });
    }

    private Invoice CreateWebInvoice(Order order)
    {
        return CreateInvoiceForOrder(order, new InvoiceSource
        {
            Type = Constants.InvoiceSources.Web
        });
    }

    private Invoice CreateInvoiceForOrder(Order order, InvoiceSource source)
    {
        var address = _addressFactory.CreateFromFormData(
            firstName: "Test",
            lastName: "Customer",
            address1: "123 Test St",
            address2: null,
            city: "Test City",
            postalCode: "10001",
            countryCode: "US",
            regionCode: null,
            phone: null,
            email: "test@example.com");

        var invoice = _invoiceFactory.CreateManual(
            invoiceNumber: $"INV-{Guid.NewGuid():N}"[..6],
            customerId: Guid.NewGuid(),
            billingAddress: address,
            shippingAddress: address,
            currencyCode: "USD",
            subTotal: 100m,
            tax: 10m,
            total: 110m);

        invoice.Id = order.InvoiceId;
        invoice.Source = source;
        invoice.Orders = [order];
        order.InvoiceId = invoice.Id;
        order.Invoice = invoice;
        return invoice;
    }

    private Shipment CreateShipment(Order order, ShipmentStatus status)
    {
        var address = _addressFactory.CreateFromFormData(
            firstName: "Test",
            lastName: "Customer",
            address1: "123 Test St",
            address2: null,
            city: "Test City",
            postalCode: "10001",
            countryCode: "US",
            regionCode: null,
            phone: null,
            email: "test@example.com");

        var shipment = _shipmentFactory.Create(order, Guid.NewGuid(), address);
        shipment.Status = status;
        return shipment;
    }

    private Shipment CreateShipment(Guid orderId, ShipmentStatus status)
    {
        var order = CreateOrder(orderId);
        return CreateShipment(order, status);
    }

    private LineItem CreateProductLineItem(Guid orderId, string sku, string name, int quantity, decimal amount)
    {
        var lineItem = LineItemFactory.CreateCustomLineItem(
            orderId: orderId,
            name: name,
            sku: sku,
            amount: amount,
            cost: 0m,
            quantity: quantity,
            isTaxable: false,
            taxRate: 0m);
        lineItem.LineItemType = LineItemType.Product;
        lineItem.ProductId = Guid.NewGuid();
        return lineItem;
    }
}
