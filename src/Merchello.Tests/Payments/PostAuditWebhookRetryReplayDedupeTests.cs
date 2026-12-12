using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Post-audit SF-2 end to end: a delivery retried days after the event (outage, deploy, or the controller's own
/// "500 so the gateway retries" path) must be recorded, and replaying the same event must not record it twice.
/// Replay protection is the event-id dedupe (processed marker + <see cref="Payment.WebhookEventId"/> /
/// transaction lookup), which is also covered by
/// <c>AuditBatchB13PaymentCoreWebhooksRefundsLinksTests.S05_06_WebhookSecurityService_DeduplicatesSequentialReplaysAfterMarkAsProcessed</c>.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditWebhookRetryReplayDedupeTests : IClassFixture<ServiceTestFixture>
{
    private const string WorldPaySecret = "wp_post_audit_replay_secret";

    private readonly ServiceTestFixture _fixture;

    public PostAuditWebhookRetryReplayDedupeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SF2_WorldPay_ThreeDayOldRetriedDelivery_IsRecordedOnce_AndItsReplayIsDeduplicated()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 49.99m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var provider = new WorldPayPaymentProvider(
            NullLogger<WorldPayPaymentProvider>.Instance,
            _fixture.GetService<ICurrencyService>());
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "svc",
            ["clientKey"] = "cli",
            ["merchantEntity"] = "entity",
            ["webhookSecret"] = WorldPaySecret
        }, isTestMode: true));

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("worldpay", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider,
                new PaymentProviderSetting { ProviderAlias = "worldpay", IsEnabled = true }));

        var paymentService = _fixture.GetService<IPaymentService>();
        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentService,
            _fixture.GetService<IInvoiceService>(),
            new WebhookSecurityService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IRateLimiter>(),
                NullLogger<WebhookSecurityService>.Instance),
            NullLogger<PaymentWebhookController>.Instance);

        // The settlement happened three days ago; Worldpay keeps retrying the identical event for up to a week.
        var payload = JsonSerializer.Serialize(new
        {
            eventId = $"evt_wp_retry_{Guid.NewGuid():N}",
            eventTimestamp = DateTimeOffset.UtcNow.AddDays(-3).ToString("O"),
            eventDetails = new
            {
                classification = "information",
                type = "sentForSettlement",
                transactionReference = invoice.Id.ToString(),
                paymentId = "pay_wp_retry_1",
                amount = new { value = 4999, currencyCode = "GBP", exponent = 2 }
            }
        });
        var signature =
            $"1/SHA256/{Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WorldPaySecret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()}";

        var retriedDelivery = await PostWebhookAsync(controller, payload, signature);
        var retriedObject = retriedDelivery.ShouldBeAssignableTo<ObjectResult>();
        retriedObject.ShouldNotBeNull();
        (retriedObject.StatusCode ?? StatusCodes.Status200OK).ShouldBe(
            StatusCodes.Status200OK,
            $"a validly signed three-day-old retried delivery must be processed, but the controller answered: {retriedObject.Value}");

        var paymentsAfterRetry = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        paymentsAfterRetry.Count.ShouldBe(1);
        paymentsAfterRetry[0].TransactionId.ShouldBe("pay_wp_retry_1");
        paymentsAfterRetry[0].Amount.ShouldBe(49.99m);
        paymentsAfterRetry[0].PaymentSuccess.ShouldBeTrue();

        // Replaying the identical signed event is acknowledged but has no second payment effect.
        var replay = await PostWebhookAsync(controller, payload, signature);
        var replayObject = replay.ShouldBeAssignableTo<ObjectResult>();
        replayObject.ShouldNotBeNull();
        (replayObject.StatusCode ?? StatusCodes.Status200OK).ShouldBe(StatusCodes.Status200OK);

        (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).Count().ShouldBe(1);
    }

    private static async Task<IActionResult> PostWebhookAsync(
        PaymentWebhookController controller,
        string payload,
        string signature)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Headers["Event-Signature"] = signature;
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return await controller.HandleWebhook("worldpay", CancellationToken.None);
    }
}
