using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The "a payment is still being confirmed" state: a final failure always ends it, whichever of the shopper and the
/// webhook arrives first, and a shopper is never stuck behind it.
/// </summary>
[Collection("Integration Tests")]
public class InFlightPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportedFailure_LetsTheShopperPayAnotherWay_WhicheverArrivesFirst(bool isWebhookFirst)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        if (isWebhookFirst)
        {
            await FailAsync(invoice.Id);
        }

        var returned = await ReturnFromMollieAsync(invoice.Id);
        returned.Success.ShouldBe(!isWebhookFirst);
        if (!isWebhookFirst)
        {
            await FailAsync(invoice.Id);
        }

        var retry = await _shopper.OpenPaymentFormAsync();
        retry.Success.ShouldBeTrue(retry.ErrorMessage);
    }

    [Fact]
    public async Task AFailureOfAnEarlierSession_DoesNotEndTheNewerPayment()
    {
        await _shopper.StartCheckoutAsync();
        var first = await _shopper.OpenPaymentFormAsync();
        var second = await _shopper.OpenPaymentFormAsync();
        var invoiceId = second.InvoiceId!.Value;
        first.InvoiceId.ShouldBe(invoiceId);

        // The gateway reports the replaced session late, just before the shopper returns from the newer one
        await FailAsync(invoiceId, "stripe", first.SessionId!);
        (await Checkout.ResolveReturnedPaymentAsync(invoiceId, "stripe")).ShouldBeTrue();
        await FailAsync(invoiceId, "stripe", first.SessionId!, eventId: "again");

        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
        await FailAsync(invoiceId, "stripe", second.SessionId!);
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ANewAttemptAfterAFailure_IsProtectedAgain()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        await FailAsync(invoiceId, "stripe", session.SessionId!);

        // Checked right before the shopper pays with the same form again
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();

        (await Checkout.ResolveReturnedPaymentAsync(invoiceId, "stripe")).ShouldBeTrue();
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChargeThatTimesOut_IsProtected_UnlessItsFailureArrivedMeanwhile(bool failsMeanwhile)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        if (!failsMeanwhile)
        {
            // An older failure says nothing about the charge below
            await FailAsync(invoiceId, "stripe", session.SessionId!);
        }

        _shopper.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (failsMeanwhile)
                {
                    await FailAsync(invoiceId, "stripe", session.SessionId!);
                }

                return PaymentResult.TransientFailure("timeout");
            });

        await _shopper.SubmitConfirmedPaymentAsync(invoiceId, "tok_1");

        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBe(failsMeanwhile);
    }

    [Fact]
    public async Task AbandoningAPayment_ForgetsAllOfIt_SoTheNextFailureStillCounts()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "truelayer", "tl_1");
        await Checkout.AbandonPaymentAsync(invoice.Id);
        (await _shopper.LoadAsync(invoice.Id)).ExtendedData.Keys.ShouldNotContain(key => key.StartsWith("PendingPayment"));

        await _shopper.Payments.MarkInvoicePaymentUnconfirmedAsync(invoice.Id, "mollie");
        await FailAsync(invoice.Id);

        var retry = await _shopper.OpenPaymentFormAsync();
        retry.Success.ShouldBeTrue(retry.ErrorMessage);
    }

    [Fact]
    public async Task ANewMark_ReplacesTheReferenceOfAnEarlierPayment()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "truelayer", "tl_1");
        await _shopper.Invoices.UpdateExtendedDataPropertyAsync(invoice.Id, Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc, null);
        await _shopper.Payments.MarkInvoicePaymentUnconfirmedAsync(invoice.Id, "mollie");
        await FailAsync(invoice.Id);

        var retry = await _shopper.OpenPaymentFormAsync();
        retry.Success.ShouldBeTrue(retry.ErrorMessage);
    }

    [Theory]
    [InlineData(14, false)]
    [InlineData(16, true)]
    public async Task ABlockedShopper_MayPayAnotherWay_OnceThePaymentTookTooLong(int minutes, bool isAllowed)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        await _shopper.Invoices.UpdateExtendedDataPropertyAsync(
            invoice.Id,
            Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc,
            DateTime.UtcNow.AddMinutes(-minutes).ToString("O"));

        var hold = await CheckService.GetPaymentHoldAsync();
        hold.IsHeld.ShouldBeTrue();
        hold.CanPayAnotherWay.ShouldBe(isAllowed);
        hold.Message.ShouldNotBeNull().ShouldContain("pay another way");
        CheckoutPaymentTestDriver.ShouldBeTranslatable(hold.Message, hold.MessageKey);

        (await CheckService.ReleasePaymentHoldAsync()).IsHeld.ShouldBe(!isAllowed);
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBe(isAllowed);
        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBeFalse();
        stored.Notes.Any(n => !n.VisibleToCustomer && n.Description!.Contains("chose to pay another way")).ShouldBe(isAllowed);
    }

    [Fact]
    public async Task HearingThatTheSamePaymentIsStillPending_DoesNotRestartTheWait()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        _shopper.GatewayAnswers(PaymentResult.Pending(session.SessionId!, 100m));
        await _shopper.ReturnAsync(invoiceId, session.SessionId!);
        await SetWaitedAsync(invoiceId, TimeSpan.FromMinutes(16));

        await _shopper.ReturnAsync(invoiceId, session.SessionId!);
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoiceId, "stripe", null);
        (await CheckService.GetPaymentHoldAsync()).CanPayAnotherWay.ShouldBeTrue();

        // Another payment has its own 15 minutes
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoiceId, "stripe", "pi_other");
        (await CheckService.GetPaymentHoldAsync()).CanPayAnotherWay.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureLearnedOnTheReturnPage_EndsTheWait_OnlyForThatPayment(bool isSamePayment)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoiceId, "stripe", isSamePayment ? session.SessionId : "pi_newer");
        _shopper.GatewayAnswers(PaymentResult.Failed("declined", "requires_payment_method"));

        (await _shopper.ReturnAsync(invoiceId, session.SessionId!)).Success.ShouldBeFalse();

        (await CheckService.GetPaymentHoldAsync()).IsHeld.ShouldBe(!isSamePayment);
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBe(isSamePayment);
    }

    /// <summary>
    /// POST /{invoiceId}/pay: the invoice may have no basket, or an older one, so the shopper's basket does not lead to it.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnInvoicePaidByItsOwnId_CanBePaidAnotherWay_AfterFifteenMinutes(bool hasOtherBasket, bool isNamed)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await SetBasketAsync(invoice.Id, hasOtherBasket ? Guid.NewGuid() : null);
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        Guid? invoiceId = isNamed ? invoice.Id : null;

        (await CheckService.ReleasePaymentHoldAsync(invoiceId)).IsHeld.ShouldBeTrue();
        (await PayInvoiceAsync(invoice.Id)).StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        await SetWaitedAsync(invoice.Id, TimeSpan.FromMinutes(16));
        (await CheckService.GetPaymentHoldAsync(invoiceId)).CanPayAnotherWay.ShouldBeTrue();
        (await CheckService.ReleasePaymentHoldAsync(invoiceId)).IsHeld.ShouldBeFalse();
        (await PayInvoiceAsync(invoice.Id)).StatusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task SomebodyElsesInvoice_CannotBeSeenOrReleased()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await SetBasketAsync(invoice.Id, null);
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        await SetWaitedAsync(invoice.Id, TimeSpan.FromHours(1));
        await _shopper.Sessions.SetInvoiceIdAsync(_shopper.BasketId, Guid.NewGuid());

        (await CheckService.GetPaymentHoldAsync(invoice.Id)).IsHeld.ShouldBeFalse();
        await CheckService.ReleasePaymentHoldAsync(invoice.Id);

        (await _shopper.LoadAsync(invoice.Id)).ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
    }

    [Fact]
    public async Task MoneyThatArrivesAfterTheShopperPaidAnotherWay_IsRecordedToo()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        await _shopper.Invoices.UpdateExtendedDataPropertyAsync(
            invoice.Id,
            Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc,
            DateTime.UtcNow.AddHours(-1).ToString("O"));
        await CheckService.ReleasePaymentHoldAsync();

        await RecordAsync(invoice, "pi_second");
        await RecordAsync(invoice, "pi_bank");

        (await _shopper.LoadAsync(invoice.Id)).Payments!.Count(p => p.PaymentSuccess).ShouldBe(2);
    }

    /// <summary>
    /// POST /{invoiceId}/pay and a server-side charge name the invoice themselves, so they need the same check.
    /// </summary>
    [Fact]
    public async Task PayingAnInvoiceDirectly_IsRefusedWhileAnotherPaymentIsInFlight()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        _shopper.Gateway.Invocations.Clear();

        var direct = await PayInvoiceAsync(invoice.Id);
        direct.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        direct.Payload.ShouldBeOfType<string>().ShouldContain("still being processed");

        var charge = await _shopper.SubmitConfirmedPaymentAsync(invoice.Id, "tok_1");
        charge.Success.ShouldBeFalse();
        charge.ErrorMessage.ShouldNotBeNull().ShouldContain("still being processed");
        _shopper.Gateway.Verify(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _shopper.Gateway.Verify(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private Task<CheckoutApiResult> PayInvoiceAsync(Guid invoiceId) =>
        _shopper.Orchestration.CreatePaymentSessionAsync(invoiceId, new InitiatePaymentDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel"
        });

    private Task SetWaitedAsync(Guid invoiceId, TimeSpan waited) =>
        _shopper.Invoices.UpdateExtendedDataPropertyAsync(
            invoiceId,
            Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc,
            (DateTime.UtcNow - waited).ToString("O"));

    private async Task SetBasketAsync(Guid invoiceId, Guid? basketId)
    {
        await using var db = fixture.CreateDbContext();
        await db.Invoices.Where(i => i.Id == invoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.BasketId, basketId));
    }

    private ICheckoutInvoiceService Checkout => (ICheckoutInvoiceService)_shopper.Invoices;

    private ICheckoutPaymentSessionCheckService CheckService => (ICheckoutPaymentSessionCheckService)_shopper.Orchestration;

    private Task<PaymentReturnResultDto> ReturnFromMollieAsync(Guid invoiceId)
    {
        fixture.MockHttpContext.HttpContext!.Request.QueryString = new QueryString($"?invoiceId={invoiceId}&provider=mollie");
        return _shopper.Orchestration.HandleReturnAsync(new PaymentReturnQueryDto { InvoiceId = invoiceId, Provider = "mollie" });
    }

    private async Task FailAsync(Guid invoiceId, string provider = "mollie", string transactionId = "tr_1", string? eventId = null) =>
        (await _shopper.Payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            InvoiceId = invoiceId,
            ProviderAlias = provider,
            TransactionId = transactionId,
            WebhookEventId = $"{transactionId}:{eventId ?? "failed"}",
            Reason = "failed"
        })).Success.ShouldBeTrue();

    private async Task RecordAsync(Invoice invoice, string transactionId)
    {
        var result = await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = invoice.Total
        });
        result.Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }
}
