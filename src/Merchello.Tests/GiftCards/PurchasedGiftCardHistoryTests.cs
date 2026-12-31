using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// What happens to bought gift cards after more than one thing: refunds that fail, orders that are cancelled, disputes and
/// staff who decide in between.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardHistoryTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    /// <summary>
    /// The refund of a spent card fails at the gateway, so staff activate the card. Then the refund is made again.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task RefundFails_StaffActivateTheCard_TheRepeatedRefundTakesItBack(int jacket)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: jacket, jacketInOwnOrder: jacket > 0);
        await PayAsync(invoice, "pi_a", 50m + jacket);
        var card = (await GetCardsAsync(invoice)).Single();
        await SpendAsync(card, 10m);
        if (jacket > 0)
        {
            await CancelOrderAsync(invoice, LineItemType.GiftCard);
        }

        await RefundAsync(invoice, "pi_a", 50m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Suspended);

        await FailRefundAsync(invoice);
        (await Fixture.GetService<IGiftCardService>().ActivateGiftCardAsync(card.Id, "sam")).Success.ShouldBeTrue();

        await RefundAsync(invoice, "pi_a", 50m);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Suspended, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>
    /// The mug of an order is sold out. Staff cancel the order and refund the mug. Nobody refunded the card.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CancelledOrder_OnlyTheMugIsRefunded_CardKeepsWorking(bool isCancelledFirst, bool hasOtherOrder)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 10m);
        if (hasOtherOrder)
        {
            await using var db = Fixture.CreateDbContext();
            var first = await db.Orders.AsNoTracking().FirstAsync(o => o.InvoiceId == invoice.Id);
            var second = new Order { Id = Guid.NewGuid(), InvoiceId = invoice.Id, WarehouseId = first.WarehouseId, ShippingOptionId = first.ShippingOptionId, Status = OrderStatus.ReadyToFulfill };
            second.LineItems = [new LineItem { Id = Guid.NewGuid(), OrderId = second.Id, Name = "Coat", Sku = "coat", Quantity = 1, Amount = 100m, LineItemType = LineItemType.Custom }];
            db.Orders.Add(second);
            var saved = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            saved.Total = saved.SubTotal = saved.AdjustedSubTotal = 160m;
            await db.SaveChangesAsync();
        }

        await PayAsync(invoice, "pi_a", hasOtherOrder ? 160m : 60m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);
        if (isCancelledFirst)
        {
            await CancelOrderAsync(invoice, LineItemType.GiftCard);
        }

        await RefundAsync(invoice, "pi_a", 10m);
        if (!isCancelledFirst)
        {
            await CancelOrderAsync(invoice, LineItemType.GiftCard);
        }

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>The order of the card was cancelled long ago and never refunded. Now a coat of another order gets 10 off.</summary>
    [Fact]
    public async Task CancelledOrderWithACard_SmallRefundForAnotherOrder_CardKeepsWorking()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m, jacketInOwnOrder: true);
        await PayAsync(invoice, "pi_a", 150m);
        await CancelOrderAsync(invoice, LineItemType.GiftCard);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);

        await RefundAsync(invoice, "pi_a", 10m);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>Staff decide that the customer gets both cards. A later event without a refund does not change that.</summary>
    [Theory]
    [InlineData("cancel")]
    [InlineData("dispute")]
    public async Task StaffIssueTheUnclearCard_LaterEventWithoutARefund_BothCardsKeepWorking(string later)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 2, jacketPrice: 20m, jacketInOwnOrder: true);
        var orders = await GetOrdersAsync(invoice);
        await HoldAsync(orders.Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard)).Id);
        await PayAsync(invoice, "pi_a", 120m);
        await RefundAsync(invoice, "pi_a", 50m);
        await ReleaseAsync(invoice);
        var service = Fixture.GetService<IPurchasedGiftCardService>();
        foreach (var waiting in await service.GetWaitingAsync(invoice.Id))
        {
            (await service.IssueWaitingAsync(new IssueWaitingGiftCardParameters
            {
                InvoiceId = invoice.Id, LineItemId = waiting.LineItemId, IssuanceIndex = waiting.IssuanceIndex, PerformedBy = "sam"
            })).ResultObject.ShouldNotBeNull();
        }

        (await GetCardsAsync(invoice)).Count(c => c.Status == GiftCardStatus.Active).ShouldBe(2);
        if (later == "cancel")
        {
            await CancelOrderAsync(invoice, LineItemType.Product);
        }
        else
        {
            await DisputeAsync(invoice, "pi_a", null);
            await DisputeAsync(invoice, "pi_a", "won");
        }

        (await GetCardsAsync(invoice)).Count(c => c.Status == GiftCardStatus.Active).ShouldBe(2, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>Everything is refunded, and then the customer pays again. The card must come, or staff must read why not.</summary>
    [Fact]
    public async Task FullyRefunded_AndPaidAgain_CardIsIssuedOrStaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await PayAsync(invoice, "pi_a", 50m);
        await RefundAsync(invoice, "pi_a", 50m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Cancelled);
        var before = (await GetNotesAsync(invoice)).Count(n => n.Contains("ift card"));

        await PayAsync(invoice, "pi_b", 50m);

        var cards = await GetCardsAsync(invoice);
        (cards.Any(c => c.Status == GiftCardStatus.Active) || (await GetNotesAsync(invoice)).Count(n => n.Contains("ift card")) > before)
            .ShouldBeTrue(string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>An active card of 50 in an order of 150, and a refund of exactly 50 without a word.</summary>
    [Fact]
    public async Task RefundOfExactlyTheCard_WhileItIsUsable_StaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await PayAsync(invoice, "pi_a", 150m);

        await RefundAsync(invoice, "pi_a", 50m);

        ((await StatusAsync(invoice)) != GiftCardStatus.Active || (await GetNotesAsync(invoice)).Any(n => n.Contains("ift card")))
            .ShouldBeTrue(string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>A card from before the upgrade, activated by staff after a refund. Then another order is cancelled.</summary>
    [Fact]
    public async Task OldCard_ActivatedByStaff_AnotherOrderIsCancelled_CardKeepsWorking()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m, jacketInOwnOrder: true);
        await PayAsync(invoice, "pi_a", 150m);
        await RefundAsync(invoice, "pi_a", 110m);
        var card = (await GetCardsAsync(invoice)).Single();
        card.Status.ShouldBe(GiftCardStatus.Suspended);
        (await Fixture.GetService<IGiftCardService>().ActivateGiftCardAsync(card.Id, "sam")).Success.ShouldBeTrue();
        await using (var db = Fixture.CreateDbContext())
        {
            var old = await db.GiftCards.SingleAsync(g => g.Id == card.Id);
            old.ExtendedData = [];
            await db.SaveChangesAsync();
        }

        Fixture.DbContext.ChangeTracker.Clear();
        await CancelOrderAsync(invoice, LineItemType.Product);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>A second refund arrives while the card already waits for staff. They must hear of it.</summary>
    [Fact]
    public async Task SecondRefundWhileStaffStillDecide_StaffReadTheNewAmount()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await PayAsync(invoice, "pi_a", 150m);
        await RefundAsync(invoice, "pi_a", 110m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Suspended);

        await RefundAsync(invoice, "pi_a", 30m);

        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("140.00 GBP was for"));
    }

    /// <summary>The refund kept a card from being issued. It did not reach the customer, so the card is paid for.</summary>
    [Fact]
    public async Task RefundFails_CardThatWaitedBecauseOfIt_IsIssued()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 50m);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_a", 100m);
        await RefundAsync(invoice, "pi_a", 50m);
        await ReleaseAsync(invoice);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        await FailRefundAsync(invoice);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);
    }

    [Fact]
    public async Task RefundFails_StaffReadWhatThatMeansForTheCard()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await PayAsync(invoice, "pi_a", 50m);
        await RefundAsync(invoice, "pi_a", 50m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Cancelled);
        var before = await GetNotesAsync(invoice);

        await FailRefundAsync(invoice);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Cancelled);
        (await GetNotesAsync(invoice)).Except(before).ShouldContain(n => n.Contains("ift card"));
    }

    /// <summary>The gateway says later that it never had the money for the cards.</summary>
    [Theory]
    [InlineData(0, GiftCardStatus.Suspended)]
    [InlineData(60, GiftCardStatus.Active)] // The other payment is enough for the card
    public async Task CapturedPaymentIsDenied_CardWithoutMoneyIsSuspended(int otherPayment, GiftCardStatus expected)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: otherPayment);
        if (otherPayment > 0)
        {
            await PayAsync(invoice, "pi_b", otherPayment);
        }

        await PayAsync(invoice, "pi_a", 50m);
        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);

        (await Fixture.GetService<IPaymentService>().RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = "stripe", TransactionId = "pi_a", InvoiceId = invoice.Id, Reason = "Capture denied"
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();

        (await StatusAsync(invoice)).ShouldBe(expected, string.Join(" | ", await GetNotesAsync(invoice)));
        (await GetNotesAsync(invoice)).Any(n => n.Contains("ift card") && n.Contains("suspended")).ShouldBe(expected == GiftCardStatus.Suspended);
    }

    /// <summary>Its order was cancelled, and the refund is a little less than the card cost. The card still works.</summary>
    [Fact]
    public async Task CancelledOrder_RefundOfLessThanTheCard_StaffAreToldThatTheCardWorks()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m, jacketInOwnOrder: true);
        await PayAsync(invoice, "pi_a", 150m);
        await CancelOrderAsync(invoice, LineItemType.GiftCard);
        var before = await GetNotesAsync(invoice);

        await RefundAsync(invoice, "pi_a", 45m);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);
        (await GetNotesAsync(invoice)).Except(before).ShouldContain(n => n.Contains("ift card"));
    }

    /// <summary>Cancelling the only order also cancels the invoice. Staff read once what became of the card.</summary>
    [Fact]
    public async Task OnlyOrderIsCancelled_OneNoteAboutTheCard()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await PayAsync(invoice, "pi_a", 50m);
        var before = await GetNotesAsync(invoice);

        await CancelOrderAsync(invoice, LineItemType.GiftCard);

        (await StatusAsync(invoice)).ShouldBe(GiftCardStatus.Active);
        (await GetNotesAsync(invoice)).Except(before).Count(n => n.Contains("ift card")).ShouldBe(1, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>A refund of the card, a failure, and the refund again: the card is suspended twice, and staff read it twice.</summary>
    [Fact]
    public async Task SpentCardSuspendedAgain_StaffReadItAgain()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await PayAsync(invoice, "pi_a", 50m);
        var card = (await GetCardsAsync(invoice)).Single();
        await SpendAsync(card, 10m);
        await RefundAsync(invoice, "pi_a", 50m);
        var before = (await GetNotesAsync(invoice)).Count(n => n.Contains("already spent"));
        await FailRefundAsync(invoice);
        (await Fixture.GetService<IGiftCardService>().ActivateGiftCardAsync(card.Id, "sam")).Success.ShouldBeTrue();

        await RefundAsync(invoice, "pi_a", 50m);

        before.ShouldBe(1);
        (await GetNotesAsync(invoice)).Count(n => n.Contains("already spent")).ShouldBe(2);
    }

    private async Task<GiftCardStatus> StatusAsync(Invoice invoice) => (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status;

    private async Task CancelOrderAsync(Invoice invoice, LineItemType with)
    {
        var order = (await GetOrdersAsync(invoice)).Single(o => with == LineItemType.GiftCard
            ? o.LineItems!.Any(l => l.LineItemType == with)
            : o.LineItems!.All(l => l.LineItemType != LineItemType.GiftCard));
        (await Fixture.GetService<IInvoiceService>().CancelOrderAsync(order.Id, "Sold out")).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SpendAsync(GiftCard card, decimal amount) =>
        (await Fixture.GetService<IGiftCardService>().AdjustBalanceAsync(
            new AdjustGiftCardBalanceParameters { GiftCardId = card.Id, DeltaAmount = -amount, Reason = "Spent" })).Success.ShouldBeTrue();

    private async Task PayAsync(Invoice invoice, string transactionId, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = transactionId, Amount = amount
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task RefundAsync(Invoice invoice, string transactionId, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe", OriginalTransactionId = transactionId, RefundTransactionId = $"re_{Guid.NewGuid():N}", Amount = amount, InvoiceId = invoice.Id, CurrencyCode = "GBP"
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task FailRefundAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        var refund = await db.Payments.AsNoTracking().SingleAsync(p => p.InvoiceId == invoice.Id && p.PaymentSuccess && p.Amount < 0m);
        (await Fixture.GetService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = refund.PaymentProviderAlias!, RefundTransactionId = refund.TransactionId!, InvoiceId = invoice.Id
        })).Success.ShouldBeTrue();
        (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == refund.Id)).PaymentSuccess.ShouldBeFalse();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task DisputeAsync(Invoice invoice, string transactionId, string? outcome)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe", DisputeId = $"dp_{transactionId}", OriginalTransactionId = transactionId, InvoiceId = invoice.Id,
            IsResolved = outcome != null, Outcome = outcome, CurrencyCode = "GBP"
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }
}
