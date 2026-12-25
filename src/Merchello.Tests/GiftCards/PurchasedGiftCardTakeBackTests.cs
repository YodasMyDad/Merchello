using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// What happens to issued and waiting gift cards when money goes back in steps: by a refund, a lost dispute, or both.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardTakeBackTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    /// <summary>One of two payments is lost to a chargeback, one card is issued, and then the other payment is refunded.</summary>
    [Fact]
    public async Task ChargebackForOneCard_ThenTheRestRefunded_NoUsableCard()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 2);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_a", 50m);
        await PayAsync(invoice, "pi_b", 50m);
        await DisputeAsync(invoice, "pi_a", null);
        await DisputeAsync(invoice, "pi_a", "lost");
        await ReleaseAsync(invoice);
        (await UsableAsync(invoice)).ShouldBe(1, string.Join(" | ", await GetNotesAsync(invoice)));

        await RefundPaymentAsync(invoice, "pi_b", 50m);

        (await UsableAsync(invoice)).ShouldBe(0, "All the money was given back. " + string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>Control: the same without a chargeback.</summary>
    [Fact]
    public async Task RefundForOneCard_ThenTheRestRefunded_NoUsableCard()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 2);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_a", 50m);
        await PayAsync(invoice, "pi_b", 50m);
        await RefundPaymentAsync(invoice, "pi_a", 50m);
        await ReleaseAsync(invoice);
        (await UsableAsync(invoice)).ShouldBe(1);

        await RefundPaymentAsync(invoice, "pi_b", 50m);

        (await UsableAsync(invoice)).ShouldBe(0);
    }

    /// <summary>The order with the issued card is cancelled and refunded. The other order has a jacket.</summary>
    [Fact]
    public async Task IssuedCard_ItsOrderCancelledAndRefunded_CardIsCancelledAndStaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m, jacketInOwnOrder: true);
        await PayAsync(invoice, "pi_a", 150m);
        (await UsableAsync(invoice)).ShouldBe(1);

        await CancelGiftOrderAsync(invoice);
        await RefundPaymentAsync(invoice, "pi_a", 50m);

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Cancelled);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.EndsWith("was cancelled (Its order was cancelled and refunded)."));
    }

    /// <summary>A card waits for a dispute. The dispute is lost for a part of the money, so staff must decide.</summary>
    [Fact]
    public async Task ReleasedDuringTheDispute_LostForPart_StaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_a", 75m);
        await PayAsync(invoice, "pi_b", 75m);
        await DisputeAsync(invoice, "pi_a", null);
        await ReleaseAsync(invoice);
        await DisputeAsync(invoice, "pi_a", "lost");

        var waiting = await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id);
        waiting.Count.ShouldBe(1);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("not clear"));
    }

    /// <summary>Two identical requests of staff, for a line with several cards of which one is unclear.</summary>
    [Fact]
    public async Task StaffDecision_Repeated_IssuesNothingMore()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 3, jacketPrice: 100m);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await RefundAsync(invoice, 100m);
        await ReleaseAsync(invoice);
        var service = Fixture.GetService<IPurchasedGiftCardService>();
        var waiting = await service.GetWaitingAsync(invoice.Id);
        waiting.Count.ShouldBe(2);
        var first = new IssueWaitingGiftCardParameters
        {
            InvoiceId = invoice.Id, LineItemId = waiting[0].LineItemId, IssuanceIndex = waiting[0].IssuanceIndex, PerformedBy = "sam"
        };
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            using var scope = Fixture.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().IssueWaitingAsync(first);
        })));

        (await UsableAsync(invoice)).ShouldBe(2);
        (await service.GetWaitingAsync(invoice.Id)).Count.ShouldBe(1);
        (await GetNotesAsync(invoice)).Count(n => n.Contains("was issued by sam")).ShouldBe(1);
    }

    [Fact]
    public async Task RefundBeforeTheOrderIsCancelled_CardIsTakenBackOnTheCancellation()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();
        await RefundPaymentAsync(invoice, "pi_a", 50m);
        (await UsableAsync(invoice)).ShouldBe(1);

        await CancelGiftOrderAsync(invoice);

        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Cancelled);
    }

    [Fact]
    public async Task OrderCancelledWithoutARefund_CardStaysUsable_AndStaffAreTold()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();

        await CancelGiftOrderAsync(invoice);

        (await UsableAsync(invoice)).ShouldBe(1);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("the customer can still use the card, because its money was not refunded"));
    }

    [Fact]
    public async Task SpentCard_ItsOrderCancelledAndRefunded_IsSuspended_AndStaffReadTheSpentAmount()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();
        await SpendAsync(await GetCardAsync(invoice), 20m);
        await CancelGiftOrderAsync(invoice);

        await RefundPaymentAsync(invoice, "pi_a", 50m);

        var card = await GetCardAsync(invoice);
        card.Status.ShouldBe(GiftCardStatus.Suspended);
        card.CurrentBalance.ShouldBe(30m);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("had 20.00 GBP already spent (remaining 30.00 of 50.00 GBP)"));
    }

    /// <summary>60 is not what the cancelled order cost, and it can be for the card or for the jacket.</summary>
    [Fact]
    public async Task UnclearRefund_StaffActivateTheCard_OnlyALaterRefundSuspendsItAgain()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();
        await CancelGiftOrderAsync(invoice);
        await RefundPaymentAsync(invoice, "pi_a", 60m);
        var card = await GetCardAsync(invoice);
        card.Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("It is not clear what the refund of 60.00 GBP was for"));

        await ActivateAsync(card);
        await DisputeAsync(invoice, "pi_a", null);
        await DisputeAsync(invoice, "pi_a", "won");
        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active);

        await RefundPaymentAsync(invoice, "pi_a", 10m);
        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Suspended);
    }

    /// <summary>The second refund arrives before staff decide. They decide with both, so neither suspends the card again.</summary>
    [Fact]
    public async Task SecondRefundBeforeStaffDecide_TheirDecisionCountsForBoth()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();
        await CancelGiftOrderAsync(invoice);
        await RefundPaymentAsync(invoice, "pi_a", 60m);
        await RefundPaymentAsync(invoice, "pi_a", 10m);
        await ActivateAsync(await GetCardAsync(invoice));

        await DisputeAsync(invoice, "pi_a", null);
        await DisputeAsync(invoice, "pi_a", "won");

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>
    /// The refund of a spent card fails at the gateway, and staff activate the card before or after that. Then the refund
    /// is made again. It has the same amount, but it is not the refund that staff decided about.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(100, true)]
    [InlineData(100, false)]
    public async Task RefundFails_StaffActivateTheCard_TheRepeatedRefundTakesItBack(int jacket, bool isActivatedFirst)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: jacket, jacketInOwnOrder: jacket > 0);
        await PayAsync(invoice, "pi_a", 50m + jacket);
        await SpendAsync(await GetCardAsync(invoice), 10m);
        if (jacket > 0)
        {
            await CancelGiftOrderAsync(invoice);
        }

        await RefundPaymentAsync(invoice, "pi_a", 50m);
        var card = await GetCardAsync(invoice);
        card.Status.ShouldBe(GiftCardStatus.Suspended);
        if (isActivatedFirst)
        {
            await ActivateAsync(card);
        }

        await FailRefundAsync(invoice);
        if (!isActivatedFirst)
        {
            await ActivateAsync(card);
        }

        await RefundPaymentAsync(invoice, "pi_a", 50m);

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Suspended, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>
    /// The mug of an order is sold out. Staff cancel the order and refund the mug. Nobody refunded the card.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledOrder_OnlyTheMugIsRefunded_CardKeepsWorking(bool isCancelledFirst)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 10m);
        await AddCoatOrderAsync(invoice);
        await PayAsync(invoice, "pi_a", 160m);
        if (isCancelledFirst)
        {
            await CancelGiftOrderAsync(invoice);
        }

        await RefundPaymentAsync(invoice, "pi_a", 10m);
        if (!isCancelledFirst)
        {
            await CancelGiftOrderAsync(invoice);
        }

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));
    }

    /// <summary>The refunds are for the jacket of the other order, until together they could also be for the card.</summary>
    [Fact]
    public async Task CancelledOrder_SmallRefundsForAnotherOrder_CardWorksUntilTheyReachItsPrice()
    {
        var invoice = await SeedPaidWithTwoOrdersAsync();
        await CancelGiftOrderAsync(invoice);

        await RefundPaymentAsync(invoice, "pi_a", 10m);
        await RefundPaymentAsync(invoice, "pi_a", 30m);
        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active, string.Join(" | ", await GetNotesAsync(invoice)));

        await RefundPaymentAsync(invoice, "pi_a", 20m);
        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("It is not clear what the refund of 60.00 GBP was for"));
    }

    /// <summary>A card of 50 and one of 20 in the same cancelled order. A refund of 30 can be for the small one only.</summary>
    [Fact]
    public async Task CancelledOrderWithTwoCards_OnlyTheCardThatTheRefundCanPayForIsSuspended()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 20m);
        await using (var db = Fixture.CreateDbContext())
        {
            (await db.Orders.Include(o => o.LineItems).SingleAsync(o => o.InvoiceId == invoice.Id))
                .LineItems!.Single(l => l.Amount == 20m).LineItemType = LineItemType.GiftCard;
            await db.SaveChangesAsync();
        }

        await AddCoatOrderAsync(invoice);
        await PayAsync(invoice, "pi_a", 170m);
        await CancelGiftOrderAsync(invoice);

        await RefundPaymentAsync(invoice, "pi_a", 10m);
        (await UsableAsync(invoice)).ShouldBe(2, string.Join(" | ", await GetNotesAsync(invoice)));

        await RefundPaymentAsync(invoice, "pi_a", 20m);
        (await GetCardsAsync(invoice)).ShouldAllBe(c => c.Status == (c.InitialBalance == 20m ? GiftCardStatus.Suspended : GiftCardStatus.Active));

        await RefundPaymentAsync(invoice, "pi_a", 25m);
        (await UsableAsync(invoice)).ShouldBe(0);
    }

    [Fact]
    public async Task CardThatStaffIssuedAfterAnUnclearRefund_IsNotTakenBackForThatRefund()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 50m, jacketInOwnOrder: true);
        var giftOrder = await GetGiftOrderAsync(invoice);
        await HoldAsync(giftOrder.Id);
        await PayAsync(invoice, "pi_a", 100m);
        await RefundPaymentAsync(invoice, "pi_a", 50m);
        await ReleaseAsync(invoice);
        var service = Fixture.GetService<IPurchasedGiftCardService>();
        var waiting = (await service.GetWaitingAsync(invoice.Id)).ShouldHaveSingleItem();
        (await service.IssueWaitingAsync(new IssueWaitingGiftCardParameters
        {
            InvoiceId = invoice.Id, LineItemId = waiting.LineItemId, IssuanceIndex = waiting.IssuanceIndex, PerformedBy = "sam"
        })).ResultObject.ShouldNotBeNull();

        await CancelGiftOrderAsync(invoice);

        (await UsableAsync(invoice)).ShouldBe(1);
    }

    /// <summary>The store has the money for one of the cards. The spent one stays, because it cannot be taken back whole.</summary>
    [Fact]
    public async Task ChargebackForOneOfTwoIssuedCards_TheOtherOneIsActiveAgain()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 2);
        await PayAsync(invoice, "pi_a", 50m);
        await PayAsync(invoice, "pi_b", 50m);
        var spent = (await GetCardsAsync(invoice))[0];
        await SpendAsync(spent, 20m);

        await DisputeAsync(invoice, "pi_a", null);
        (await UsableAsync(invoice)).ShouldBe(0);
        await DisputeAsync(invoice, "pi_a", "lost");

        var cards = await GetCardsAsync(invoice);
        cards.Single(c => c.Id == spent.Id).Status.ShouldBe(GiftCardStatus.Active);
        cards.Single(c => c.Id != spent.Id).Status.ShouldBe(GiftCardStatus.Cancelled);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("The payment dispute has ended, and the money for the card was not lost, so gift card"));
    }

    /// <summary>A lost dispute only takes back the cards that the kept money does not cover. Here the store kept 75.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChargebackThatLeavesTheMoneyForTheCard_CardIsActive(bool isOpenedFirst)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await PayAsync(invoice, "pi_a", 75m);
        await PayAsync(invoice, "pi_b", 75m);
        if (isOpenedFirst)
        {
            await DisputeAsync(invoice, "pi_a", null);
        }

        await DisputeAsync(invoice, "pi_a", "lost");

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active);
    }

    /// <summary>The store kept 40 of 150, which does not pay for the card of 50.</summary>
    [Fact]
    public async Task ChargebackThatLeavesTooLittleForTheCard_StaffDecide()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await PayAsync(invoice, "pi_a", 110m);
        await PayAsync(invoice, "pi_b", 40m);

        await DisputeAsync(invoice, "pi_a", "lost");

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("It is not clear what the chargeback of 110.00 GBP was for: gift card"));
    }

    [Fact]
    public async Task ChargebackOfLessThanACard_CardIsActiveAgain()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m);
        await PayAsync(invoice, "pi_a", 40m);
        await PayAsync(invoice, "pi_b", 110m);
        await DisputeAsync(invoice, "pi_a", null);

        await DisputeAsync(invoice, "pi_a", "lost");

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Active);
    }

    [Fact]
    public async Task WonAfterARefundThatCouldBeForTheIssuedCard_StaffDecide()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 50m);
        await PayAsync(invoice, "pi_a", 100m);
        await DisputeAsync(invoice, "pi_a", null);
        await RefundPaymentAsync(invoice, "pi_a", 50m);

        await DisputeAsync(invoice, "pi_a", "won");

        (await GetCardAsync(invoice)).Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("It is not clear what the refund of 50.00 GBP was for"));
    }

    /// <summary>
    /// Three cards for 135, and 100 back: the price of two cards without their discount. 35 is not enough for a card.
    /// </summary>
    [Fact]
    public async Task MoreRefundedThanTwoOfThreeCardsCost_TheThirdWaitsForStaff()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 3, discountPercentage: 10m);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_a", 135m);
        await RefundPaymentAsync(invoice, "pi_a", 100m);

        await ReleaseAsync(invoice);

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReturnOfADiscountedJacket_LeavesTheCardUsable()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 50m, discountPercentage: 10m);
        await PayAsync(invoice, "pi_a", 90m);
        await using (var db = Fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                InvoiceId = invoice.Id,
                CustomerId = invoice.CustomerId,
                RmaNumber = "RMA-1",
                Status = ReturnStatus.Approved,
                RefundAmount = 45m,
                CurrencyCode = "GBP"
            });
            await db.SaveChangesAsync();
        }

        await RefundPaymentAsync(invoice, "pi_a", 45m);

        (await UsableAsync(invoice)).ShouldBe(1);
    }

    private async Task<Invoice> SeedPaidWithTwoOrdersAsync()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice: 100m, jacketInOwnOrder: true);
        await PayAsync(invoice, "pi_a", 150m);
        (await UsableAsync(invoice)).ShouldBe(1);
        return invoice;
    }

    private async Task<Order> GetGiftOrderAsync(Invoice invoice) =>
        (await GetOrdersAsync(invoice)).Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard));

    private async Task CancelGiftOrderAsync(Invoice invoice)
    {
        (await Fixture.GetService<IInvoiceService>().CancelOrderAsync((await GetGiftOrderAsync(invoice)).Id, "Changed mind")).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>A second order with a coat of 100.</summary>
    private async Task AddCoatOrderAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        var saved = await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        var first = saved.Orders!.Single();
        var order = new Order
        {
            Id = Guid.NewGuid(), InvoiceId = invoice.Id, WarehouseId = first.WarehouseId, ShippingOptionId = first.ShippingOptionId,
            Status = OrderStatus.ReadyToFulfill
        };
        order.LineItems = [new LineItem { Id = Guid.NewGuid(), OrderId = order.Id, Name = "Coat", Sku = "coat", Quantity = 1, Amount = 100m, LineItemType = LineItemType.Custom }];
        db.Orders.Add(order);
        saved.SubTotal += 100m;
        saved.AdjustedSubTotal += 100m;
        saved.Total += 100m;
        await db.SaveChangesAsync();
    }

    private async Task ActivateAsync(GiftCard card)
    {
        (await Fixture.GetService<IGiftCardService>().ActivateGiftCardAsync(card.Id, "sam")).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>The gateway reports later that the only refund did not reach the customer.</summary>
    private async Task FailRefundAsync(Invoice invoice)
    {
        Payment refund;
        await using (var db = Fixture.CreateDbContext())
        {
            refund = await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id && p.Amount < 0m);
            refund.TransactionId = $"re_{refund.Id:N}";
            refund.PaymentProviderAlias = "stripe";
            await db.SaveChangesAsync();
        }

        var failed = await Fixture.GetService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "stripe", RefundTransactionId = refund.TransactionId, OriginalTransactionId = "pi_a", InvoiceId = invoice.Id
        });
        failed.ResultObject.ShouldNotBeNull().PaymentSuccess.ShouldBeFalse();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<GiftCard> GetCardAsync(Invoice invoice) => (await GetCardsAsync(invoice)).ShouldHaveSingleItem();

    private async Task SpendAsync(GiftCard card, decimal amount) =>
        (await Fixture.GetService<IGiftCardService>().AdjustBalanceAsync(
            new AdjustGiftCardBalanceParameters { GiftCardId = card.Id, DeltaAmount = -amount, Reason = "Spent" })).Success.ShouldBeTrue();

    private async Task<int> UsableAsync(Invoice invoice) =>
        (await GetCardsAsync(invoice)).Count(c => c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted);

    private async Task PayAsync(Invoice invoice, string transactionId, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = transactionId, Amount = amount
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task RefundPaymentAsync(Invoice invoice, string transactionId, decimal amount)
    {
        Guid id;
        await using (var db = Fixture.CreateDbContext())
        {
            id = await db.Payments.Where(p => p.InvoiceId == invoice.Id && p.TransactionId == transactionId).Select(p => p.Id).SingleAsync();
        }

        (await Fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = id, Amount = amount, Reason = "r" }))
            .Success.ShouldBeTrue();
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
