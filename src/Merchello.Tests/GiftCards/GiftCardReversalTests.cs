using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Money taken from a gift card for a payment that failed always goes back to the card once, or staff read what to do.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardReversalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GiftCardReversalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IGiftCardService GiftCards => _fixture.GetService<IGiftCardService>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompensateSplitTender_SuspendedCard_BalanceRestored(bool hasShopperLeft)
    {
        var (invoice, card, entry) = await RedeemAsync();
        (await GiftCards.SuspendGiftCardAsync(card.Id, "Staff check", "Alex")).Success.ShouldBeTrue();

        await CompensateAsync(invoice, entry, hasShopperLeft);
        await CompensateAsync(invoice, entry, hasShopperLeft);

        var saved = await GetCardAsync(card.Id);
        saved.CurrentBalance.ShouldBe(50m);
        saved.Status.ShouldBe(GiftCardStatus.Suspended);
    }

    [Fact]
    public async Task CompensateSplitTender_CancelledCard_TellsStaffOnce()
    {
        var (invoice, card, entry) = await RedeemAsync();
        (await GiftCards.CancelGiftCardAsync(card.Id, "Staff check", "Alex")).Success.ShouldBeTrue();

        await CompensateAsync(invoice, entry);
        await CompensateAsync(invoice, entry);

        (await GetCardAsync(card.Id)).CurrentBalance.ShouldBe(0m);
        var note = (await GetNotesAsync(invoice)).Where(n => n.Description!.Contains("could not go back to gift card")).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain("30.00 GBP");
        note.Description!.ShouldContain("Issue a new gift card");
        note.Description!.ShouldNotContain(card.Code);
    }

    [Theory]
    [InlineData(true)] // The server stopped after the payment was voided.
    [InlineData(false)] // The server stopped before the payment was recorded.
    public async Task LostReversal_IsRecoveredOnce(bool hasVoidedPayment)
    {
        var (invoice, card, entry) = await RedeemAsync(recordPayment: hasVoidedPayment);
        if (hasVoidedPayment)
        {
            (await _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters
            {
                PaymentId = entry.PaymentId!.Value,
                Reason = "Declined",
                IsManualVoid = true,
                AllowCapturedGiftCardReversal = true
            })).Success.ShouldBeTrue();
        }

        (await GiftCards.RecoverLostReversalsAsync()).ShouldBe(0, "The checkout may still be busy.");
        await AgeRedemptionsAsync();

        (await GiftCards.RecoverLostReversalsAsync()).ShouldBe(1);
        (await GiftCards.RecoverLostReversalsAsync()).ShouldBe(0);

        // The checkout that comes back late does not give the money a second time.
        await CompensateAsync(invoice, entry);
        (await GetCardAsync(card.Id)).CurrentBalance.ShouldBe(50m);
    }

    [Fact]
    public async Task RedemptionThatPaidForSomething_IsNeverPutBack()
    {
        var (_, card, _) = await RedeemAsync();
        await AgeRedemptionsAsync();

        (await GiftCards.RecoverLostReversalsAsync()).ShouldBe(0);

        (await GetCardAsync(card.Id)).CurrentBalance.ShouldBe(20m);
    }

    /// <summary>
    /// 30.00 of a card with 50.00 for an invoice of 100.00, as the checkout does it.
    /// </summary>
    private async Task<(Invoice Invoice, GiftCard Card, CheckoutGiftCardHelper.RedeemedGiftCardEntry Entry)> RedeemAsync(bool recordPayment = true)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var card = (await GiftCards.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 50m, CurrencyCode = "GBP" })).ResultObject!;
        var reference = $"gc-redeem-{invoice.Id:N}-{card.Id:N}-abc";
        var redemption = await GiftCards.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Amount = 30m,
            CurrencyCode = "GBP",
            InvoiceId = invoice.Id,
            TransactionReference = reference
        });
        redemption.Success.ShouldBeTrue(redemption.ErrorMessage);
        Guid? paymentId = null;
        if (recordPayment)
        {
            var payment = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = Merchello.Core.Constants.PaymentProviders.Aliases.GiftCard,
                TransactionId = $"gc:{card.Id:N}:{redemption.Transaction!.Id:N}",
                IdempotencyKey = reference,
                Amount = 30m,
                CurrencyCode = "GBP",
                CaptureStatus = PaymentCaptureStatus.Captured
            });
            payment.Success.ShouldBeTrue();
            paymentId = payment.ResultObject!.Id;
        }

        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, card, new CheckoutGiftCardHelper.RedeemedGiftCardEntry(card.Id, 30m, paymentId, reference));
    }

    private async Task CompensateAsync(Invoice invoice, CheckoutGiftCardHelper.RedeemedGiftCardEntry entry, bool hasShopperLeft = false)
    {
        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
            GiftCards, _fixture.GetService<IPaymentService>(), NullLogger.Instance, invoice.Id, [entry], new CancellationToken(hasShopperLeft));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AgeRedemptionsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var hourAgo = DateTime.UtcNow.AddHours(-1);
        await db.GiftCardTransactions.ExecuteUpdateAsync(s => s.SetProperty(t => t.DateCreated, hourAgo));
    }

    private async Task<GiftCard> GetCardAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.GiftCards.AsNoTracking().SingleAsync(g => g.Id == id);
    }

    private async Task<List<InvoiceNote>> GetNotesAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes;
    }
}
