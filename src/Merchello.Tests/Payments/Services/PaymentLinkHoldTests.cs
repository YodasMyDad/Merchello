using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Payments.Services.PaymentLinkTestDriver;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A payment link must not charge a customer whose earlier payment may still come through.
/// </summary>
[Collection("Integration Tests")]
public class PaymentLinkHoldTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly PaymentLinkTestDriver _driver;

    public PaymentLinkHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        _driver = new PaymentLinkTestDriver(fixture);
    }

    [Fact]
    public async Task AfterAnUnclearPayment_NoLinkIsMade_AndStaffSeeWhy()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));

        var result = await _driver.CreateLinkAsync(invoice);

        result.Success.ShouldBeFalse();
        Text(result).ShouldContain(Alias);
        _driver.Live.ShouldBeEmpty();
        var hold = await ReadHoldAsync(invoice);
        hold.Reason.ShouldBe(PaymentLinkHoldReason.InProgress);
        hold.InvoiceNumber.ShouldBe(invoice.InvoiceNumber);
        hold.CanAllowAnotherPayment.ShouldBeFalse();
        (await AllowAsync(invoice, hold.HoldId)).Success.ShouldBeFalse("it is too early");
    }

    [Fact]
    public async Task AnotherInvoiceOfTheSameBasket_CountsToo()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));
        var second = await _driver.CreateInvoiceAsync(basketId: invoice.BasketId);

        (await _driver.CreateLinkAsync(second)).Success.ShouldBeFalse();
    }

    /// <summary>Nothing is on its way for a purchase order: the customer pays later, for example with a link.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOrderOnAPurchaseOrder_CanBePaidWithALink(bool isPartlyPaid)
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PlacePurchaseOrderAsync(invoice);
        if (isPartlyPaid)
        {
            Ok(await _driver.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 40m, PaymentMethod = "Bank" }));
        }

        var link = await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id);
        (link?.PaymentHold).ShouldBeNull();
        Ok(await _driver.CreateLinkAsync(invoice)).Amount.ShouldBe(isPartlyPaid ? 60m : 100m);
        _driver.Live.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnUnclearCardPaymentForAPurchaseOrder_StillStopsALink()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PlacePurchaseOrderAsync(invoice);
        await _driver.LetTimePassAsync(invoice, TimeSpan.FromMinutes(20));
        (await ((ICheckoutInvoiceService)_fixture.GetService<IInvoiceService>()).ReleaseInvoicePaymentHoldAsync(invoice.Id)).ShouldBeNull();
        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));

        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
        (await ReadHoldAsync(invoice)).ProviderAlias.ShouldBe(Alias);
    }

    [Fact]
    public async Task AfterADecline_ALinkCanBeMade()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, PaymentResult.Failed("Card declined.", "card_declined"));

        Ok(await _driver.CreateLinkAsync(invoice));
    }

    [Fact]
    public async Task StaffAllowAnotherPayment_IsNotedWithTheirName()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));
        await _driver.LetTimePassAsync(invoice, TimeSpan.FromMinutes(20));
        var hold = await ReadHoldAsync(invoice);
        hold.Reason.ShouldBe(PaymentLinkHoldReason.Unconfirmed);
        hold.CanAllowAnotherPayment.ShouldBeTrue();

        Ok(await AllowAsync(invoice, hold.HoldId));

        Ok(await _driver.CreateLinkAsync(invoice));
        var note = (await _driver.ReadAsync(invoice)).Notes.Single(n => n.Author == "Alex");
        note.Description.ShouldNotBeNull().ShouldContain("Alex allowed another payment");
        note.Description.ShouldNotContain("customer chose");

        // The first payment arrives after all, and the customer pays the link too
        Ok(await _driver.RecordAsync(invoice, 100m, transactionId: "first", webhookEventId: "evt_1"));
        Ok(await _driver.RecordAsync(invoice, 100m, transactionId: "second", webhookEventId: "evt_2"));
        (await _driver.ReadAsync(invoice)).Payments!.Sum(p => p.Amount).ShouldBe(200m);
    }

    [Fact]
    public async Task ThePaymentsHaveChangedSinceTheScreenWasOpened_NothingIsAllowed()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));
        await _driver.LetTimePassAsync(invoice, TimeSpan.FromMinutes(20));
        var shown = await ReadHoldAsync(invoice);
        await _driver.LetTimePassAsync(invoice, TimeSpan.FromMinutes(16));

        var result = await AllowAsync(invoice, shown.HoldId);

        result.Success.ShouldBeFalse();
        Text(result).ShouldContain("have changed");
        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnclearPayment_ClosesTheLinkTheCustomerAlreadyHas()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));

        await _driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer."));

        _driver.Live.ShouldBeEmpty();
        (await _driver.ReadAsync(invoice)).Notes.ShouldContain(n => n.Description!.Contains("payment link was closed"));
    }

    [Fact]
    public async Task APaymentStartsWhileTheLinkIsMade_TheLinkIsClosedAgain()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        _driver.OnLinkCreated = () => _driver.LetTimePassAsync(invoice, TimeSpan.Zero).GetAwaiter().GetResult();

        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();

        _driver.Live.ShouldBeEmpty();
    }

    /// <summary>The gateway took money that could not be matched, and staff gave it back there. The customer must still be able to pay.</summary>
    [Fact]
    public async Task AfterStaffGaveUnmatchedMoneyBack_ALinkCanBeMade()
    {
        var (invoice, payment) = await _driver.RecordUnmatchedMoneyAsync();
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 100m, Reason = "Given back at the gateway" }));

        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().CanBePaidAgain.ShouldBeTrue();
        var link = Ok(await _driver.CreateLinkAsync(invoice));

        link.Amount.ShouldBe(100m);
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().HasActiveLink.ShouldBeTrue();

        Ok(await _driver.RecordAsync(invoice, 100m, transactionId: "tx_link"));
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().IsPaid.ShouldBeTrue();
        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task APartOfTheUnmatchedMoneyIsBack_OnlyThatPartIsOwedAgain()
    {
        var (invoice, payment) = await _driver.RecordUnmatchedMoneyAsync();

        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 60m, Reason = "A part" }));

        Ok(await _driver.CreateLinkAsync(invoice)).Amount.ShouldBe(60m);
    }

    [Fact]
    public async Task AnOrdinaryRefund_StillEndsTheOrder()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        var payment = Ok(await _driver.RecordAsync(invoice, 100m));
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 100m, Reason = "Returned" }));

        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().CanBePaidAgain.ShouldBeFalse();
    }

    private async Task<PaymentLinkHold> ReadHoldAsync(Core.Accounting.Models.Invoice invoice) =>
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().PaymentHold.ShouldNotBeNull();

    private Task<Core.Shared.Models.CrudResult<bool>> AllowAsync(Core.Accounting.Models.Invoice invoice, string holdId) =>
        _driver.Confirmations.AllowAnotherPaymentAsync(new AllowAnotherPaymentParameters { InvoiceId = invoice.Id, HoldId = holdId, StaffName = "Alex" });
}
