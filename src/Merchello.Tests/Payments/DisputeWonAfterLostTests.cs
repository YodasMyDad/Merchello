using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.GiftCards;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A lost dispute takes the money from the invoice. An appeal can still be won, and then the bank gives the money back. The
/// gateway may repeat its messages and send them in any order.
/// </summary>
[Collection("Integration Tests")]
public class DisputeWonAfterLostTests : PurchasedGiftCardTestBase, IClassFixture<ServiceTestFixture>
{
    private static readonly DateTime Start = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly RecordingNotificationPublisher _published;
    private readonly PaymentService _payments;

    public DisputeWonAfterLostTests(ServiceTestFixture fixture) : base(fixture)
    {
        _published = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _published);
    }

    [Fact]
    public async Task WonAfterLost_InvoiceIsPaidAgain_Once()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, null);
        await DisputeAsync(invoice, "lost");
        (await GetStatusAsync(invoice)).Status.ShouldBe(InvoicePaymentStatus.ChargedBack);

        await DisputeAsync(invoice, "won");
        await DisputeAsync(invoice, "won");

        await ShouldBePaidAsync(invoice);
        var chargeback = (await GetChargebacksAsync(invoice)).ShouldHaveSingleItem();
        chargeback.TransactionId.ShouldBe("CHB-dp_1");
        chargeback.DisputeStatus.ShouldBe("won");
        (await GetNotesAsync(invoice)).Count(n => n.Contains("was won after it had been lost")).ShouldBe(1);
        var resolved = _published.Published.OfType<PaymentDisputeResolvedNotification>().ToList();
        resolved.Select(n => n.Outcome).ShouldBe(["lost", "won"]);
        resolved.Select(n => n.ReversedChargeback?.Id).ShouldBe([null, chargeback.Id]);
    }

    [Theory]
    [InlineData("o l w")]
    [InlineData("o w l")]
    [InlineData("l o w")]
    [InlineData("l w o")]
    [InlineData("w o l")]
    [InlineData("w l o")]
    [InlineData("l l w w l o")]
    [InlineData("w l w l")]
    public async Task MessagesInAnyOrder_TheNewestOutcomeCounts(string arrival)
    {
        foreach (var isWonLast in new[] { true, false })
        {
            Fixture.ResetDatabase();
            var invoice = await CreatePaidInvoiceAsync();
            foreach (var message in arrival.Split(' '))
            {
                await (message switch
                {
                    "o" => DisputeAsync(invoice, null, Start),
                    "l" => DisputeAsync(invoice, "lost", Start.AddDays(isWonLast ? 1 : 2)),
                    _ => DisputeAsync(invoice, "won", Start.AddDays(isWonLast ? 2 : 1))
                });
            }

            if (isWonLast)
            {
                await ShouldBePaidAsync(invoice);
            }
            else
            {
                await ShouldBeChargedBackAsync(invoice, 80m);
            }
        }
    }

    [Fact]
    public async Task LostAgainAfterItWasWon_TakesTheMoneyAgain_Once()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost", Start);
        await DisputeAsync(invoice, "won", Start.AddDays(1));
        await DisputeAsync(invoice, "lost", Start.AddDays(2));
        await DisputeAsync(invoice, "lost", Start.AddDays(2));
        await DisputeAsync(invoice, "won", Start.AddDays(1));

        await ShouldBeChargedBackAsync(invoice, 80m);
        (await GetChargebacksAsync(invoice)).Select(p => (p.TransactionId, p.PaymentSuccess))
            .ShouldBe([("CHB-dp_1", false), ("CHB-dp_1#2", true)]);

        await DisputeAsync(invoice, "won", Start.AddDays(3));
        await ShouldBePaidAsync(invoice);
    }

    /// <summary>The message from in between can arrive last. By then only the outcome of the newest one is on record.</summary>
    [Fact]
    public async Task SameOutcomeAgain_KeepsTheLaterTime()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost", Start);
        await DisputeAsync(invoice, "lost", Start.AddDays(2));
        await DisputeAsync(invoice, "lost", Start);
        await DisputeAsync(invoice, "won", Start.AddDays(1));
        await ShouldBeChargedBackAsync(invoice, 80m);

        await DisputeAsync(invoice, "won", Start.AddDays(3));
        await DisputeAsync(invoice, "won", Start.AddDays(5));
        await DisputeAsync(invoice, "lost", Start.AddDays(4));
        await ShouldBePaidAsync(invoice);
    }

    /// <summary>Most gateways send no time, so a repeat of the lost message cannot be told from a new one.</summary>
    [Fact]
    public async Task LostMessageRepeatedAfterWon_WithoutTimes_ChangesNothing()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost");
        await DisputeAsync(invoice, "won");
        await DisputeAsync(invoice, "lost");

        await ShouldBePaidAsync(invoice);
    }

    /// <summary>Earlier versions kept the chargeback when the dispute was won.</summary>
    [Fact]
    public async Task ChargebackThatAnEarlierVersionKept_IsTakenBackWhenTheMessageComesAgain()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost");
        await DisputeAsync(invoice, "won");
        await using (var db = Fixture.CreateDbContext())
        {
            var chargeback = await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback);
            chargeback.PaymentSuccess = true;
            await db.SaveChangesAsync();
        }

        (await GetStatusAsync(invoice)).Status.ShouldBe(InvoicePaymentStatus.ChargedBack);
        await DisputeAsync(invoice, "won");

        await ShouldBePaidAsync(invoice);
    }

    [Fact]
    public async Task TwoDisputesOfOnePayment_OnlyTheWonOneIsTakenBack()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost", disputeId: "dp_1", amount: 30m);
        await DisputeAsync(invoice, "lost", disputeId: "dp_10", amount: 20m);

        await DisputeAsync(invoice, "won", disputeId: "dp_1", amount: 30m);

        await ShouldBeChargedBackAsync(invoice, 20m);
    }

    /// <summary>Some gateways only tell that the money is gone.</summary>
    [Fact]
    public async Task LostWithoutAnOpenedDispute_IsAnnouncedAsOpenedFirst_Once()
    {
        var invoice = await CreatePaidInvoiceAsync();
        await DisputeAsync(invoice, "lost");
        await DisputeAsync(invoice, null);
        await DisputeAsync(invoice, "lost");

        _published.Published.Where(n => n is PaymentDisputeOpenedNotification or PaymentDisputeResolvedNotification)
            .Select(n => n.GetType())
            .ShouldBe([typeof(PaymentDisputeOpenedNotification), typeof(PaymentDisputeResolvedNotification)]);
        await ShouldBeChargedBackAsync(invoice, 80m);
    }

    [Fact]
    public async Task CancelledCard_StaysCancelled_AndStaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice);
        await DisputeAsync(invoice, null);
        await DisputeAsync(invoice, "lost");
        (await GetCardsAsync(invoice)).Single().Status.ShouldBe(GiftCardStatus.Cancelled);

        await DisputeAsync(invoice, "won");
        await DisputeAsync(invoice, "won");

        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Cancelled);
        (await GetNotesAsync(invoice)).Count(n => n.Contains("issue a new card under Gift cards")).ShouldBe(1);
    }

    [Fact]
    public async Task PartlySpentCard_StaysSuspended_AndStaffAreTold()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice);
        var card = (await GetCardsAsync(invoice)).Single();
        (await Fixture.GetService<IGiftCardService>().AdjustBalanceAsync(new AdjustGiftCardBalanceParameters { GiftCardId = card.Id, DeltaAmount = -20m, Reason = "Spent" })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
        await DisputeAsync(invoice, null);
        await DisputeAsync(invoice, "lost");

        await DisputeAsync(invoice, "won");

        var now = (await GetCardsAsync(invoice)).ShouldHaveSingleItem();
        (now.Status, now.CurrentBalance).ShouldBe((GiftCardStatus.Suspended, 30m));
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("The payment dispute was won, but") && n.Contains("activate it under Gift cards"));
    }

    [Fact]
    public async Task CardThatWaitsOnAHeldOrder_IsIssuedAfterTheRelease()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await HoldAsync(invoice);
        await PayAsync(invoice);
        await DisputeAsync(invoice, null);
        await DisputeAsync(invoice, "lost");
        await DisputeAsync(invoice, "won");
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        await ReleaseAsync(invoice);

        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Active);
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

    private async Task DisputeAsync(Invoice invoice, string? outcome, DateTime? atUtc = null, string disputeId = "dp_1", decimal? amount = null)
    {
        await using var db = Fixture.CreateDbContext();
        var transactionId = await db.Payments
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment)
            .Select(p => p.TransactionId)
            .SingleAsync();
        (await _payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = disputeId,
            OriginalTransactionId = transactionId,
            InvoiceId = invoice.Id,
            IsResolved = outcome != null,
            Outcome = outcome,
            Amount = amount,
            CurrencyCode = "GBP",
            OccurredAtUtc = atUtc
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ShouldBePaidAsync(Invoice invoice)
    {
        var status = await GetStatusAsync(invoice);
        (status.Status, status.NetPayment, status.BalanceDue).ShouldBe((InvoicePaymentStatus.Paid, invoice.Total, 0m));
    }

    private async Task ShouldBeChargedBackAsync(Invoice invoice, decimal amount)
    {
        var status = await GetStatusAsync(invoice);
        (status.Status, status.TotalChargedBack, status.NetPayment)
            .ShouldBe((InvoicePaymentStatus.ChargedBack, amount, invoice.Total - amount));
        (await GetChargebacksAsync(invoice)).Where(p => p.PaymentSuccess).Sum(p => p.Amount).ShouldBe(-amount);
    }

    private async Task<PaymentStatusDetails> GetStatusAsync(Invoice invoice) =>
        (await Fixture.GetService<IPaymentService>().GetInvoicePaymentStatusDetailsAsync(invoice.Id)).ShouldNotBeNull();

    private async Task<List<Payment>> GetChargebacksAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback)
            .OrderBy(p => p.TransactionId)
            .ToListAsync();
    }
}
