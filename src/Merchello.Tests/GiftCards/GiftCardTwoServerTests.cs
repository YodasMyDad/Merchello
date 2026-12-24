using System.Collections.Immutable;
using System.Reflection;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// The same work at the same moment, on one server and on two. Between servers there is only the database.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardTwoServerTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    public static IEnumerable<object[]> Rounds => Enumerable.Range(1, 12).Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Rounds))]
    public Task TwoServers_ReleaseStaffButtonAndRefund_NoCardStaysUsable(int round) => ReleaseButtonRefundAsync(round, true);

    [Theory]
    [MemberData(nameof(Rounds))]
    public Task OneServer_ReleaseStaffButtonAndRefund_NoCardStaysUsable(int round) => ReleaseButtonRefundAsync(round, false);

    private async Task ReleaseButtonRefundAsync(int round, bool twoServers)
    {
        round.ShouldBePositive();
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 3);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        var paymentId = await GetPaymentIdAsync(invoice);
        var order = (await GetOrdersAsync(invoice)).Single();
        var line = order.LineItems!.Single();
        await using (var db = Fixture.CreateDbContext())
        {
            OrderHoldState.SetStatus(await db.Orders.SingleAsync(o => o.Id == order.Id), OrderStatus.ReadyToFulfill);
            await db.SaveChangesAsync();
        }

        var work = new List<Func<IServiceProvider, Task>>();
        for (var i = 0; i < 3; i++)
        {
            var slot = i;
            work.Add(s => s.GetRequiredService<IPurchasedGiftCardService>().IssueAsync(invoice.Id));
            work.Add(s => s.GetRequiredService<IPurchasedGiftCardService>().IssueWaitingAsync(new IssueWaitingGiftCardParameters
            {
                InvoiceId = invoice.Id, LineItemId = line.Id, IssuanceIndex = slot, PerformedBy = "sam"
            }));
        }

        work.Insert(round % 6, async s => (await s.GetRequiredService<IPaymentService>().RecordManualRefundAsync(
            new RecordManualRefundParameters { PaymentId = paymentId, Amount = 150m, Reason = "Fraud" })).Success.ShouldBeTrue());

        await Task.WhenAll(work.Select(w => Task.Run(() => OnItsOwnServerAsync(invoice.Id, async () =>
        {
            using var scope = Fixture.CreateScope();
            await w(scope.ServiceProvider);
        }, twoServers))));

        var cards = await GetCardsAsync(invoice);
        cards.Select(c => c.IssuanceIndex).Distinct().Count().ShouldBe(cards.Count);
        cards.Count.ShouldBeLessThanOrEqualTo(3);
        cards.Where(c => c.Status is not (GiftCardStatus.Cancelled or GiftCardStatus.Suspended))
            .Select(c => $"slot {c.IssuanceIndex} by {c.DateCreated:ss.fff} {c.Status} {c.CurrentBalance}")
            .ShouldBeEmpty(string.Join("\n", await GetNotesAsync(invoice)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TwoServers_SameReleaseManyTimes_EachCardOnce_AndEachNoteOnce(int round)
    {
        round.ShouldBePositive();
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 3, jacketPrice: 50m);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await RefundAsync(invoice, 50m);
        await using (var db = Fixture.CreateDbContext())
        {
            OrderHoldState.SetStatus(await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id), OrderStatus.ReadyToFulfill);
            await db.SaveChangesAsync();
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => OnItsOwnServerAsync(invoice.Id, async () =>
        {
            using var scope = Fixture.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().IssueAsync(invoice.Id);
        }))));

        (await GetCardsAsync(invoice)).Count(c => c.Status == GiftCardStatus.Active).ShouldBe(2);
        (await GetNotesAsync(invoice)).Count(n => n.Contains("was not issued yet")).ShouldBe(1);
        (await GetNotesAsync(invoice)).ShouldAllBe(n => !n.Contains("could not be issued"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TwoServers_CreditAndHourlyJob_GiveTheMoneyBackOnce(int round)
    {
        round.ShouldBePositive();
        var giftCards = Fixture.GetService<IGiftCardService>();
        var builder = Fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        var card = (await giftCards.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 50m, CurrencyCode = "GBP" })).ResultObject!;
        var reference = $"gc-redeem-{invoice.Id:N}-{card.Id:N}-abc";
        (await giftCards.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code, Amount = 30m, CurrencyCode = "GBP", InvoiceId = invoice.Id, TransactionReference = reference
        })).Success.ShouldBeTrue();
        await using (var db = Fixture.CreateDbContext())
        {
            await db.GiftCardTransactions.ExecuteUpdateAsync(s => s.SetProperty(t => t.DateCreated, DateTime.UtcNow.AddHours(-1)));
        }

        var entry = new CheckoutGiftCardHelper.RedeemedGiftCardEntry(card.Id, 30m, null, reference);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() => OnItsOwnServerAsync(invoice.Id, async () =>
        {
            using var scope = Fixture.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<IGiftCardService>();
            if (n % 2 == 0)
            {
                await service.RecoverLostReversalsAsync();
            }
            else
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    service, scope.ServiceProvider.GetRequiredService<IPaymentService>(), NullLogger.Instance, invoice.Id, [entry], CancellationToken.None);
            }
        }))));

        await using var check = Fixture.CreateDbContext();
        (await check.GiftCards.AsNoTracking().SingleAsync(g => g.Id == card.Id)).CurrentBalance.ShouldBe(50m);
        (await check.GiftCardTransactions.CountAsync(t => t.TransactionType == GiftCardTransactionType.Refund)).ShouldBe(1);
    }

    /// <summary>
    /// The lock per invoice is in memory, so it does nothing between servers. Telling it that it is already held gives
    /// this work what another server has: only the database.
    /// </summary>
    private static async Task OnItsOwnServerAsync(Guid invoiceId, Func<Task> work, bool twoServers = true)
    {
        if (!twoServers)
        {
            await work();
            return;
        }

        var locks = typeof(InvoicePaymentLocks);
        var held = (AsyncLocal<ImmutableHashSet<int>?>)locks.GetField("HeldStripes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var stripe = (int)locks.GetMethod("GetStripe", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [invoiceId])!;
        held.Value = ImmutableHashSet.Create(stripe);
        await work();
    }
}
