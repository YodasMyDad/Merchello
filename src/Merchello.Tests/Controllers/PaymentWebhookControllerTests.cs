using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

public class PaymentWebhookControllerTests
{
    private readonly Mock<IPaymentProviderManager> _providerManagerMock = new();
    private readonly Mock<IPaymentService> _paymentServiceMock = new();
    private readonly Mock<IInvoiceService> _invoiceServiceMock = new();
    private readonly Mock<IWebhookSecurityService> _securityServiceMock = new();

    private PaymentWebhookController CreateController(string payload, IDictionary<string, string>? headers = null)
    {
        var controller = new PaymentWebhookController(
            _providerManagerMock.Object,
            _paymentServiceMock.Object,
            _invoiceServiceMock.Object,
            _securityServiceMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes(payload);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        context.Request.Method = HttpMethods.Post;

        if (headers != null)
        {
            foreach (var kvp in headers)
            {
                context.Request.Headers[kvp.Key] = kvp.Value;
            }
        }

        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private RegisteredPaymentProvider SetupProvider(Mock<IPaymentProvider> providerMock, string alias = "stripe")
    {
        var setting = new PaymentProviderSetting { ProviderAlias = alias, IsEnabled = true };
        var registered = new RegisteredPaymentProvider(providerMock.Object, setting);
        _providerManagerMock
            .Setup(x => x.GetProviderAsync(alias, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
        return registered;
    }

    [Fact]
    public async Task HandleWebhook_WhenRateLimited_Returns429()
    {
        _securityServiceMock
            .Setup(x => x.IsRateLimited("stripe", "203.0.113.10"))
            .Returns(true);

        var controller = CreateController("""{"id":"evt_1"}""");

        var result = await controller.HandleWebhook("stripe");

        var statusResult = result.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task HandleWebhook_UnknownProvider_Returns404()
    {
        var controller = CreateController("""{"id":"evt_1"}""");

        var result = await controller.HandleWebhook("unknown");

        result.ShouldBeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task HandleWebhook_StripsSkipValidationHeaderBeforeCallingProvider()
    {
        IDictionary<string, string>? capturedHeaders = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IDictionary<string, string>, CancellationToken>((_, headers, _) => capturedHeaders = headers)
            .ReturnsAsync(false);

        SetupProvider(providerMock);

        var controller = CreateController("""{"id":"evt_1"}""", new Dictionary<string, string>
        {
            ["X-Merchello-Skip-Validation"] = "true",
            ["Stripe-Signature"] = "t=1,v1=bad"
        });

        var result = await controller.HandleWebhook("stripe");

        result.ShouldBeOfType<BadRequestObjectResult>();
        capturedHeaders.ShouldNotBeNull();
        capturedHeaders!.ContainsKey("X-Merchello-Skip-Validation").ShouldBeFalse();
        capturedHeaders.ContainsKey("Stripe-Signature").ShouldBeTrue();
    }

    [Fact]
    public async Task HandleWebhook_UnhandledProcessException_Returns500ForGatewayRetry()
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Upstream gateway API unreachable"));

        SetupProvider(providerMock);

        var controller = CreateController("""{"id":"evt_1"}""");

        var result = await controller.HandleWebhook("stripe");

        var statusResult = result.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task HandleWebhook_PaymentCompleted_RecordsPaymentAndPublishesDeferredNotifications()
    {
        var invoiceId = Guid.NewGuid();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_123",
                TransactionId = "pi_123",
                InvoiceId = invoiceId,
                Amount = 99.99m,
                CurrencyCode = "USD"
            });

        SetupProvider(providerMock);
        _securityServiceMock
            .Setup(x => x.TryMarkAsProcessingAsync("stripe", "evt_123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _paymentServiceMock
            .Setup(x => x.GetPaymentByTransactionIdAsync("pi_123", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);
        _paymentServiceMock
            .Setup(x => x.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment> { ResultObject = new Payment { InvoiceId = invoiceId, TransactionId = "pi_123" } });

        var controller = CreateController("""{"id":"evt_123"}""");

        var result = await controller.HandleWebhook("stripe");

        result.ShouldBeOfType<OkObjectResult>();
        _invoiceServiceMock.Verify(x => x.PublishDeferredInvoiceNotificationsAsync(invoiceId, It.IsAny<CancellationToken>()), Times.Once);
        _securityServiceMock.Verify(x => x.MarkAsProcessed("stripe", "evt_123"), Times.Once);
    }

    [Fact]
    public async Task HandleWebhook_RecordPaymentFailure_ClearsProcessingMarkerAndReturns500()
    {
        var invoiceId = Guid.NewGuid();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_fail",
                TransactionId = "pi_fail",
                InvoiceId = invoiceId,
                Amount = 50m,
                CurrencyCode = "USD"
            });

        SetupProvider(providerMock);
        _securityServiceMock
            .Setup(x => x.TryMarkAsProcessingAsync("stripe", "evt_fail", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _paymentServiceMock
            .Setup(x => x.GetPaymentByTransactionIdAsync("pi_fail", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);

        var failedCrud = new CrudResult<Payment>();
        failedCrud.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "DB busy" });
        _paymentServiceMock
            .Setup(x => x.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedCrud);

        var controller = CreateController("""{"id":"evt_fail"}""");

        var result = await controller.HandleWebhook("stripe");

        var statusResult = result.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        _securityServiceMock.Verify(x => x.ClearProcessingMarker("stripe", "evt_fail"), Times.Once);
        _securityServiceMock.Verify(x => x.MarkAsProcessed(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
