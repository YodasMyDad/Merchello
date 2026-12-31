using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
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
/// A gift card is money once it is issued. In an order held for a late or second payment it waits until staff release the
/// order, and is then issued once.
/// </summary>
[Collection("Integration Tests")]
public class HeldGiftCardPurchaseTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public HeldGiftCardPurchaseTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHeldOrder_IssuesItsGiftCardsOnce_WhenStaffReleaseIt(bool isPaidTwice)
    {
        var (late, newer) = await SeedAsync();
        await PayAsync(late, "pi_late");
        var held = late;
        if (isPaidTwice)
        {
            await PayAsync(newer, "pi_newer");
            held = newer;
        }

        (await GetOrderAsync(held)).Status.ShouldBe(OrderStatus.OnHold);
        (await CountGiftCardsAsync(held)).ShouldBe(0);

        await ChangeStatusAsync(held, OrderStatus.ReadyToFulfill);
        (await CountGiftCardsAsync(held)).ShouldBe(2);

        await ChangeStatusAsync(held, OrderStatus.OnHold);
        await ChangeStatusAsync(held, OrderStatus.ReadyToFulfill);
        await ChangeStatusAsync(held, OrderStatus.Processing);
        (await CountGiftCardsAsync(held)).ShouldBe(2);
    }

    /// <summary>
    /// The hold note tells staff to refund an item that is out of stock and to release the rest. The jacket costs as
    /// much as one card, so staff say that the refund was for the jacket.
    /// </summary>
    [Fact]
    public async Task APartRefundBeforeTheRelease_NoCardIsLost()
    {
        var (late, _) = await SeedAsync(jacketPrice: 50m);
        await PayAsync(late, "pi_late");
        Guid paymentId;
        await using (var db = _fixture.CreateDbContext())
        {
            paymentId = await db.Payments.Where(p => p.InvoiceId == late.Id).Select(p => p.Id).SingleAsync();
        }

        (await _fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = paymentId,
            Amount = 50m,
            Reason = "Jacket out of stock"
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        await ChangeStatusAsync(late, OrderStatus.ReadyToFulfill);

        (await CountGiftCardsAsync(late)).ShouldBe(1);
        var purchased = _fixture.GetService<IPurchasedGiftCardService>();
        var waiting = (await purchased.GetWaitingAsync(late.Id)).ShouldHaveSingleItem();
        await purchased.IssueWaitingAsync(new IssueWaitingGiftCardParameters
        {
            InvoiceId = late.Id,
            LineItemId = waiting.LineItemId,
            IssuanceIndex = waiting.IssuanceIndex,
            PerformedBy = "sam@example.com"
        });
        (await CountGiftCardsAsync(late)).ShouldBe(2);
    }

    [Fact]
    public async Task AHeldOrderThatStaffCancel_NeverIssuesItsGiftCards()
    {
        var (late, _) = await SeedAsync();
        await PayAsync(late, "pi_late");

        await ChangeStatusAsync(late, OrderStatus.Cancelled);

        (await CountGiftCardsAsync(late)).ShouldBe(0);
    }

    /// <summary>Control: an ordinary order issues its gift cards when it is paid, and a hold by staff changes nothing.</summary>
    [Fact]
    public async Task Control_AnOrdinaryPayment_IssuesTheGiftCardsAtOnce()
    {
        var (_, newer) = await SeedAsync();
        await PayAsync(newer, "pi_newer");
        (await CountGiftCardsAsync(newer)).ShouldBe(2);

        await ChangeStatusAsync(newer, OrderStatus.OnHold);
        await ChangeStatusAsync(newer, OrderStatus.ReadyToFulfill);
        (await CountGiftCardsAsync(newer)).ShouldBe(2);
    }

    private async Task<(Invoice Late, Invoice Newer)> SeedAsync(decimal jacketPrice = 0m)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = builder.CreateCustomer("late@example.com");
        var basketId = Guid.NewGuid();

        Invoice Create(OrderStatus status)
        {
            var invoice = builder.CreateInvoice(customer.Email, 100m + jacketPrice, customer);
            invoice.BasketId = basketId;
            var order = builder.CreateOrder(invoice, warehouse, option, status);
            builder.CreateLineItem(order, null, name: "Gift card", quantity: 2, amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            if (jacketPrice > 0m)
            {
                builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: jacketPrice, taxRate: 0m);
            }

            return invoice;
        }

        var late = Create(OrderStatus.Cancelled);
        late.IsCancelled = true;
        late.DateCancelled = DateTime.UtcNow;
        late.CancelledBy = "System";
        late.CancellationReason = "Superseded by newer checkout invoice INV-2";
        var newer = Create(OrderStatus.Pending);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (late, newer);
    }

    private async Task PayAsync(Invoice invoice, string transactionId)
    {
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = invoice.Total
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ChangeStatusAsync(Invoice invoice, OrderStatus status)
    {
        var order = await GetOrderAsync(invoice);
        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = status, Reason = "Checked" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await GetOrderAsync(invoice)).Status.ShouldBe(status);
    }

    private async Task<Order> GetOrderAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == invoice.Id);
    }

    private async Task<int> CountGiftCardsAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.GiftCards.CountAsync(g => g.SourceInvoiceId == invoice.Id);
    }
}
