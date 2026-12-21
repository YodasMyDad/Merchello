using Merchello.Core.Checkout.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// CC-1: a gift-card debit that commits must never be orphaned when recording the split-tender payment row throws
/// (client disconnect / DB error). The redemption has to reach the caller's compensation tracker.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditSplitTenderRedemptionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditSplitTenderRedemptionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC1_RedeemSessionGiftCards_WhenRecordPaymentThrowsAfterDebit_TracksRedemptionSoCompensationRestoresBalance()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var giftCardService = _fixture.GetService<IGiftCardService>();
        var createdCard = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 30m,
            CurrencyCode = invoice.CurrencyCode,
            ActivateImmediately = true
        });
        createdCard.Success.ShouldBeTrue();
        var card = createdCard.ResultObject!;

        var session = new CheckoutSession
        {
            BasketId = Guid.NewGuid(),
            AppliedGiftCards =
            [
                new AppliedGiftCardSessionItem
                {
                    GiftCardId = card.Id,
                    Code = card.Code,
                    MaskedCode = giftCardService.MaskCode(card.Code),
                    CurrencyCode = invoice.CurrencyCode,
                    AvailableBalance = 30m,
                    AppliedAmount = 30m,
                    MaxApplyAmount = null
                }
            ]
        };

        // Real gift card service (the debit really commits) + a payment service whose RecordPaymentAsync
        // throws exactly like an aborted request / transient DB failure does.
        CancellationToken? recordPaymentToken = null;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = invoice.Total });
        paymentServiceMock
            .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RecordPaymentParameters, CancellationToken>((_, ct) => recordPaymentToken = ct)
            .ThrowsAsync(new OperationCanceledException("The client disconnected."));

        using var requestAborted = new CancellationTokenSource();
        var tracker = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();

        // Nothing may escape: the helper has to report a failed outcome so the caller compensates
        var outcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            giftCardService,
            paymentServiceMock.Object,
            invoice,
            session,
            tracker,
            authenticatedCustomerId: null,
            requestAborted.Token);

        outcome.Success.ShouldBeFalse();
        outcome.ErrorMessage.ShouldNotBeNullOrWhiteSpace();

        // The card really was debited...
        var debitedCard = await giftCardService.GetGiftCardAsync(card.Id);
        debitedCard!.CurrentBalance.ShouldBe(0m);

        // ...so the redemption must be visible to the caller's compensation
        tracker.Count.ShouldBe(1);
        tracker[0].GiftCardId.ShouldBe(card.Id);
        tracker[0].Amount.ShouldBe(30m);
        tracker[0].PaymentId.ShouldBeNull();

        // Recording the payment row after a committed debit must not be abortable by the request token
        recordPaymentToken.ShouldNotBeNull();
        recordPaymentToken!.Value.CanBeCanceled.ShouldBeFalse();

        // The caller's existing compensation re-credits the card
        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
            giftCardService,
            paymentServiceMock.Object,
            NullLogger.Instance,
            invoice.Id,
            tracker,
            CancellationToken.None);

        _fixture.DbContext.ChangeTracker.Clear();
        var restoredCard = await giftCardService.GetGiftCardAsync(card.Id);
        restoredCard!.CurrentBalance.ShouldBe(30m);
        restoredCard.Status.ShouldBe(GiftCardStatus.Active);
    }
}
