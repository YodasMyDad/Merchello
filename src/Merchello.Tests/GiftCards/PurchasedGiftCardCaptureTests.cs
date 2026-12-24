using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Gift cards bought with a payment that is authorised first: they are issued for money that was captured, not for money
/// that may have been.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardCaptureTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    private readonly SlowCaptureGateway _gateway = new() { IsSlow = false };

    [Fact]
    public async Task TheCardsAreIssued_WhenTheMoneyIsCaptured()
    {
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        Ok(await CaptureAsync(payment));

        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task APartCapture_IssuesNoCardUntilTheOrderIsPaid()
    {
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2);

        Ok(await CaptureAsync(payment, 50m));
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        await PayAsync(invoice, 50m);
        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
    }

    /// <summary>The answer is lost. The gateway did take the money, and staff find that out with the next click.</summary>
    [Fact]
    public async Task AnUnclearCapture_IssuesTheCardsOnceItIsFound()
    {
        _gateway.IsSlow = true;
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2);
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        _gateway.CompleteTheFirst();
        Ok(await CaptureAsync(payment));

        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
        _gateway.Taken.ShouldBe(100m);
    }

    [Fact]
    public async Task AVoidOnceNothingWasTaken_IssuesNoCard()
    {
        var gateway = new ReplayingCaptureGateway();
        CaptureTestDriver.Use(Fixture, gateway);
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2, useProvider: false);
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        await using (var db = Fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            CaptureAttempts.Save(tracked, CaptureAttempts.FindOpen(tracked, payment)! with { SentUtc = DateTime.UtcNow.AddMinutes(-15) });
            await db.SaveChangesAsync();
        }

        Ok(await Fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id }));

        gateway.IsVoided.ShouldBeTrue();
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOrderWithAnAuthorisedOrUnclearPayment_IsDeletedOnlyWithoutLosingMoney(bool isUnclear)
    {
        _gateway.IsSlow = isUnclear;
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2);
        if (isUnclear)
        {
            (await CaptureAsync(payment)).Success.ShouldBeFalse();
        }

        (await DeleteAsync(invoice)).ShouldBe(0);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AfterTheCaptureIsRefunded_TheCardsAreTakenBack()
    {
        var (invoice, payment) = await AuthorizeAsync(giftCards: 2);
        Ok(await CaptureAsync(payment));
        (await DeleteAsync(invoice)).ShouldBe(0, "the store has the money, and the cards can be spent");
        (await GetUsableCardsAsync(invoice)).ShouldBe(2);

        await RefundAsync(invoice, 100m);

        (await GetUsableCardsAsync(invoice)).ShouldBe(0);
        (await DeleteAsync(invoice)).ShouldBe(1);
        (await GetUsableCardsAsync(invoice)).ShouldBe(0);
    }

    private async Task<int> DeleteAsync(Invoice invoice) =>
        (await ((IInvoiceDeletionService)Fixture.GetService<IInvoiceService>()).DeleteInvoicesAsync([invoice.Id])).DeletedCount;

    private async Task<int> GetUsableCardsAsync(Invoice invoice) =>
        (await GetCardsAsync(invoice)).Count(c => c.Status == GiftCardStatus.Active && c.CurrentBalance > 0m);

    private async Task<(Invoice, Payment)> AuthorizeAsync(int giftCards, bool useProvider = true)
    {
        if (useProvider)
        {
            CaptureTestDriver.Use(Fixture, _gateway);
        }

        var invoice = await SeedAsync(OrderStatus.Pending, giftCards);
        var payment = Ok(await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "slow",
            TransactionId = "auth_1",
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = PaymentCaptureStatus.Authorized
        }));
        Fixture.DbContext.ChangeTracker.Clear();
        return (invoice, payment);
    }

    private async Task<CrudResult<Payment>> CaptureAsync(Payment payment, decimal? amount = null)
    {
        var result = await Fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = amount });
        Fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private static Payment Ok(CrudResult<Payment> result)
    {
        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        return result.ResultObject!;
    }
}
