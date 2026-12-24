using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Which payments make the next one wait: the ones that can still take money for this order, and no others.
/// </summary>
[Collection("Integration Tests")]
public class UnclearPaymentHoldTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;

    public UnclearPaymentHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
    }

    /// <summary>
    /// The shopper is back from the bank, and the gateway says that it does not know the payment, or that it belongs to
    /// another order. This order opened it there, so it exists. A reference from somewhere else may not make the order wait.
    /// </summary>
    [Theory]
    [InlineData("resource_missing", true)]
    [InlineData("payment_not_found", true)]
    [InlineData("payment_not_found", false)]
    [InlineData("invoice_mismatch", true)]
    [InlineData("invoice_mismatch", false)]
    public async Task GatewayDoesNotKnowThePayment_IsUnclearOnlyForItsOwnSession(string errorCode, bool isOwnSession)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        _shopper.GatewayAnswers(PaymentResult.Failed("No such payment.", errorCode));

        var answer = await _shopper.Payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            SessionId = isOwnSession ? session.SessionId : "pi_from_elsewhere",
            Amount = 100m,
            IsConfirmation = true
        });

        answer.Success.ShouldBeFalse();
        answer.ResultObject!.PaymentResult.ShouldNotBeNull().IsTransientFailure.ShouldBe(isOwnSession);
        PaymentAttempts.HasOpen(await LoadAsync(invoiceId)).ShouldBe(isOwnSession);
        _shopper.GatewayAnswers(PaymentResult.Completed("txn_2", 100m));
        (await PayByCardAsync(invoiceId)).Success.ShouldBe(!isOwnSession);
    }

    /// <summary>
    /// Staff recorded a deposit. The shopper pays the rest on the page of the gateway, and that is still being confirmed.
    /// </summary>
    [Fact]
    public async Task Deposit_AndAPaymentAtTheGatewayIsBeingConfirmed_TheNextOneWaits()
    {
        var invoice = await OpenInvoiceWithDepositAsync(40m);
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(invoice.Id, "stripe", "pi_bank");
        _shopper.GatewayAnswers(PaymentResult.Completed("txn_2", 60m));

        var second = await PayByCardAsync(invoice.Id);

        second.Success.ShouldBeFalse();
        (await LoadAsync(invoice.Id)).Payments!.Count.ShouldBe(1);
    }

    /// <summary>Control: a deposit alone makes nobody wait.</summary>
    [Fact]
    public async Task Deposit_TheRestIsPaidAtOnce()
    {
        var invoice = await OpenInvoiceWithDepositAsync(40m);
        _shopper.GatewayAnswers(PaymentResult.Completed("txn_2", 60m));

        var second = await PayByCardAsync(invoice.Id);

        second.Success.ShouldBeTrue(second.ErrorMessage);
        (await LoadAsync(invoice.Id)).Payments!.Sum(p => p.Amount).ShouldBe(100m);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(40, false, true)]
    [InlineData(100, false, false)] // Paid
    [InlineData(40, true, false)] // The marker is about capturing the payment that is recorded already
    public void PaymentInFlight_HoldsAnInvoiceThatCanStillBePaid(int paid, bool isCapturePending, bool isHeld)
    {
        var nowUtc = DateTime.UtcNow;
        var invoice = new Invoice { Id = Guid.NewGuid(), Total = 100m, Payments = [], ExtendedData = [] };
        if (paid > 0)
        {
            invoice.Payments.Add(new Payment
            {
                PaymentProviderAlias = "stripe",
                PaymentType = PaymentType.Payment,
                PaymentSuccess = true,
                Amount = paid
            });
        }

        if (isCapturePending)
        {
            invoice.ExtendedData[PaymentService.PendingCapturesExtendedDataKey] = "[]";
        }

        InFlightPayment.Mark(invoice, "stripe", "pi_1", nowUtc);

        (LatePaymentHandler.GetPaymentHold([invoice], nowUtc) != null).ShouldBe(isHeld);
    }

    private async Task<Invoice> OpenInvoiceWithDepositAsync(decimal deposit)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        var recorded = await _shopper.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = deposit,
            PaymentMethod = "Bank transfer"
        });
        recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _shopper.LoadAsync(invoiceId);
    }

    private async Task<ProcessPaymentResultDto> PayByCardAsync(Guid invoiceId)
    {
        var result = await _shopper.Orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            PaymentMethodToken = "tok_2",
            IdempotencyKey = $"pay_{Guid.NewGuid():N}"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }
}
