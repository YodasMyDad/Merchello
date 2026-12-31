using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// A refund before a bought gift card is issued. When it can only be for the card, there is no card. When a record says
/// that it was for something else, the card is issued. When nobody can tell, the card waits for staff, who can issue it
/// once.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardRefundTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    private const string Staff = "sam@example.com";

    [Theory]
    // Nothing else is left on the invoice for that amount.
    [InlineData(1, 0, 50, 0, 0)]
    [InlineData(2, 0, 50, 1, 0)]
    [InlineData(2, 0, 100, 0, 0)]
    [InlineData(1, 30, 80, 0, 0)]
    [InlineData(2, 20, 70, 1, 0)]
    [InlineData(3, 0, 50, 2, 0)]
    // Less than a card costs, so it was for the jacket.
    [InlineData(1, 50, 30, 1, 0)]
    [InlineData(1, 30, 30, 1, 0)]
    // The card, or the jacket.
    [InlineData(1, 50, 50, 0, 1)]
    [InlineData(2, 50, 50, 1, 1)]
    [InlineData(2, 170, 50, 1, 1)]
    [InlineData(2, 170, 100, 0, 2)]
    // The card and a part of the jacket, or the jacket and a part of the card.
    [InlineData(1, 30, 51, 0, 1)]
    [InlineData(1, 30, 60, 0, 1)]
    [InlineData(3, 60, 115, 1, 2)]
    // A part of the price of a card: staff decide whether the customer keeps the card.
    [InlineData(1, 30, 49, 0, 1)]
    [InlineData(1, 0, 20, 0, 1)]
    [InlineData(2, 20, 33, 1, 1)]
    public async Task RefundDuringTheHold(int giftCards, int jacketPrice, int refund, int issued, int unclear)
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards, jacketPrice);

        await HoldPayRefundReleaseAsync(invoice, refund);

        await ShouldHaveAsync(invoice, issued, unclear, refund);
    }

    [Theory]
    [InlineData(20, 0, 0, 60, 0, 1)] // The jacket with its tax.
    [InlineData(20, 0, 0, 50, 0, 1)]
    [InlineData(20, 0, 0, 49, 1, 0)]
    [InlineData(0, 50, 0, 50, 0, 1)] // The shipping.
    [InlineData(20, 10, 0, 122, 0, 0)] // Everything.
    [InlineData(0, 0, 10, 45, 0, 1)] // The card with its share of the discount, or the jacket.
    [InlineData(0, 0, 10, 44, 1, 0)]
    [InlineData(20, 10, 10, 54, 0, 1)] // The jacket with discount and tax.
    public async Task RefundWithTaxShippingAndDiscount(
        int taxRate, int shipping, int discountPercentage, int refund, int issued, int unclear)
    {
        var invoice = await SeedAsync(
            OrderStatus.Pending, giftCards: 1, jacketPrice: 50m, taxRate: taxRate, shipping: shipping, discountPercentage: discountPercentage);

        await HoldPayRefundReleaseAsync(invoice, refund);

        await ShouldHaveAsync(invoice, issued, unclear, refund);
    }

    [Fact]
    public async Task RefundOfOneDiscountedCard_WhenThereAreOnlyCards_DropsOneCard()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2, discountPercentage: 10m);

        await HoldPayRefundReleaseAsync(invoice, 45m);

        await ShouldHaveAsync(invoice, issued: 1, unclear: 0, 45m);
    }

    [Theory]
    [InlineData(ReturnStatus.Completed, true, 1, 0)]
    [InlineData(ReturnStatus.Approved, false, 1, 0)]
    [InlineData(ReturnStatus.Requested, false, 0, 1)]
    [InlineData(ReturnStatus.Rejected, false, 0, 1)]
    public async Task ReturnExplainsTheRefund(ReturnStatus status, bool isLinked, int issued, int unclear)
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 50m);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await RefundAsync(invoice, 50m);
        await using (var db = Fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                InvoiceId = invoice.Id,
                CustomerId = invoice.CustomerId,
                RmaNumber = "RMA-1",
                Status = status,
                RefundAmount = 50m,
                CurrencyCode = "GBP",
                RefundPaymentId = isLinked
                    ? await db.Payments.Where(p => p.InvoiceId == invoice.Id && p.PaymentType != PaymentType.Payment).Select(p => p.Id).SingleAsync()
                    : null
            });
            await db.SaveChangesAsync();
        }

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued, unclear, 50m);
    }

    [Theory]
    [InlineData(0, 0, 50)]
    [InlineData(20, 0, 60)]
    [InlineData(20, 10, 60)] // Without the shipping.
    [InlineData(20, 10, 72)] // With the shipping.
    public async Task CancelledOrderExplainsTheRefund(int taxRate, int shipping, int refund)
    {
        var invoice = await SeedAsync(
            OrderStatus.Pending, giftCards: 1, jacketPrice: 50m, jacketInOwnOrder: true, taxRate: taxRate, shipping: shipping);
        var (giftOrderId, jacketOrderId) = await GetOrderIdsAsync(invoice);
        await HoldAsync(giftOrderId);
        await PayAsync(invoice);
        await SetStatusAsync(jacketOrderId, OrderStatus.Cancelled);
        await RefundAsync(invoice, refund);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, unclear: 0, refund);
    }

    [Fact]
    public async Task CancelledOrder_DoesNotExplainASecondRefund()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 50m, jacketInOwnOrder: true);
        var (giftOrderId, jacketOrderId) = await GetOrderIdsAsync(invoice);
        await HoldAsync(giftOrderId);
        await PayAsync(invoice);
        await SetStatusAsync(jacketOrderId, OrderStatus.Cancelled);
        await RefundAsync(invoice, 50m);
        await RefundAsync(invoice, 50m);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 0, unclear: 0, 50m);
    }

    [Fact]
    public async Task OrderCancelledAfterTheRelease_SettlesTheRefund_AndTheCardIsIssued()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 50m, jacketInOwnOrder: true);
        var (giftOrderId, jacketOrderId) = await GetOrderIdsAsync(invoice);
        await HoldAsync(giftOrderId);
        await PayAsync(invoice);
        await RefundAsync(invoice, 50m);
        await ReleaseAsync(invoice);
        await ShouldHaveAsync(invoice, issued: 0, unclear: 1, 50m);

        await SetStatusAsync(jacketOrderId, OrderStatus.Cancelled);

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RemovedLineExplainsTheRefund()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 50m);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await using (var db = Fixture.CreateDbContext())
        {
            var saved = await db.Invoices.Include(i => i.Orders!).ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);
            db.LineItems.Remove(saved.Orders!.SelectMany(o => o.LineItems!).Single(l => l.Name == "Jacket"));
            saved.SubTotal = saved.AdjustedSubTotal = saved.Total = 50m;
            await db.SaveChangesAsync();
        }

        await RefundAsync(invoice, 50m);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, unclear: 0, 50m);
    }

    [Fact]
    public async Task RefundOfASecondPayment_IsNotForTheCard()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await PayAsync(invoice);
        await RefundAsync(invoice, 50m);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, unclear: 0, 50m);
    }

    [Fact]
    public async Task Staff_IssueTheUnclearCardOnce()
    {
        var invoice = await SeedUnclearAsync();
        var waiting = (await GetWaitingAsync(invoice)).ShouldHaveSingleItem();
        waiting.Name.ShouldBe("Gift card");
        waiting.Amount.ShouldBe(50m);
        waiting.CurrencyCode.ShouldBe("GBP");
        waiting.UnclearRefundAmount.ShouldBe(50m);

        var first = await IssueAsync(invoice, waiting);
        var second = await IssueAsync(invoice, waiting);

        first.ResultObject.ShouldNotBeNull().InitialBalance.ShouldBe(50m);
        second.Success.ShouldBeTrue();
        second.ResultObject.ShouldBeNull();
        second.Messages.ShouldHaveSingleItem().Message.ShouldBe("This gift card was issued already, or its order or payment changed.");
        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).Count(n => n == $"Gift card \"Gift card\" (1 x 50.00) was issued by {Staff}.").ShouldBe(1);
    }

    [Fact]
    public async Task Staff_IssueTheSameCardAtTheSameMoment_ThereIsOneCard()
    {
        var invoice = await SeedUnclearAsync();
        var waiting = (await GetWaitingAsync(invoice)).ShouldHaveSingleItem();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => IssueAsync(invoice, waiting))));

        results.Count(r => r.ResultObject != null).ShouldBe(1);
        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Staff_CanIssueBothOfTwoUnclearCards()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2, jacketPrice: 170m);
        await HoldPayRefundReleaseAsync(invoice, 100m);

        foreach (var waiting in await GetWaitingAsync(invoice))
        {
            (await IssueAsync(invoice, waiting)).ResultObject.ShouldNotBeNull();
        }

        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(50, 0, 1)]
    [InlineData(20, 1, 2)] // The cheaper card, or a part of the other one.
    public async Task TwoLines_TheSecondIsRefunded_StaffDecide(int secondPrice, int issuedAtOnce, int issuedInTheEnd)
    {
        var builder = Fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 50m + secondPrice);
        invoice.SubTotal = invoice.AdjustedSubTotal = invoice.Total;
        var order = builder.CreateOrder(invoice, status: OrderStatus.Pending);
        builder.CreateLineItem(order, null, name: "For Ann", quantity: 1, amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        builder.CreateLineItem(order, null, name: "For Bob", quantity: 1, amount: secondPrice, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        await HoldPayRefundReleaseAsync(invoice, secondPrice);
        (await GetCardsAsync(invoice)).Count.ShouldBe(issuedAtOnce);
        var waiting = await GetWaitingAsync(invoice);
        waiting.Count.ShouldBe(2 - issuedAtOnce);

        foreach (var card in waiting)
        {
            await IssueAsync(invoice, card);
        }

        (await GetCardsAsync(invoice)).Count.ShouldBe(issuedInTheEnd);
        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
    }

    /// <summary>
    /// 60 is more than one card cost. Staff give the customer one, and can still decide about the other.
    /// </summary>
    [Fact]
    public async Task RefundOfOneCardAndAPartOfTheOther_StaffDecideAboutEach()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2);
        await HoldPayRefundReleaseAsync(invoice, 60m);
        var waiting = await GetWaitingAsync(invoice);
        waiting.Count.ShouldBe(2);

        (await IssueAsync(invoice, waiting[0])).ResultObject.ShouldNotBeNull();

        (await GetWaitingAsync(invoice)).ShouldHaveSingleItem().IssuanceIndex.ShouldBe(waiting[1].IssuanceIndex);
    }

    [Fact]
    public async Task RefundOfACard_CountsAgainAfterAnotherHold()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 3);
        await HoldPayRefundReleaseAsync(invoice, 50m);

        await HoldAsync(invoice);
        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 2, unclear: 0, 50m);
    }

    /// <summary>
    /// Another server saved a full refund and has not taken back the first card yet.
    /// </summary>
    [Fact]
    public async Task FullRefundWhileACardIsStillActive_StaffCannotIssueAnother()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 3);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        var paymentId = await GetPaymentIdAsync(invoice);
        await using (var db = Fixture.CreateDbContext())
        {
            OrderHoldState.SetStatus(await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id), OrderStatus.ReadyToFulfill);
            await db.SaveChangesAsync();
        }

        var waiting = await GetWaitingAsync(invoice);
        waiting.Count.ShouldBe(3);
        (await IssueAsync(invoice, waiting[1])).ResultObject.ShouldNotBeNull();
        await using (var db = Fixture.CreateDbContext())
        {
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                ParentPaymentId = paymentId,
                Amount = -150m,
                CurrencyCode = "GBP",
                PaymentType = PaymentType.Refund,
                PaymentSuccess = true,
                PaymentMethod = "Refund",
                RefundReason = "Fraud"
            });
            await db.SaveChangesAsync();
        }

        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
        (await IssueAsync(invoice, waiting[0])).ResultObject.ShouldBeNull();

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RestIsRefundedBeforeStaffPressTheButton_IssuesNothing()
    {
        var invoice = await SeedUnclearAsync();
        var waiting = (await GetWaitingAsync(invoice)).ShouldHaveSingleItem();
        await RefundAsync(invoice, 50m);

        (await IssueAsync(invoice, waiting)).ResultObject.ShouldBeNull();

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OrderOnHold_StaffCannotIssueTheCard()
    {
        var invoice = await SeedUnclearAsync();
        var waiting = (await GetWaitingAsync(invoice)).ShouldHaveSingleItem();
        await HoldAsync(invoice);

        (await GetWaitingAsync(invoice)).ShouldBeEmpty();
        (await IssueAsync(invoice, waiting)).ResultObject.ShouldBeNull();

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task InvoiceOfAnotherStore_IsNotShownAndNotIssued()
    {
        var invoice = await SeedUnclearAsync();
        var waiting = (await GetWaitingAsync(invoice)).ShouldHaveSingleItem();
        var otherStore = new StoreContext();
        using var storeScope = otherStore.BeginScope(Guid.NewGuid(), "other", isDefaultStore: false, isMultiStoreActive: true);
        using var scope = Fixture.CreateScope();
        var service = ActivatorUtilities.CreateInstance<Merchello.Core.GiftCards.Services.PurchasedGiftCardService>(scope.ServiceProvider, otherStore);

        (await service.GetWaitingAsync(invoice.Id)).ShouldBeEmpty();
        (await service.IssueWaitingAsync(GetParameters(invoice, waiting))).ResultObject.ShouldBeNull();

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
    }

    private async Task<Invoice> SeedUnclearAsync()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 50m);
        await HoldPayRefundReleaseAsync(invoice, 50m);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        return invoice;
    }

    private async Task HoldPayRefundReleaseAsync(Invoice invoice, decimal refund)
    {
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await RefundAsync(invoice, refund);
        await ReleaseAsync(invoice);
    }

    private async Task ShouldHaveAsync(Invoice invoice, int issued, int unclear, decimal refund)
    {
        (await GetCardsAsync(invoice)).Count.ShouldBe(issued);
        (await GetWaitingAsync(invoice)).Count.ShouldBe(unclear);
        var notes = await GetNotesAsync(invoice);
        var bought = (await GetOrdersAsync(invoice)).SelectMany(o => o.LineItems!).Single(l => l.LineItemType == LineItemType.GiftCard).Quantity;
        notes.Count(n => n.Contains("was not issued, because the money for it was refunded")).ShouldBe(issued + unclear < bought ? 1 : 0);
        notes.Count(n => n.StartsWith(FormattableString.Invariant(
                $"Gift card \"Gift card\" ({unclear} x 50.00) was not issued yet, because it is not clear what the refund of {refund:0.00} GBP was for: the gift card, or something else.")))
            .ShouldBe(unclear > 0 ? 1 : 0);
    }

    private async Task<(Guid GiftOrderId, Guid OtherOrderId)> GetOrderIdsAsync(Invoice invoice)
    {
        var orders = await GetOrdersAsync(invoice);
        var giftOrder = orders.Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard));
        return (giftOrder.Id, orders.Single(o => o.Id != giftOrder.Id).Id);
    }

    private async Task<IReadOnlyList<WaitingGiftCard>> GetWaitingAsync(Invoice invoice)
    {
        using var scope = Fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id);
    }

    private async Task<CrudResult<GiftCard>> IssueAsync(Invoice invoice, WaitingGiftCard waiting)
    {
        using var scope = Fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().IssueWaitingAsync(GetParameters(invoice, waiting));
    }

    private static IssueWaitingGiftCardParameters GetParameters(Invoice invoice, WaitingGiftCard waiting) => new()
    {
        InvoiceId = invoice.Id,
        LineItemId = waiting.LineItemId,
        IssuanceIndex = waiting.IssuanceIndex,
        PerformedBy = Staff
    };
}
