using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// The money for a bought gift card goes back, or something else changes what the card is worth, and the site stops before
/// the card was looked at. It is looked at later, once, with the same outcome as when nothing had stopped.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedGiftCardReviewTests : PurchasedGiftCardTestBase, IClassFixture<ServiceTestFixture>
{
    private readonly InterruptedSite _site;
    private readonly PaymentService _payments;

    public InterruptedGiftCardReviewTests(ServiceTestFixture fixture) : base(fixture)
    {
        _site = new InterruptedSite(fixture);
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _site, _site.ScopeProvider);
    }

    public enum Change
    {
        RefundByStaff, RefundReportedByGateway, FailedRefund, OpenedDispute, LostDispute, WonDispute, DeniedPayment,
        CancelledOrder, CancelledInvoice
    }

    [Theory]
    [InlineData(Change.RefundByStaff, GiftCardStatus.Cancelled)]
    [InlineData(Change.RefundReportedByGateway, GiftCardStatus.Cancelled)]
    [InlineData(Change.FailedRefund, GiftCardStatus.Cancelled)]
    [InlineData(Change.OpenedDispute, GiftCardStatus.Suspended)]
    [InlineData(Change.LostDispute, GiftCardStatus.Cancelled)]
    [InlineData(Change.WonDispute, GiftCardStatus.Active)]
    [InlineData(Change.DeniedPayment, GiftCardStatus.Suspended)]
    [InlineData(Change.CancelledOrder, GiftCardStatus.Cancelled)]
    [InlineData(Change.CancelledInvoice, GiftCardStatus.Active)] // Its money was not refunded, and staff read that
    public async Task TheSiteStopsBeforeTheCardIsLookedAt_TheJobDoesIt_Once(Change change, GiftCardStatus expected)
    {
        var undisturbed = await SeedAsync(change);
        await ChangeAsync(undisturbed, change, Fixture.GetService<IPaymentService>(), Fixture.GetService<IInvoiceService>());
        (await GetCardsAsync(undisturbed)).Single().Status.ShouldBe(expected);
        (await HasMarkAsync(undisturbed)).ShouldBeFalse("nothing was interrupted");

        var invoice = await SeedAsync(change);
        var before = (await GetCardsAsync(invoice)).Single();
        _site.StopsBefore = change switch
        {
            Change.RefundByStaff or Change.RefundReportedByGateway => typeof(PaymentRefundedNotification),
            Change.FailedRefund => typeof(PaymentRefundFailedNotification),
            Change.OpenedDispute => typeof(PaymentDisputeOpenedNotification),
            Change.LostDispute or Change.WonDispute => typeof(PaymentDisputeResolvedNotification),
            Change.DeniedPayment => typeof(PaymentVoidedNotification),
            _ => typeof(OrderStatusChangedNotification)
        };
        await ChangeAsync(invoice, change, _payments, _site.Invoices);
        _site.Start();
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(before.Status);

        await _site.RunJobAsync();
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(before.Status, "the site that made the change can still be busy with it");

        await RunJobLaterAsync();
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(expected);
        (await GetCardNotesAsync(invoice)).ShouldBe(await GetCardNotesAsync(undisturbed));
        (await HasMarkAsync(invoice)).ShouldBeFalse();
        _site.Warnings.ShouldHaveSingleItem();

        var done = await GetStateAsync(invoice);
        await RunJobLaterAsync();
        (await GetStateAsync(invoice)).ShouldBe(done);
        _site.Warnings.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheCardCannotBeChangedForAMoment_TheJobTakesItBack_Once()
    {
        var invoice = await SeedAsync(Change.RefundByStaff);
        _site.OnPublishing = async notification =>
        {
            if (notification is PaymentRefundedNotification refunded)
            {
                await ActivatorUtilities
                    .CreateInstance<GiftCardRefundClawbackHandler>(Fixture.ServiceProvider, CreateFailingGiftCards(throws: true))
                    .HandleAsync(refunded, CancellationToken.None);
            }
        };

        await ChangeAsync(invoice, Change.RefundByStaff, _payments, _site.Invoices);
        _site.OnPublishing = null;
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(GiftCardStatus.Active);

        await RunJobLaterAsync();
        await RunJobLaterAsync();

        var card = (await GetCardsAsync(invoice)).Single();
        (card.Status, card.CurrentBalance).ShouldBe((GiftCardStatus.Cancelled, 0m));
        (await GetCardNotesAsync(invoice)).ShouldHaveSingleItem().ShouldContain("was cancelled");
        (await HasMarkAsync(invoice)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCardCanNeverBeChanged_StaffAreToldAfterThreeTries(bool throws)
    {
        var invoice = await SeedAsync(Change.RefundByStaff);
        _site.StopsBefore = typeof(PaymentRefundedNotification);
        await ChangeAsync(invoice, Change.RefundByStaff, _payments, _site.Invoices);
        _site.Start();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await _site.LetTimePassAsync();
            await _site.RunJobAsync(giftCards: CreateFailingGiftCards(throws));
        }

        (await GetCardNotesAsync(invoice)).ShouldHaveSingleItem().ShouldContain("under Gift cards");
        (await HasMarkAsync(invoice)).ShouldBeFalse();
    }

    [Fact]
    public async Task RefundOfAnOldInvoice_TheJobFindsIt()
    {
        var invoice = await SeedAsync(Change.RefundByStaff);
        await Fixture.DbContext.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.DateUpdated, DateTime.UtcNow.AddDays(-45)));
        _site.StopsBefore = typeof(PaymentRefundedNotification);
        await ChangeAsync(invoice, Change.RefundByStaff, _payments, _site.Invoices);
        _site.Start();

        await RunJobLaterAsync();

        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(GiftCardStatus.Cancelled);
    }

    /// <summary>A refund of an ordinary order, and an unpaid order with a gift card that is cancelled, have no card to look at.</summary>
    [Fact]
    public async Task NoCardAndNoMoneyForOne_LeavesNoMark()
    {
        var jacket = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 0, jacketPrice: 50m);
        await Fixture.DbContext.LineItems.Where(l => l.LineItemType == LineItemType.GiftCard).ExecuteDeleteAsync();
        await PayAsync(jacket);
        _site.StopsBefore = typeof(PaymentRefundedNotification);
        await ChangeAsync(jacket, Change.RefundByStaff, _payments, _site.Invoices);
        _site.Start();
        (await HasMarkAsync(jacket)).ShouldBeFalse();

        var unpaid = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        _site.StopsBefore = typeof(OrderStatusChangedNotification);
        await ChangeAsync(unpaid, Change.CancelledInvoice, _payments, _site.Invoices);
        _site.Start();
        (await HasMarkAsync(unpaid)).ShouldBeFalse();
    }

    /// <summary>A paid order with one card of 50.00, as it is before the change.</summary>
    private async Task<Invoice> SeedAsync(Change change)
    {
        // The refund before it can have been for the jacket. Cancelling the order of the card says that it was for the card.
        var hasJacket = change == Change.CancelledOrder;
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: hasJacket ? 100m : 0m, jacketInOwnOrder: hasJacket);
        await PayAsync(invoice);
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(GiftCardStatus.Active);
        switch (change)
        {
            case Change.FailedRefund:
                await ChangeAsync(invoice, Change.RefundReportedByGateway, Fixture.GetService<IPaymentService>(), Fixture.GetService<IInvoiceService>());
                break;
            case Change.LostDispute or Change.WonDispute:
                await ChangeAsync(invoice, Change.OpenedDispute, Fixture.GetService<IPaymentService>(), Fixture.GetService<IInvoiceService>());
                break;
            case Change.CancelledOrder:
                await RefundAsync(invoice, 50m);
                break;
        }

        return invoice;
    }

    private async Task ChangeAsync(Invoice invoice, Change change, IPaymentService payments, IInvoiceService invoices)
    {
        await using var db = Fixture.CreateDbContext();
        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment);
        CrudResult<Payment?>? result = null;
        switch (change)
        {
            case Change.RefundByStaff:
                (await payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment!.Id, Amount = 50m, Reason = "Refund" }))
                    .Success.ShouldBeTrue();
                break;
            case Change.RefundReportedByGateway:
                result = await payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
                {
                    ProviderAlias = "stripe",
                    OriginalTransactionId = payment!.TransactionId!,
                    RefundTransactionId = $"re_{invoice.Id:N}",
                    Amount = 50m,
                    CurrencyCode = invoice.CurrencyCode
                });
                break;
            case Change.FailedRefund:
                result = await payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
                {
                    ProviderAlias = "stripe", RefundTransactionId = $"re_{invoice.Id:N}"
                });
                break;
            case Change.OpenedDispute or Change.LostDispute or Change.WonDispute:
                result = await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
                {
                    ProviderAlias = "stripe",
                    DisputeId = $"dp_{invoice.Id:N}",
                    OriginalTransactionId = payment!.TransactionId,
                    InvoiceId = invoice.Id,
                    IsResolved = change != Change.OpenedDispute,
                    Outcome = change switch { Change.LostDispute => "lost", Change.WonDispute => "won", _ => null }
                });
                break;
            case Change.DeniedPayment:
                result = await payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
                {
                    ProviderAlias = "stripe", TransactionId = payment!.TransactionId, InvoiceId = invoice.Id, Reason = "Capture denied"
                });
                break;
            case Change.CancelledOrder:
                var orderId = (await GetOrdersAsync(invoice)).Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard)).Id;
                (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = OrderStatus.Cancelled }))
                    .Success.ShouldBeTrue();
                break;
            case Change.CancelledInvoice:
                (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Customer asked" }))
                    .Success.ShouldBeTrue();
                break;
        }

        if (result is not null)
        {
            result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        }

        Fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>A gift card service that can read cards but not change them.</summary>
    private IGiftCardService CreateFailingGiftCards(bool throws)
    {
        var real = Fixture.GetService<IGiftCardService>();
        var failing = new Mock<IGiftCardService>();
        failing.Setup(g => g.MaskCode(It.IsAny<string>())).Returns<string>(real.MaskCode);
        var cancelling = failing.Setup(g => g.CancelGiftCardAsync(
            It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()));
        if (throws)
        {
            cancelling.ThrowsAsync(new InvalidOperationException("The database is not available."));
        }
        else
        {
            var refusal = new CrudResult<GiftCard>();
            refusal.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            cancelling.ReturnsAsync(refusal);
        }

        return failing.Object;
    }

    private async Task RunJobLaterAsync()
    {
        await _site.LetTimePassAsync();
        await _site.RunJobAsync();
    }

    private async Task<bool> HasMarkAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ExtendedData.Keys
            .Any(key => key.StartsWith(UnfinishedWork.KeyPrefix, StringComparison.Ordinal));
    }

    /// <summary>The notes about cards, without the code, which every card has of its own.</summary>
    private async Task<List<string>> GetCardNotesAsync(Invoice invoice) =>
        (await GetNotesAsync(invoice))
        .Where(note => note.Contains("ift card", StringComparison.Ordinal))
        .Select(note => Regex.Replace(note, @"ift card \S+ \(", "ift card ("))
        .ToList();

    private async Task<string> GetStateAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        var card = (await GetCardsAsync(invoice)).Single();
        var transactions = await db.GiftCardTransactions.CountAsync(t => t.GiftCardId == card.Id);
        return $"{card.Status} {card.CurrentBalance} {transactions} {(await GetNotesAsync(invoice)).Count}";
    }
}
