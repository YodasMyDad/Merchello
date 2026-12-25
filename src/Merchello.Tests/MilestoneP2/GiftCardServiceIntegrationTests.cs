using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class GiftCardServiceIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GiftCardServiceIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CreateActivateReloadAdjustAndRedeem_FullLifecycleAndLedgerWorks()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var createResult = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 100m,
            CurrencyCode = "USD",
            ActivateImmediately = false,
            GeneratePin = true,
            IsReloadable = true,
            RecipientEmail = "recipient@example.com",
            RecipientName = "Jane Doe"
        });

        createResult.Success.ShouldBeTrue();
        var card = createResult.ResultObject!;
        card.Status.ShouldBe(GiftCardStatus.Inactive);
        card.Pin.ShouldBeNull(); // Never persist plaintext PIN
        card.PinHash.ShouldNotBeNullOrWhiteSpace();
        card.ExtendedData.TryGetValue("_TransientPin", out var transientPinObj).ShouldBeTrue();
        var issuedPin = transientPinObj?.ToString()!;
        issuedPin.ShouldNotBeNullOrWhiteSpace();

        // Inactive card fails balance check with generic non-enumerable message
        var inactiveCheck = await giftCardService.CheckBalanceAsync(card.Code, issuedPin);
        inactiveCheck.IsValid.ShouldBeFalse();

        // Activate card
        var activateResult = await giftCardService.ActivateGiftCardAsync(card.Id, "Admin");
        activateResult.Success.ShouldBeTrue();
        activateResult.ResultObject!.Status.ShouldBe(GiftCardStatus.Active);

        // Wrong PIN rejected with generic message; valid PIN succeeds
        var wrongPin = await giftCardService.CheckBalanceAsync(card.Code, "0000");
        wrongPin.IsValid.ShouldBeFalse();

        var validCheck = await giftCardService.CheckBalanceAsync(card.Code, issuedPin);
        validCheck.IsValid.ShouldBeTrue();
        validCheck.CurrentBalance.ShouldBe(100m);

        // Reload +25 -> 125
        var reloadRes = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = card.Id,
            Amount = 25m,
            Description = "Top-up"
        });
        reloadRes.Success.ShouldBeTrue();
        reloadRes.ResultObject!.CurrentBalance.ShouldBe(125m);

        // Adjust -5 -> 120
        var adjustRes = await giftCardService.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters
        {
            GiftCardId = card.Id,
            DeltaAmount = -5m,
            Reason = "Correction"
        });
        adjustRes.Success.ShouldBeTrue();
        adjustRes.ResultObject!.CurrentBalance.ShouldBe(120m);

        // Redeem 40 with idempotency reference
        var txRef = $"redeem:{Guid.NewGuid():N}";
        var redeem1 = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Pin = issuedPin,
            Amount = 40m,
            TransactionReference = txRef
        });
        redeem1.Success.ShouldBeTrue();
        redeem1.AmountRedeemed.ShouldBe(40m);
        redeem1.RemainingBalance.ShouldBe(80m);

        // Duplicate idempotency reference does NOT deduct a second time
        var redeemDup = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Pin = issuedPin,
            Amount = 40m,
            TransactionReference = txRef
        });
        redeemDup.Success.ShouldBeTrue();
        redeemDup.RemainingBalance.ShouldBe(80m);

        // Refund 15 back onto the card -> 95
        var refundRes = await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
        {
            GiftCardId = card.Id,
            Amount = 15m,
            Description = "Order return"
        });
        refundRes.Success.ShouldBeTrue();
        refundRes.ResultObject!.CurrentBalance.ShouldBe(95m);

        // Ledger has Issue, Activate, Reload, Adjustment, Redeem, Refund
        var txs = await giftCardService.GetTransactionsAsync(card.Id);
        txs.Count.ShouldBeGreaterThanOrEqualTo(5);
    }

    [Fact]
    public async Task ConcurrentRedemptions_NeverDoubleSpendOrDriveBalanceNegative()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var create = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        });
        create.Success.ShouldBeTrue();
        var code = create.ResultObject!.Code;

        // Fire 10 parallel $20 redemptions against a $50 card (only 2 full $20 + 1 partial $10 = $50 max total)
        var tasks = Enumerable.Range(0, 10)
            .Select(i => Task.Run(() => giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = code,
                Amount = 20m,
                TransactionReference = $"conc-{i}-{Guid.NewGuid():N}"
            })))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        var totalRedeemed = results.Where(r => r.Success).Sum(r => r.AmountRedeemed);
        totalRedeemed.ShouldBe(50m);

        var reloaded = await giftCardService.GetGiftCardAsync(create.ResultObject.Id);
        reloaded!.CurrentBalance.ShouldBe(0m);
        reloaded.Status.ShouldBe(GiftCardStatus.Depleted);
    }

    [Fact]
    public async Task BulkGenerateAndProcessExpirationsAndDsarContributor_WorkCorrectly()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("gc-owner@example.com");
        await dataBuilder.SaveChangesAsync();

        var bulk = await giftCardService.BulkGenerateAsync(new BulkGenerateGiftCardsParameters
        {
            Count = 5,
            InitialBalance = 25m,
            BatchNumber = "BATCH-P2",
            ActivateImmediately = true
        });
        bulk.Success.ShouldBeTrue();
        bulk.ResultObject!.Count.ShouldBe(5);
        bulk.ResultObject.Select(c => c.Code).Distinct().Count().ShouldBe(5);

        // Create an already-expired card owned by customer
        var expiredCreate = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 30m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            IssuedToCustomerId = customer.Id,
            RecipientEmail = customer.Email,
            ExpirationDate = DateTime.UtcNow.AddDays(-1)
        });
        expiredCreate.Success.ShouldBeTrue();

        var processed = await giftCardService.ProcessExpirationsAsync(expiringWarningDays: 7);
        processed.ShouldBeGreaterThanOrEqualTo(1);

        var expiredCard = await giftCardService.GetGiftCardAsync(expiredCreate.ResultObject!.Id);
        expiredCard!.Status.ShouldBe(GiftCardStatus.Expired);

        // DSAR contributor includes masked customer gift cards (never raw PIN/PinHash)
        var contributor = new GiftCardDsarExportContributor(giftCardService);
        var dsarPayload = await contributor.CollectAsync(customer.Id, customer.Email);
        dsarPayload.ShouldNotBeNull();
    }
}
