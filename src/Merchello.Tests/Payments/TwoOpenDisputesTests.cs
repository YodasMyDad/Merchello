using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.GiftCards;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// The bank can open a second dispute of a payment while the first one is open. Each of them holds the orders and has an
/// outcome of its own, and the payment stays disputed until both are over.
/// </summary>
[Collection("Integration Tests")]
public class TwoOpenDisputesTests : PurchasedGiftCardTestBase, IClassFixture<ServiceTestFixture>
{
    private readonly RecordingNotificationPublisher _published;
    private readonly PaymentService _payments;

    public TwoOpenDisputesTests(ServiceTestFixture fixture) : base(fixture)
    {
        _published = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _published);
    }

    [Fact]
    public async Task SecondDispute_IsAnnounced_AndHoldsTheOrderAgain_Once()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 0, jacketPrice: 80m);
        await PayAsync(invoice);
        await DisputeAsync(invoice, "dp_1", null, "fraudulent");
        await HoldForLastDisputeAsync();
        (await GetOrdersAsync(invoice)).Single().Status.ShouldBe(OrderStatus.OnHold);
        await ReleaseAsync(invoice);

        await DisputeAsync(invoice, "dp_2", null, "duplicate");
        await HoldForLastDisputeAsync();
        (await GetOrdersAsync(invoice)).Single().Status.ShouldBe(OrderStatus.OnHold);

        await DisputeAsync(invoice, "dp_2", null, "duplicate");
        await DisputeAsync(invoice, "dp_1", null, "fraudulent");
        _published.Published.OfType<PaymentDisputeOpenedNotification>().Select(n => n.DisputeId).ShouldBe(["dp_1", "dp_2"]);
        await ShouldBeDisputedAsync(invoice);
    }

    [Theory]
    [InlineData("won", "won", 0)]
    [InlineData("lost", "won", 30)]
    [InlineData("won", "lost", 20)]
    [InlineData("lost", "lost", 50)]
    public async Task PaymentStaysDisputed_UntilBothAreOver(string first, string second, decimal chargedBack)
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "dp_1", null, amount: 30m);
        await DisputeAsync(invoice, "dp_2", null, "duplicate", amount: 20m);

        await DisputeAsync(invoice, "dp_1", first, "fraudulent", amount: 30m);
        await DisputeAsync(invoice, "dp_1", first, "fraudulent", amount: 30m);

        (await ShouldBeDisputedAsync(invoice)).DisputeReason.ShouldBe("duplicate");
        await DisputeAsync(invoice, "dp_2", second, amount: 20m);

        var payment = await GetPaymentAsync(invoice);
        (payment.IsDisputed, payment.DisputeStatus).ShouldBe((false, second));
        (await _payments.GetInvoicePaymentStatusDetailsAsync(invoice.Id)).ShouldNotBeNull().TotalChargedBack.ShouldBe(chargedBack);
        _published.Published.OfType<PaymentDisputeResolvedNotification>().Select(n => (n.DisputeId, n.Outcome, n.PreviousStatus))
            .ShouldBe([("dp_1", first, "open"), ("dp_2", second, "open")]);
    }

    [Fact]
    public async Task FirstDisputeWonAfterItWasLost_LeavesTheSecondOneOpen()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "dp_1", null, amount: 30m);
        await DisputeAsync(invoice, "dp_1", "lost", amount: 30m);
        await DisputeAsync(invoice, "dp_2", null, amount: 20m);

        await DisputeAsync(invoice, "dp_1", "won", amount: 30m);

        await ShouldBeDisputedAsync(invoice);
        (await _payments.GetInvoicePaymentStatusDetailsAsync(invoice.Id)).ShouldNotBeNull().TotalChargedBack.ShouldBe(0m);
        var last = _published.Published.OfType<PaymentDisputeResolvedNotification>().Last();
        (last.Outcome, last.PreviousStatus).ShouldBe(("won", "lost"));
    }

    /// <summary>Some disputes are only reported when the money is gone, also while another one is open.</summary>
    [Fact]
    public async Task LostDisputeThatNobodySawOpen_LeavesTheOtherOneOpen()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "dp_1", null, amount: 30m);

        await DisputeAsync(invoice, "dp_2", "lost", amount: 20m);
        await DisputeAsync(invoice, "dp_2", null, amount: 20m);

        await ShouldBeDisputedAsync(invoice);
        _published.Published.OfType<PaymentDisputeOpenedNotification>().Select(n => n.DisputeId).ShouldBe(["dp_1", "dp_2"]);
        await DisputeAsync(invoice, "dp_1", "won", amount: 30m);
        (await GetPaymentAsync(invoice)).IsDisputed.ShouldBeFalse();
    }

    [Fact]
    public async Task StaffSettleThemOneAfterTheOther()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "dp_1", null, amount: 30m);
        await DisputeAsync(invoice, "dp_2", null, "duplicate", amount: 20m);

        await SettleAsync(invoice, "lost", 20m);
        (await ShouldBeDisputedAsync(invoice)).DisputeReason.ShouldBe("duplicate");
        await SettleAsync(invoice, "won");

        var payment = await GetPaymentAsync(invoice);
        (payment.IsDisputed, payment.DisputeStatus).ShouldBe((false, "won"));
        _published.Published.OfType<PaymentDisputeResolvedNotification>().Select(n => (n.DisputeId, n.Outcome))
            .ShouldBe([("dp_2", "lost"), ("dp_1", "won")]);
        var notes = await GetNotesAsync(invoice);
        notes.Count(n => n.Contains("Another dispute of this payment is still open.")).ShouldBe(1);
        notes.ShouldContain(n => n.StartsWith("Dispute dp_2") && n.Contains("still open"));
    }

    /// <summary>
    /// WorldPay names no dispute, and sends more than one message before it is over. Its next dispute is a new one all the same.
    /// </summary>
    [Fact]
    public async Task UnnamedDispute_IsOneAtATime()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "cmd_1", null, amount: 30m, isUnnamed: true);
        await DisputeAsync(invoice, "cmd_2", null, amount: 30m, isUnnamed: true);
        _published.Published.OfType<PaymentDisputeOpenedNotification>().ShouldHaveSingleItem();

        await DisputeAsync(invoice, "cmd_3", "lost", amount: 30m, isUnnamed: true);
        (await GetPaymentAsync(invoice)).IsDisputed.ShouldBeFalse();

        await DisputeAsync(invoice, "cmd_4", null, amount: 20m, isUnnamed: true);
        await ShouldBeDisputedAsync(invoice);
        await SettleAsync(invoice, "won");
        (await GetPaymentAsync(invoice)).IsDisputed.ShouldBeFalse();
    }

    /// <summary>Mollie can report the payment as charged back before it says under which ID.</summary>
    [Fact]
    public async Task DisputeUnderTheReferenceOfThePayment_IsTheOneThatGetsAName()
    {
        var invoice = await CreatePaidInvoiceAsync();
        var reference = (await GetPaymentAsync(invoice)).TransactionId!;
        await DisputeAsync(invoice, reference, null, amount: 30m);

        await DisputeAsync(invoice, "chb_1", "lost", amount: 30m);

        (await GetPaymentAsync(invoice)).IsDisputed.ShouldBeFalse();
        _published.Published.OfType<PaymentDisputeOpenedNotification>().ShouldHaveSingleItem();
    }

    /// <summary>Earlier versions did not write down which dispute was open.</summary>
    [Fact]
    public async Task OpenDisputeWithoutItsId_GetsItFromARepeat()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await using (var db = Fixture.CreateDbContext())
        {
            var saved = await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id);
            saved.IsDisputed = true;
            saved.DisputeStatus = "open";
            await db.SaveChangesAsync();
        }

        await DisputeAsync(invoice, "dp_1", null);
        _published.Published.OfType<PaymentDisputeOpenedNotification>().ShouldBeEmpty();
        await DisputeAsync(invoice, "dp_2", null);
        _published.Published.OfType<PaymentDisputeOpenedNotification>().ShouldHaveSingleItem().DisputeId.ShouldBe("dp_2");

        await DisputeAsync(invoice, "dp_2", "won");
        await ShouldBeDisputedAsync(invoice);
        await DisputeAsync(invoice, "dp_1", "won");
        (await GetPaymentAsync(invoice)).IsDisputed.ShouldBeFalse();
    }

    [Theory]
    [InlineData("won", "won", GiftCardStatus.Active)]
    [InlineData("lost", "won", GiftCardStatus.Active)]
    [InlineData("won", "lost", GiftCardStatus.Active)]
    [InlineData("lost", "lost", GiftCardStatus.Suspended)]
    public async Task BoughtCard_StaysSuspendedUntilBothAreOver(string first, string second, GiftCardStatus expected)
    {
        // The card costs 50 and the jacket 30, so one lost dispute of 30 leaves the money for the card
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice);
        await DisputeAsync(invoice, "dp_1", null, amount: 30m);
        await DisputeAsync(invoice, "dp_2", null, amount: 30m);
        (await GetNotesAsync(invoice)).Count(n => n.Contains("was suspended pending payment dispute resolution")).ShouldBe(1);

        await DisputeAsync(invoice, "dp_1", first, amount: 30m);
        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Suspended);

        await DisputeAsync(invoice, "dp_2", second, amount: 30m);
        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(expected);
    }

    private async Task<Invoice> CreatePaidInvoiceAsync()
    {
        var builder = Fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 80m);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        await PayAsync(invoice);
        return invoice;
    }

    private async Task DisputeAsync(Invoice invoice, string disputeId, string? outcome, string? reason = null, decimal? amount = null, bool isUnnamed = false)
    {
        (await _payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = disputeId,
            IsUnnamedDispute = isUnnamed,
            OriginalTransactionId = (await GetPaymentAsync(invoice)).TransactionId,
            InvoiceId = invoice.Id,
            IsResolved = outcome != null,
            Outcome = outcome,
            Amount = amount,
            CurrencyCode = "GBP",
            Reason = reason
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task HoldForLastDisputeAsync()
    {
        await new PaymentDisputeOrderHoldHandler(Fixture.GetService<IInvoiceService>(), NullLogger<PaymentDisputeOrderHoldHandler>.Instance)
            .HandleAsync(_published.Published.OfType<PaymentDisputeOpenedNotification>().Last(), default);
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SettleAsync(Invoice invoice, string outcome, decimal? amount = null)
    {
        (await _payments.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = (await GetPaymentAsync(invoice)).Id,
            Outcome = outcome,
            Amount = amount,
            Reason = "Decided by the bank",
            ResolvedBy = "Alex"
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Payment> ShouldBeDisputedAsync(Invoice invoice)
    {
        var payment = await GetPaymentAsync(invoice);
        (payment.IsDisputed, payment.DisputeStatus).ShouldBe((true, "open"));
        return payment;
    }

    private async Task<Payment> GetPaymentAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment);
    }
}
