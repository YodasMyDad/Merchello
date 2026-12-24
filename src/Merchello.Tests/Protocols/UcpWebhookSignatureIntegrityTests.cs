using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Webhooks.Models;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

public class UcpWebhookSignatureIntegrityTests
{
    [Fact]
    public async Task ModifiedPayload_IsResignedWithRfc9421AndContentDigest_AndMatchesSentBytes()
    {
        var invoiceService = new Mock<IInvoiceService>();
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
        var orderMapper = new UcpOrderMapper(currencyService);
        var httpMessageSigner = new Mock<IUcpHttpMessageSigner>();
        var signingKeyStore = new Mock<ISigningKeyStore>();
        var notificationPublisher = new Mock<IMerchelloNotificationPublisher>();
        var httpClientFactory = new Mock<IHttpClientFactory>();
        var logger = new Mock<ILogger<UcpOrderWebhookHandler>>();
        var httpHandler = new MockHttpMessageHandler();
        httpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient(httpHandler));

        var invoiceId = Guid.NewGuid();
        var order = new Order
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            Status = OrderStatus.Processing,
            LineItems = []
        };

        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-UCP-001",
            CurrencyCode = "USD",
            SubTotal = 10m,
            Tax = 1m,
            Total = 11m,
            Source = new InvoiceSource
            {
                Type = Constants.InvoiceSources.Ucp,
                SessionId = "sess-1",
                Metadata = new Dictionary<string, object>
                {
                    [Constants.UcpMetadataKeys.WebhookUrl] = "https://agent.example.com/webhook"
                }
            },
            Orders = [order],
            Payments = []
        };

        invoiceService.Setup(x => x.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        const string modifiedPayload = "{\"modified\":true}";
        var modifiedBytes = Encoding.UTF8.GetBytes(modifiedPayload);

        notificationPublisher
            .Setup(x => x.PublishCancelableAsync(It.IsAny<ProtocolWebhookSendingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolWebhookSendingNotification, CancellationToken>((notification, _) =>
            {
                notification.ModifiedPayload = modifiedPayload;
            })
            .ReturnsAsync(false);
        notificationPublisher
            .Setup(x => x.PublishAsync(It.IsAny<ProtocolWebhookSentNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        signingKeyStore
            .Setup(x => x.GetCurrentKeyIdAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("kid-1");

        byte[]? signedBytes = null;
        httpMessageSigner
            .Setup(x => x.SignRequestAsync(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<byte[]>(),
                "kid-1",
                It.IsAny<CancellationToken>()))
            .Callback<HttpRequestMessage, byte[], string, CancellationToken>((req, bodyBytes, _, _) =>
            {
                signedBytes = bodyBytes;
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.SignatureInput, "sig1=(\"@method\" \"@authority\" \"@path\" \"content-digest\");keyid=\"kid-1\";alg=\"ecdsa-p256-sha256\"");
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.Signature, "sig1=:MODIFIED_SIG:");
                req.Headers.TryAddWithoutValidation(ProtocolHeaders.ContentDigest, "sha-256=:DIGEST:");
            })
            .ReturnsAsync(new UcpSignedHttpHeaders
            {
                KeyId = "kid-1",
                SignatureInput = "sig1=(\"@method\" \"@authority\" \"@path\" \"content-digest\");keyid=\"kid-1\";alg=\"ecdsa-p256-sha256\"",
                Signature = "sig1=:MODIFIED_SIG:",
                ContentDigest = "sha-256=:DIGEST:"
            });

        using var host = new InMemoryMerchelloTestHost();
        var settings = Options.Create(new ProtocolSettings
        {
            PublicBaseUrl = "https://shop.example.com",
            Ucp = new UcpSettings
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                WebhookTimeoutSeconds = 30,
                Capabilities = new UcpCapabilitySettings { Order = true }
            }
        });
        var handler = new UcpOrderWebhookHandler(
            invoiceService.Object,
            orderMapper,
            new UcpWebhookDeliveryService(
                host.ScopeProvider,
                httpMessageSigner.Object,
                signingKeyStore.Object,
                httpClientFactory.Object,
                notificationPublisher.Object,
                settings,
                Options.Create(new MerchelloSettings()),
                Options.Create(new WebhookSettings()),
                NullLogger<UcpWebhookDeliveryService>.Instance),
            notificationPublisher.Object,
            settings,
            logger.Object,
            Options.Create(new MerchelloSettings()));

        await handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.Shipped), CancellationToken.None);

        httpHandler.ReceivedRequests.Count.ShouldBe(1);
        httpHandler.CapturedRequestBodies.Count.ShouldBe(1);
        httpHandler.CapturedRequestBodies[0].ShouldBe(modifiedPayload);
        signedBytes.ShouldBe(modifiedBytes);

        var sentReq = httpHandler.ReceivedRequests[0];
        sentReq.Headers.Contains(ProtocolHeaders.Signature).ShouldBeTrue();
        sentReq.Headers.Contains(ProtocolHeaders.SignatureInput).ShouldBeTrue();
        sentReq.Headers.Contains(ProtocolHeaders.ContentDigest).ShouldBeTrue();
        sentReq.Headers.Contains(ProtocolHeaders.WebhookId).ShouldBeTrue();
        sentReq.Headers.Contains(ProtocolHeaders.WebhookTimestamp).ShouldBeTrue();
        sentReq.Headers.Contains(ProtocolHeaders.UcpAgent).ShouldBeTrue();
    }
}
