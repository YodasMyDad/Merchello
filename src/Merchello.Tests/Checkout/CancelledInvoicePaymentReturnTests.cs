using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The shopper paid, but checkout had already cancelled that invoice. Whichever of the page, the return and the webhook
/// comes first, the money is recorded once and the shopper is never asked to pay again.
/// </summary>
[Collection("Integration Tests")]
public class CancelledInvoicePaymentReturnTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaidReturnForACancelledInvoice_IsRecordedOnceAndHeldForStaff(bool isWebhookFirst)
    {
        var invoice = await PayThenChangeTheAddressAsync();
        _shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));
        if (isWebhookFirst)
        {
            await RecordFromWebhookAsync(invoice);
        }

        var returned = await _shopper.ReturnAsync(invoice.Id, "pi_1");
        await RecordFromWebhookAsync(invoice);

        returned.Success.ShouldBeTrue(returned.Message);
        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments!.Count(p => p.PaymentSuccess).ShouldBe(1);
        stored.IsCancelled.ShouldBeFalse();
        stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
    }

    [Fact]
    public async Task APaymentConfirmedInTheBrowserForACancelledInvoice_GoesToTheReturnPageInsteadOfFailing()
    {
        var invoice = await PayThenChangeTheAddressAsync();
        _shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));

        var submitted = await _shopper.SubmitConfirmedPaymentAsync(invoice.Id, "pi_1");

        submitted.Success.ShouldBeTrue(submitted.ErrorMessage);
        submitted.RedirectUrl.ShouldNotBeNull().ShouldContain($"return?invoiceId={invoice.Id}");
        (await _shopper.ReturnAsync(invoice.Id, "pi_1")).Success.ShouldBeTrue();
        (await _shopper.LoadAsync(invoice.Id)).Payments!.Count(p => p.PaymentSuccess).ShouldBe(1);
    }

    [Fact]
    public async Task APaymentConfirmedInTheBrowserAfterTheBasketChanged_IsStillRecorded()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.ChangeQuantityAsync(2);
        _shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));

        var submitted = await _shopper.SubmitConfirmedPaymentAsync(invoice.Id, "pi_1");

        submitted.Success.ShouldBeTrue(submitted.ErrorMessage);
        var payment = (await _shopper.LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem();
        payment.Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task AReturnForAnOrderStaffCancelled_SaysTheMoneyIsSafe_AndKeepsItCancelled()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        (await _shopper.Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Fraud", AuthorName = "Staff" }))
            .Success.ShouldBeTrue();
        _shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));

        var returned = await _shopper.ReturnAsync(invoice.Id, "pi_1");

        returned.Success.ShouldBeTrue();
        returned.PaymentId.ShouldBeNull();
        returned.Message.ShouldNotBeNull().ShouldContain("don't need to pay again");
        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBeTrue();
        stored.Payments!.ShouldHaveSingleItem().Amount.ShouldBe(invoice.Total);

        // The basket stays blocked until staff deal with the money
        var retry = await _shopper.OpenPaymentFormAsync();
        retry.Success.ShouldBeFalse();
        retry.ErrorMessage.ShouldNotBeNull().ShouldContain("already received a payment");
    }

    [Fact]
    public async Task AReturnForACancelledInvoice_ReportsWhatTheGatewaySays()
    {
        var invoice = await PayThenChangeTheAddressAsync();

        _shopper.GatewayAnswers(PaymentResult.TransientFailure("Timed out"));
        var unknown = await _shopper.ReturnAsync(invoice.Id, "pi_1");
        unknown.Success.ShouldBeTrue();
        unknown.PaymentId.ShouldBeNull();

        _shopper.GatewayAnswers(PaymentResult.Failed("Declined"));
        (await _shopper.ReturnAsync(invoice.Id, "pi_1")).Success.ShouldBeFalse();

        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments.ShouldBeEmpty();
        stored.IsCancelled.ShouldBeTrue();
    }

    private async Task<Invoice> PayThenChangeTheAddressAsync()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await _shopper.SaveAddressAsync(postcode: "SW1A 2AA");
        (await _shopper.LoadAsync(invoice.Id)).IsCancelled.ShouldBeTrue();
        return invoice;
    }

    private async Task RecordFromWebhookAsync(Invoice invoice) =>
        (await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_1",
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            AllowRecordOnExpiredInvoice = true
        })).Success.ShouldBeTrue();
}
