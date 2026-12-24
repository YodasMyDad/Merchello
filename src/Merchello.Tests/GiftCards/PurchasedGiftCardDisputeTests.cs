using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// A bought card that waits for a dispute. It is issued when the dispute is won, by the same rules as at any other time.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardDisputeTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task WonAfterTheRelease_CardIsIssuedOnce()
    {
        var invoice = await SeedDisputedAsync();
        await ReleaseAsync(invoice);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldContain(
            "Gift card \"Gift card\" (1 x 50.00) waits because a payment is disputed. It is issued when the dispute is won.");

        await DisputeAsync(invoice, "pi_1", "won");
        await DisputeAsync(invoice, "pi_1", "won");

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task WonDuringTheHold_CardIsIssuedOnTheRelease()
    {
        var invoice = await SeedDisputedAsync();

        await DisputeAsync(invoice, "pi_1", "won");
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        await ReleaseAsync(invoice);

        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task WonAfterARefundThatCouldBeForTheCard_StaffDecide()
    {
        var invoice = await SeedDisputedAsync(jacketPrice: 50m);
        await RefundAsync(invoice, 50m);
        await ReleaseAsync(invoice);

        await DisputeAsync(invoice, "pi_1", "won");

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("it is not clear what the refund of 50.00 GBP was for"));
    }

    [Fact]
    public async Task TwoDisputes_CardWaitsForBoth()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1);
        await HoldAsync(invoice);
        foreach (var transactionId in new[] { "pi_1", "pi_2" })
        {
            await PayAsync(invoice, transactionId, 25m);
            await DisputeAsync(invoice, transactionId, null);
        }

        await ReleaseAsync(invoice);

        await DisputeAsync(invoice, "pi_1", "won");
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        await DisputeAsync(invoice, "pi_2", "won");
        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Lost_NoCard()
    {
        var invoice = await SeedDisputedAsync();
        await ReleaseAsync(invoice);

        await DisputeAsync(invoice, "pi_1", "lost");

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task NotWonAndNotLost_StaffAreToldAndCanIssueTheCard()
    {
        var invoice = await SeedDisputedAsync();
        await ReleaseAsync(invoice);

        await DisputeAsync(invoice, "pi_1", "resolved_unknown");

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldContain(n =>
            n.StartsWith("The payment dispute has ended, but not as won or lost, so the gift cards that waited for it were not issued."));
        var service = Fixture.GetService<IPurchasedGiftCardService>();
        var waiting = (await service.GetWaitingAsync(invoice.Id)).ShouldHaveSingleItem();
        (await service.IssueWaitingAsync(new IssueWaitingGiftCardParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = waiting.LineItemId,
            IssuanceIndex = waiting.IssuanceIndex,
            PerformedBy = "sam"
        })).ResultObject.ShouldNotBeNull();
    }

    private async Task<Invoice> SeedDisputedAsync(decimal jacketPrice = 0m)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, giftCards: 1, jacketPrice);
        await HoldAsync(invoice);
        await PayAsync(invoice, "pi_1", invoice.Total);
        await DisputeAsync(invoice, "pi_1", null);
        return invoice;
    }

    private async Task PayAsync(Invoice invoice, string transactionId, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = amount
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task DisputeAsync(Invoice invoice, string transactionId, string? outcome)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = $"dp_{transactionId}",
            OriginalTransactionId = transactionId,
            InvoiceId = invoice.Id,
            IsResolved = outcome != null,
            Outcome = outcome
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }
}
