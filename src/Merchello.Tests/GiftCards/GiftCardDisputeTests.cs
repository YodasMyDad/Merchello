using Merchello.Core.Accounting.Models;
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
/// A dispute suspends the cards that its payment bought. Winning it gives back exactly those, and staff read about it.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardDisputeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GiftCardDisputeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IGiftCardService GiftCards => _fixture.GetService<IGiftCardService>();

    [Fact]
    public async Task WonDispute_MakesTheCardActiveAgain_AndTellsStaff()
    {
        var (invoice, card) = await SeedAsync();
        await DisputeAsync(invoice, "pi_1");
        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Suspended);

        await DisputeAsync(invoice, "pi_1", "won");

        var saved = await GetCardAsync(card);
        saved.Status.ShouldBe(GiftCardStatus.Active);
        saved.CurrentBalance.ShouldBe(50m);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("The payment dispute was won") && n.EndsWith("(50.00 GBP) is active again."));
        await using var db = _fixture.CreateDbContext();
        (await db.AuditTrailEntries.CountAsync(a => a.EntityId == card && a.ActionDescription!.Contains("dispute was won"))).ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CardThatStaffSuspended_StaysSuspendedAfterAWonDispute(bool isBeforeTheDispute)
    {
        var (invoice, card) = await SeedAsync();
        if (isBeforeTheDispute)
        {
            (await GiftCards.SuspendGiftCardAsync(card, "Stolen", "Alex")).Success.ShouldBeTrue();
        }

        await DisputeAsync(invoice, "pi_1");
        if (!isBeforeTheDispute)
        {
            (await GiftCards.SuspendGiftCardAsync(card, "Stolen", "Alex")).Success.ShouldBeTrue();
        }

        await DisputeAsync(invoice, "pi_1", "won");

        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.StartsWith("The payment dispute was won") && n.Contains("stays suspended"));
    }

    [Fact]
    public async Task TwoDisputes_TheCardWaitsForBoth()
    {
        var (invoice, card) = await SeedAsync(paidInTwoParts: true);
        await DisputeAsync(invoice, "pi_1");
        await DisputeAsync(invoice, "pi_2");

        await DisputeAsync(invoice, "pi_1", "won");
        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Suspended);

        await DisputeAsync(invoice, "pi_2", "won");
        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Active);
    }

    [Fact]
    public async Task WonDisputeAfterALostOne_DoesNotGiveASpentCardBack()
    {
        var (invoice, card) = await SeedAsync(paidInTwoParts: true);
        (await GiftCards.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters { GiftCardId = card, DeltaAmount = -10m, Reason = "Spent" })).Success.ShouldBeTrue();
        await DisputeAsync(invoice, "pi_1");
        await DisputeAsync(invoice, "pi_2");

        await DisputeAsync(invoice, "pi_1", "lost");
        await DisputeAsync(invoice, "pi_2", "won");

        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Suspended);
    }

    [Fact]
    public async Task DisputeWithAnUnknownEnd_LeavesTheCardSuspended_AndTellsStaff()
    {
        var (invoice, card) = await SeedAsync();
        await DisputeAsync(invoice, "pi_1");

        await DisputeAsync(invoice, "pi_1", "resolved_unknown");

        (await GetCardAsync(card)).Status.ShouldBe(GiftCardStatus.Suspended);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("not as won or lost") && n.Contains("activate it under Gift cards"));
    }

    private async Task<(Invoice Invoice, Guid CardId)> SeedAsync(bool paidInTwoParts = false)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 50m);
        var order = builder.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, null, name: "Gift card", quantity: 1, amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        foreach (var transactionId in paidInTwoParts ? new[] { "pi_1", "pi_2" } : ["pi_1"])
        {
            (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "stripe",
                TransactionId = transactionId,
                Amount = paidInTwoParts ? 25m : 50m
            })).Success.ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        await using var db = _fixture.CreateDbContext();
        return (invoice, await db.GiftCards.Where(g => g.SourceInvoiceId == invoice.Id).Select(g => g.Id).SingleAsync());
    }

    private async Task DisputeAsync(Invoice invoice, string transactionId, string? outcome = null)
    {
        (await _fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = $"dp_{transactionId}",
            OriginalTransactionId = transactionId,
            InvoiceId = invoice.Id,
            IsResolved = outcome != null,
            Outcome = outcome,
            Amount = 25m,
            CurrencyCode = "GBP"
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<GiftCard> GetCardAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.GiftCards.AsNoTracking().SingleAsync(g => g.Id == id);
    }

    private async Task<List<string>> GetNotesAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes.Select(n => n.Description ?? string.Empty).ToList();
    }
}
