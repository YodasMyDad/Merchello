using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// One rule for a gift card that was bought and is not issued yet: it waits while its order is held, it is issued when
/// the order is released, and it is not issued when its order is cancelled or its money went back. Staff read why.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardIssuanceTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task HoldBeforePayment_CardWaits_AndIsIssuedOnceOnRelease()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await HoldAsync(invoice);

        await PayAsync(invoice);

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldContain(
            "Gift card \"Gift card\" (1 x 50.00) waits because its order is on hold. It is issued when you release the order.");

        await ReleaseAsync(invoice);
        await HoldAsync(invoice);
        await ReleaseAsync(invoice);

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task PostPurchaseWindow_DoesNotMakeThePaidCardWait()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await using (var db = Fixture.CreateDbContext())
        {
            OrderHoldState.SetStatus(
                await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id), OrderStatus.OnHold, OrderHoldOwner.PostPurchase);
            await db.SaveChangesAsync();
        }

        await PayAsync(invoice);

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task CancelledOrder_GetsNoCard_WhenAnotherOrderIsReleased()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2, jacketPrice: 50m, jacketInOwnOrder: true);
        var orders = await GetOrdersAsync(invoice);
        var giftOrder = orders.Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard));
        var jacketOrder = orders.Single(o => o.Id != giftOrder.Id);
        await HoldAsync(giftOrder.Id);
        await HoldAsync(jacketOrder.Id);
        await PayAsync(invoice);

        await SetStatusAsync(giftOrder.Id, OrderStatus.Cancelled);
        await SetStatusAsync(jacketOrder.Id, OrderStatus.ReadyToFulfill);

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).Count(n => n.Contains("(2 x 50.00) was not issued, because its order is cancelled")).ShouldBe(1);
    }

    [Fact]
    public async Task PartPayment_IssuesNothing_UntilTheRestIsPaid()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2);
        await PayAsync(invoice, 40m);
        await HoldAsync(invoice);
        await ReleaseAsync(invoice);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        await PayAsync(invoice, 60m);

        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReleaseAtTheSameMomentAsAFullRefund_LeavesNothingToSpend(int round)
    {
        round.ShouldBePositive();
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        var paymentId = await GetPaymentIdAsync(invoice);
        var orderId = (await GetOrdersAsync(invoice)).Single().Id;

        await Task.WhenAll(
            Task.Run(async () =>
            {
                using var scope = Fixture.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IInvoiceService>().UpdateOrderStatusAsync(
                    new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = OrderStatus.ReadyToFulfill, Reason = "Checked" });
            }),
            Task.Run(async () =>
            {
                using var scope = Fixture.CreateScope();
                (await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordManualRefundAsync(
                    new RecordManualRefundParameters { PaymentId = paymentId, Amount = 100m, Reason = "Fraud" })).Success.ShouldBeTrue();
            }));

        (await GetCardsAsync(invoice)).ShouldAllBe(c => c.Status == GiftCardStatus.Cancelled || c.Status == GiftCardStatus.Suspended);
    }

    /// <summary>
    /// Another server refunds the order after this one decided to issue the card, and before it saved it.
    /// </summary>
    [Fact]
    public async Task RefundOnAnotherServerBeforeTheCardIsSaved_IssuesNothing()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await using (var db = Fixture.CreateDbContext())
        {
            OrderHoldState.SetStatus(await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id), OrderStatus.ReadyToFulfill);
            await db.SaveChangesAsync();
        }

        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<GiftCardCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var db = Fixture.CreateDbContext();
                db.Payments.Add(new Payment
                {
                    InvoiceId = invoice.Id,
                    ParentPaymentId = await db.Payments.Where(p => p.InvoiceId == invoice.Id).Select(p => p.Id).SingleAsync(),
                    Amount = -50m,
                    CurrencyCode = "GBP",
                    PaymentType = PaymentType.Refund,
                    PaymentSuccess = true
                });
                await db.SaveChangesAsync();
                return false;
            });
        using var scope = Fixture.CreateScope();
        var giftCards = ActivatorUtilities.CreateInstance<GiftCardService>(scope.ServiceProvider, publisher.Object);
        var handler = CreateHandler(scope.ServiceProvider, giftCards);

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment { InvoiceId = invoice.Id, PaymentSuccess = true, PaymentType = PaymentType.Payment }),
            CancellationToken.None);

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("was not issued, because the money for it was refunded"));
    }

    [Fact]
    public async Task CardThatCannotBeSaved_TellsStaff_AndIsIssuedAfterHoldAndRelease()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<GiftCardCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        using (var scope = Fixture.CreateScope())
        {
            await using (var db = Fixture.CreateDbContext())
            {
                OrderHoldState.SetStatus(await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id), OrderStatus.ReadyToFulfill);
                await db.SaveChangesAsync();
            }

            var giftCards = ActivatorUtilities.CreateInstance<GiftCardService>(scope.ServiceProvider, publisher.Object);
            await CreateHandler(scope.ServiceProvider, giftCards).HandleAsync(
                new PaymentCreatedNotification(new Payment { InvoiceId = invoice.Id, PaymentSuccess = true, PaymentType = PaymentType.Payment }),
                CancellationToken.None);
        }

        (await GetNotesAsync(invoice)).ShouldContain(
            "Gift card \"Gift card\" (1 x 50.00) could not be issued. To try again, press \"Issue gift card\" on this order.");
        await HoldAsync(invoice);
        await ReleaseAsync(invoice);

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RepeatedReleasesAtTheSameMoment_IssueEachCardOnce()
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 2);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        var orderId = (await GetOrdersAsync(invoice)).Single().Id;

        await Task.WhenAll(Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
        {
            using var scope = Fixture.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = orderId,
                NewStatus = n % 2 == 0 ? OrderStatus.ReadyToFulfill : OrderStatus.OnHold,
                Reason = "Checked"
            });
        })));
        if ((await GetOrdersAsync(invoice)).Single().Status == OrderStatus.OnHold)
        {
            await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);
        }

        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
    }

    private static GiftCardPurchaseFulfilmentHandler CreateHandler(IServiceProvider services, GiftCardService giftCards) =>
        ActivatorUtilities.CreateInstance<GiftCardPurchaseFulfilmentHandler>(
            services,
            ActivatorUtilities.CreateInstance<PurchasedGiftCardService>(services, giftCards));
}
