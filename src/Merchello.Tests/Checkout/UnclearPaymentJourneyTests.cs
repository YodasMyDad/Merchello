using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Checkout;

/// <summary>What the shopper and staff see when nobody knows what became of a payment, end to end.</summary>
[Collection("Integration Tests")]
public class UnclearPaymentJourneyTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    /// <summary>
    /// The answer of the gateway got lost, and then it could not say that the payment is for this order. The money is taken,
    /// so the shopper must not be able to pay again without a warning.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostAnswer_TheShopperCannotPayTwice(bool isTransient)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        _shopper.GatewayAnswers(isTransient
            ? PaymentResult.TransientFailure("Failed to complete Amazon Pay checkout session.")
            : PaymentResult.Failed("The Amazon Pay session belongs to another order.", "invoice_mismatch"));

        var back = await _shopper.ReturnAsync(session.InvoiceId!.Value, session.SessionId!);
        var hold = await _shopper.Holds.GetPaymentHoldAsync();
        var second = await _shopper.OpenPaymentFormAsync();
        var stored = await _shopper.LoadAsync(session.InvoiceId.Value);
        output.WriteLine($"shopper: '{back.Message}' held={hold.IsHeld} second form={second.Success}; notes: {string.Join(" | ", stored.Notes.Select(n => n.Description))}");

        hold.IsHeld.ShouldBeTrue($"money was taken, shopper was told '{back.Message}'");
        second.Success.ShouldBeFalse("a second payment page opened without a warning");
    }

    /// <summary>The gateway took the money, but for another amount or currency.</summary>
    [Theory]
    [InlineData("amount_mismatch", 80, "USD")]
    [InlineData("amount_mismatch", 120, "USD")]
    [InlineData("currency_mismatch", 100, "EUR")]
    public async Task Mismatch_ShopperStaffAndRecord(string code, int paid, string currency)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        _shopper.GatewayAnswers(PaymentMismatch.Create(true, "Payment amount does not match.", code, session.SessionId));

        var back = await _shopper.ReturnAsync(invoiceId, session.SessionId!);
        var hold = await _shopper.Holds.GetPaymentHoldAsync();
        output.WriteLine($"shopper: '{back.Message}' / hold '{hold.Message}' another={hold.CanPayAnotherWay}");
        hold.IsHeld.ShouldBeTrue();
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
        var held = await _shopper.LoadAsync(invoiceId);
        output.WriteLine("staff: " + string.Join(" | ", held.Notes.Select(n => n.Description)));
        held.Notes.Any(n => !n.VisibleToCustomer && n.Description!.Contains(session.SessionId!)).ShouldBeTrue("staff need the reference");

        var recorded = await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceId, ProviderAlias = "stripe", TransactionId = session.SessionId!, Amount = paid, CurrencyCode = currency
        });
        var after = await _shopper.LoadAsync(invoiceId);
        var holdAfter = await _shopper.Holds.GetPaymentHoldAsync();
        output.WriteLine($"webhook: ok={recorded.Success} '{string.Join(";", recorded.Messages.Select(m => m.Message))}' payments={string.Join(",", after.Payments!.Select(p => $"{p.Amount} {p.CurrencyCode}"))} held={holdAfter.IsHeld} '{holdAfter.Message}'");
        output.WriteLine("staff: " + string.Join(" | ", after.Notes.Select(n => n.Description)));
        after.Payments!.ShouldNotContain(p => p.CurrencyCode != currency, "the money must not be booked in another currency");
        if (currency != "USD") holdAfter.IsHeld.ShouldBeTrue("the payment is not recorded, so it must stay unknown");
        else after.Payments!.ShouldHaveSingleItem().Amount.ShouldBe(paid);
    }

    /// <summary>The gateway took a payment that names no order. Staff need its ID to find it.</summary>
    [Fact]
    public async Task PaymentWithoutReference_IsHeld_AndStaffSeeItsId()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        _shopper.GatewayAnswers(PaymentMismatch.CreateWithoutReference(isKnownUnpaid: false, "charge_77"));

        await _shopper.ReturnAsync(session.InvoiceId!.Value, session.SessionId!);

        (await _shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
        var stored = await _shopper.LoadAsync(session.InvoiceId.Value);
        stored.Payments.ShouldBeEmpty();
        stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("charge_77"));
    }

    /// <summary>Nobody ever says what became of the payment.</summary>
    [Fact]
    public async Task NeverResolved_ShopperCanPayAnotherWay_AndStaffCanClearIt()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var invoiceId = session.InvoiceId!.Value;
        _shopper.GatewayAnswers(PaymentResult.TransientFailure("timeout"));
        await _shopper.ReturnAsync(invoiceId, session.SessionId!);
        foreach (var minutes in new[] { 1, 14, 16 })
        {
            await using (var db = fixture.CreateDbContext())
            {
                var i = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
                i.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddMinutes(-minutes).ToString("O");
                await db.SaveChangesAsync();
            }

            var hold = await _shopper.Holds.GetPaymentHoldAsync();
            output.WriteLine($"{minutes} min: held={hold.IsHeld} another={hold.CanPayAnotherWay} '{hold.Message}'");
            hold.IsHeld.ShouldBeTrue();
            hold.CanPayAnotherWay.ShouldBe(minutes >= 15);
        }

        var manual = await _shopper.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoiceId, Amount = 100m, PaymentMethod = "Card", Reference = session.SessionId
        });
        manual.Success.ShouldBeTrue();
        // The hold itself stays (the payment is still unknown), but the invoice is paid, so nobody can charge it again
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
        (await _shopper.LoadAsync(invoiceId)).Payments!.ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    /// <summary>Staff cancel the invoice while the payment is unknown.</summary>
    [Fact]
    public async Task NeverResolved_StaffCancel_TheShopperCanPayAfterTheWait()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        _shopper.GatewayAnswers(PaymentResult.TransientFailure("timeout"));
        await _shopper.ReturnAsync(session.InvoiceId!.Value, session.SessionId!);
        (await _shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();

        var cancelled = await _shopper.Invoices.CancelInvoiceAsync(new Merchello.Core.Accounting.Services.Parameters.CancelInvoiceParameters
        {
            InvoiceId = session.InvoiceId.Value, Reason = "No payment at the gateway"
        });
        cancelled.Success.ShouldBeTrue(cancelled.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
        // Cancelling proves nothing about the payment, so the wait goes on. After it the shopper is not stuck.
        (await _shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();
        await using (var db = fixture.CreateDbContext())
        {
            var i = await db.Invoices.SingleAsync(x => x.Id == session.InvoiceId.Value);
            i.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddMinutes(-16).ToString("O");
            await db.SaveChangesAsync();
        }

        (await _shopper.Holds.GetPaymentHoldAsync()).CanPayAnotherWay.ShouldBeTrue();
        (await _shopper.Holds.ReleasePaymentHoldAsync()).IsHeld.ShouldBeFalse();
        var again = await _shopper.OpenPaymentFormAsync();
        output.WriteLine($"after cancel and 16 minutes: again={again.Success} '{again.ErrorMessage}'");
        again.Success.ShouldBeTrue(again.ErrorMessage);
        again.InvoiceId.ShouldNotBe(session.InvoiceId);
    }
}
