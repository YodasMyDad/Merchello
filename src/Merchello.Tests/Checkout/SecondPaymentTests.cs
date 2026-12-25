using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A hosted payment page can stay open while the shopper pays the same order in another tab. The gateway takes both
/// payments, so both are recorded and staff are told once.
/// </summary>
[Collection("Integration Tests")]
public class SecondPaymentTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string NoteText = "may have paid twice";

    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Theory]
    [InlineData("stripe", PaymentCaptureStatus.Captured)]
    [InlineData("klarna", PaymentCaptureStatus.Captured)]
    [InlineData("klarna", PaymentCaptureStatus.Authorized)]
    public async Task ASecondPayment_IsRecordedAndStaffAreToldOnce(string secondProvider, PaymentCaptureStatus status)
    {
        var invoice = await PayAsync("stripe", "pi_1");

        await RecordAsync(invoice, secondProvider, "second_1", invoice.Total, status);
        await RecordAsync(invoice, secondProvider, "second_1", invoice.Total, status);

        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments!.Count(p => p.PaymentSuccess).ShouldBe(2);
        var note = stored.Notes.Where(n => n.Description!.Contains(NoteText)).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain("second_1");
    }

    [Theory]
    [InlineData("USD", 50, 50)]
    [InlineData("USD", 50, 50.01)] // Gateways round halves up
    [InlineData("JPY", 50, 51)]
    public async Task PartsOfOnePayment_AreNotASecondPayment(string currency, decimal first, decimal second)
    {
        await _shopper.StartCheckoutAsync(currency);
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await RecordAsync(invoice, "stripe", "pi_1", first);

        await RecordAsync(invoice, "stripe", "pi_2", second);

        (await _shopper.LoadAsync(invoice.Id)).Notes.ShouldNotContain(n => n.Description!.Contains(NoteText));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChargeForAnItemAddedAfterPayment_IsNotASecondPayment(bool isRecordedByItsKey)
    {
        var invoice = await PayAsync("stripe", "pi_1");
        await using (var db = fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            PaymentAttempts.Save(tracked, new PaymentAttempt
            {
                Key = "pp:offer",
                ProviderAlias = "stripe",
                GatewayInvoiceId = invoice.Id,
                State = PaymentAttemptState.Pending,
                SentUtc = DateTime.UtcNow,
                TransactionId = "pi_offer",
                IsServerKey = true
            });
            db.Entry(tracked).Property(i => i.ExtendedData).IsModified = true;
            await db.SaveChangesAsync();
        }

        await RecordAsync(invoice, "stripe", "pi_offer", 10m, key: isRecordedByItsKey ? "pp:offer" : null);

        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments!.Count(p => p.PaymentSuccess).ShouldBe(2);
        stored.Notes.ShouldNotContain(n => n.Description!.Contains(NoteText));
    }

    [Theory]
    [InlineData("stripe")]
    [InlineData("klarna")]
    public async Task ReturningFromTheOtherPage_RecordsThatPaymentToo(string firstProvider)
    {
        var invoice = await PayAsync(firstProvider, "first_1");
        _shopper.GatewayAnswers(PaymentResult.Completed("pi_2", invoice.Total));

        var returned = await _shopper.ReturnAsync(invoice.Id, "pi_2");
        await _shopper.ReturnAsync(invoice.Id, "pi_2");

        returned.Success.ShouldBeTrue(returned.Message);
        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments!.Where(p => p.PaymentSuccess).Select(p => p.TransactionId).ShouldBe(["first_1", "pi_2"], ignoreOrder: true);
        stored.Notes.Count(n => n.Description!.Contains(NoteText)).ShouldBe(1);
        VerifyGatewayAsked(Times.Once());
    }

    [Fact]
    public async Task ReturningFromThePaymentThatPaidTheOrder_ChangesNothing()
    {
        var invoice = await PayAsync("stripe", "pi_1");

        var returned = await _shopper.ReturnAsync(invoice.Id, "pi_1");

        returned.Success.ShouldBeTrue(returned.Message);
        var stored = await _shopper.LoadAsync(invoice.Id);
        stored.Payments!.ShouldHaveSingleItem();
        stored.Notes.ShouldNotContain(n => n.Description!.Contains(NoteText));
        VerifyGatewayAsked(Times.Never());
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("unclear")]
    [InlineData("pending")]
    [InlineData("throws")]
    public async Task ReturningFromAPageThatTookNoMoney_KeepsThePaidOrder(string answer)
    {
        var invoice = await PayAsync("stripe", "pi_1");
        if (answer == "throws")
        {
            _shopper.Gateway
                .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("offline"));
        }
        else
        {
            _shopper.GatewayAnswers(answer switch
            {
                "declined" => PaymentResult.Failed("declined", "card_declined"),
                "unclear" => PaymentResult.TransientFailure("timeout"),
                _ => PaymentResult.Pending("pi_2", invoice.Total)
            });
        }

        var returned = await _shopper.ReturnAsync(invoice.Id, "pi_2");

        returned.Success.ShouldBeTrue(returned.Message);
        (await _shopper.LoadAsync(invoice.Id)).Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe("pi_1");
    }

    private void VerifyGatewayAsked(Times times) => _shopper.Gateway.Verify(
        p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()),
        times);

    private async Task<Invoice> PayAsync(string providerAlias, string transactionId)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await RecordAsync(invoice, providerAlias, transactionId, invoice.Total);
        return invoice;
    }

    private async Task RecordAsync(
        Invoice invoice,
        string providerAlias,
        string transactionId,
        decimal amount,
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured,
        string? key = null)
    {
        var result = await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = providerAlias,
            TransactionId = transactionId,
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = status,
            IdempotencyKey = key
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
    }
}
