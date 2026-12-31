using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Some gateways keep one ID for a payment and add captures to it. Their events then report everything captured so far.
/// The recorded amount follows that total up, in whatever order the events arrive, and never down.
/// </summary>
[Collection("Integration Tests")]
public class CapturedTotalTests : IClassFixture<ServiceTestFixture>
{
    private const string Alias = "gateway";
    private const string TransactionId = "tx-1";

    private readonly ServiceTestFixture _fixture;
    private readonly GatewayWebhookHarness _harness;
    private readonly Mock<IPaymentProvider> _gateway = new();
    private int _events;

    public CapturedTotalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _harness = new GatewayWebhookHarness(fixture);
        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Alias,
            DisplayName = "Gateway",
            SupportsAuthAndCapture = true
        });
        _gateway.Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _harness.Use(_gateway.Object);
    }

    [Theory]
    [InlineData(true, new[] { 40, 100 })]
    [InlineData(true, new[] { 100, 40 })]
    [InlineData(true, new[] { 40, 40, 100, 100, 40 })]
    [InlineData(false, new[] { 40, 100 })]
    [InlineData(false, new[] { 100, 40, 100, 40 })]
    public async Task TwoCapturesInThePortal_CountOnce_InAnyOrder(bool wasAuthorized, int[] totals)
    {
        var invoice = await _harness.CreateInvoiceAsync();
        if (wasAuthorized)
        {
            await _harness.RecordAsync(invoice, Alias, TransactionId, PaymentCaptureStatus.Authorized);
        }

        foreach (var total in totals)
        {
            (await SendAsync(invoice, total)).ShouldBe(200);
        }

        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 100");
        var payment = (await _harness.LoadAsync(invoice)).Payments!.Single();
        payment.AmountInStoreCurrency.ShouldBe(100m);
        (await _harness.Payments.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
        // What the handlers were told adds up to what was taken
        (_harness.Published.Published.OfType<PaymentCapturedNotification>().Sum(n => n.CapturedAmount) +
            (wasAuthorized ? 0m : totals[0])).ShouldBe(100m);
    }

    /// <summary>The receipt shows the payments of the invoice that it gets, or none, and what is still due according to them.</summary>
    [Theory]
    [InlineData("capture by staff")]
    [InlineData("capture in the portal")]
    [InlineData("bank transfer")]
    [InlineData("several orders at once")]
    public async Task PaymentOfTheRestAfterAGiftCard_TheReceiptAsksForNothing(string way)
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, Merchello.Core.Constants.PaymentProviders.Aliases.GiftCard, "gift-1", amount: 60m);
        var payment = way.StartsWith("capture") ? await _harness.RecordAsync(invoice, Alias, TransactionId, PaymentCaptureStatus.Authorized, amount: 40m) : null;
        _gateway
            .Setup(p => p.CapturePaymentAsync(TransactionId, It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Successful(TransactionId, 40m));
        _harness.Published.Published.Clear();

        var isDone = way switch
        {
            "capture by staff" => (await _harness.Payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment!.Id, Amount = 40m })).Success,
            "capture in the portal" => await SendAsync(invoice, 40m) == 200,
            "bank transfer" => (await _harness.Payments.RecordManualPaymentAsync(
                new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 40m, PaymentMethod = "Bank Transfer" })).Success,
            _ => (await _harness.Payments.BatchMarkAsPaidAsync(
                new BatchMarkAsPaidParameters { InvoiceIds = [invoice.Id], PaymentMethod = "Bank Transfer" })).Success
        };

        isDone.ShouldBeTrue();
        var told = _harness.Published.Published
            .Select(n => n is PaymentCapturedNotification captured ? captured.Payment : (n as PaymentCreatedNotification)?.Payment)
            .OfType<Payment>().ShouldHaveSingleItem().Invoice.ShouldNotBeNull();
        var shown = ShownPayments.For(told, _harness.Payments, "GBP", amount => amount.ToString(CultureInfo.InvariantCulture));
        (shown.HasRows ? shown.AmountDue : 0m).ShouldBe(0m);
    }

    [Fact]
    public async Task SeveralEventsAtOnce_KeepTheHighestTotal()
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, Alias, TransactionId, PaymentCaptureStatus.Authorized);

        await Task.WhenAll(new[] { 40m, 100m, 70m, 100m, 40m }.Select(total => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = Alias,
                TransactionId = TransactionId,
                Amount = total,
                CurrencyCode = invoice.CurrencyCode,
                IsCapturedTotal = true
            });
            result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        })));

        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 100");
    }

    [Theory]
    [InlineData(new[] { 40, 70 })]
    [InlineData(new[] { 70, 40 })]
    public async Task CaptureInThePortal_BesideOneByStaff_IsAdded(int[] totals)
    {
        var invoice = await _harness.CreateInvoiceAsync();
        var payment = await _harness.RecordAsync(invoice, Alias, TransactionId, PaymentCaptureStatus.Authorized);
        _gateway
            .Setup(p => p.CapturePaymentAsync(TransactionId, 40m, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Successful(TransactionId, 40m));
        var staff = await _harness.Payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = 40m });
        staff.Success.ShouldBeTrue(staff.Messages.FirstOrDefault()?.Message);
        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 40");

        foreach (var total in totals)
        {
            await SendAsync(invoice, total);
        }

        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 70");
    }

    [Fact]
    public async Task EventDuringACaptureByStaff_IsNotOverwritten()
    {
        var invoice = await _harness.CreateInvoiceAsync();
        var payment = await _harness.RecordAsync(invoice, Alias, TransactionId, PaymentCaptureStatus.Authorized);
        _gateway
            .Setup(p => p.CapturePaymentAsync(TransactionId, 40m, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await SendAsync(invoice, 70m);
                return PaymentCaptureResult.Successful(TransactionId, 40m);
            });

        (await _harness.Payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = 40m })).Success.ShouldBeTrue();

        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 70");
    }

    [Theory]
    [InlineData("JPY", 1000, 400)]
    [InlineData("KRW", 1000, 999)]
    [InlineData("KWD", 1.234, 1.233)]
    public async Task CurrencyWithOtherDecimals_IsExact(string currency, decimal total, decimal first)
    {
        var invoice = await _harness.CreateInvoiceAsync(total, currency);

        await SendAsync(invoice, first);
        await SendAsync(invoice, total);
        await SendAsync(invoice, first);

        var payment = (await _harness.LoadAsync(invoice)).Payments!.ShouldHaveSingleItem();
        payment.Amount.ShouldBe(total);
        payment.CurrencyCode.ShouldBe(currency);
    }

    [Fact]
    public async Task RefundedPayment_KeepsItsRefund_WhenMoreIsCaptured()
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await SendAsync(invoice, 40m);
        await SendAsync(invoice, 10m, eventType: WebhookEventType.RefundCompleted, transactionId: "refund-1");

        await SendAsync(invoice, 100m);

        (await _harness.DescribeAsync(invoice)).ShouldBe("refund-1 PartialRefund -10, tx-1 Captured 100");
    }

    /// <summary>Without the total, a second amount for the same ID can only be the same event again.</summary>
    [Fact]
    public async Task AmountOfASingleCapture_ChangesNothing()
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await SendAsync(invoice, 40m, isTotal: false);

        await SendAsync(invoice, 60m, isTotal: false);

        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Captured 40");
    }

    /// <summary>
    /// Older versions voided captured payments after a late decline. The gateway's own total corrects that. An event that
    /// only repeats what was once true does not.
    /// </summary>
    [Theory]
    [InlineData(true, "tx-1 Captured 100", 1)]
    [InlineData(false, "tx-1 Voided 100", 0)]
    public async Task VoidedPayment_CountsAgain_OnlyWhenTheGatewayConfirmsIt(bool isTotal, string expected, int notes)
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await SendAsync(invoice, 100m);
        await SendAsync(invoice, 100m, eventType: WebhookEventType.PaymentFailed);
        (await _harness.DescribeAsync(invoice)).ShouldBe("tx-1 Voided 100");

        await SendAsync(invoice, 100m, isTotal);
        await SendAsync(invoice, 100m, isTotal);

        (await _harness.DescribeAsync(invoice)).ShouldBe(expected);
        (await _harness.LoadAsync(invoice)).Notes.Count(n => n.Description!.Contains("counts as paid again")).ShouldBe(notes);
    }

    private Task<int> SendAsync(
        Invoice invoice,
        decimal amount,
        bool isTotal = true,
        WebhookEventType eventType = WebhookEventType.PaymentCompleted,
        string transactionId = TransactionId)
    {
        _gateway
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"evt-{++_events}",
                TransactionId = transactionId,
                OriginalTransactionId = transactionId == TransactionId ? null : TransactionId,
                InvoiceId = invoice.Id,
                Amount = amount,
                CurrencyCode = invoice.CurrencyCode,
                IsCapturedTotal = isTotal && eventType == WebhookEventType.PaymentCompleted
            });
        return _harness.PostAsync(Alias, "{}");
    }
}
