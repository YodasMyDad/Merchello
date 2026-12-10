using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Shared.Models;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class GiftCardPaymentProviderTests
{
    private readonly Mock<IGiftCardService> _giftCardServiceMock;
    private readonly GiftCardPaymentProvider _provider;

    public GiftCardPaymentProviderTests()
    {
        _giftCardServiceMock = new Mock<IGiftCardService>();
        _provider = new GiftCardPaymentProvider(_giftCardServiceMock.Object);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithEmptyInvoiceId_SucceedsWithGeneratedSessionId()
    {
        var result = await _provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.Empty,
            MethodAlias = "giftcard",
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.DirectForm);
        result.SessionId.ShouldNotBeNullOrWhiteSpace();
        result.SessionId!.ShouldStartWith("gc-");
        result.SessionId.ShouldNotBe($"gc-{Guid.Empty:N}");
    }

    [Fact]
    public async Task ProcessPaymentAsync_WithEmptyInvoiceId_ReturnsFailureWithoutCallingService()
    {
        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.Empty,
            ProviderAlias = "giftcard",
            Amount = 25m,
            FormData = new Dictionary<string, string>
            {
                ["giftCardCode"] = "GC-SECRET-1234"
            }
        });

        result.Success.ShouldBeFalse();
        _giftCardServiceMock.Verify(
            s => s.RedeemAsync(It.IsAny<RedeemGiftCardParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessPaymentAsync_NeverEmbedsPlaintextGiftCardCodeInTransactionReference_UsesIdempotencyKeyWhenPresent()
    {
        var invoiceId = Guid.NewGuid();
        var giftCardId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        const string secretCode = "GC-SENSITIVE-9999";
        RedeemGiftCardParameters? captured = null;

        _giftCardServiceMock
            .Setup(s => s.RedeemAsync(It.IsAny<RedeemGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RedeemGiftCardParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new GiftCardRedemptionResult
            {
                Success = true,
                AmountRedeemed = 40m,
                RemainingBalance = 10m,
                GiftCard = new GiftCard { Id = giftCardId },
                Transaction = new GiftCardTransaction { Id = txId }
            });

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "giftcard",
            Amount = 40m,
            CurrencyCode = "USD",
            IdempotencyKey = "idem-pay-42",
            FormData = new Dictionary<string, string>
            {
                ["giftCardCode"] = secretCode
            }
        });

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe($"gc:{giftCardId:N}:{txId:N}");
        captured.ShouldNotBeNull();
        captured!.TransactionReference.ShouldBe("gc-pay-idem-pay-42");
        captured.TransactionReference!.ShouldNotContain(secretCode);
    }

    [Fact]
    public async Task ProcessPaymentAsync_WithoutIdempotencyKey_GeneratesOpaqueReferenceWithoutPlaintextCode()
    {
        var invoiceId = Guid.NewGuid();
        var giftCardId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        const string secretCode = "GC-PLAIN-ABCD";
        RedeemGiftCardParameters? captured = null;

        _giftCardServiceMock
            .Setup(s => s.RedeemAsync(It.IsAny<RedeemGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RedeemGiftCardParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new GiftCardRedemptionResult
            {
                Success = true,
                AmountRedeemed = 25m,
                RemainingBalance = 0m,
                GiftCard = new GiftCard { Id = giftCardId },
                Transaction = new GiftCardTransaction { Id = txId }
            });

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "giftcard",
            Amount = 25m,
            FormData = new Dictionary<string, string>
            {
                ["giftCardCode"] = secretCode
            }
        });

        result.Success.ShouldBeTrue();
        captured.ShouldNotBeNull();
        captured!.TransactionReference.ShouldNotBeNullOrWhiteSpace();
        captured.TransactionReference!.ShouldStartWith($"gc-pay-{invoiceId:N}-");
        captured.TransactionReference.ShouldNotContain(secretCode);
    }

    [Fact]
    public async Task RefundPaymentAsync_PassesIdempotentTransactionReferenceAndFallsBackToOriginalAmount()
    {
        var giftCardId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        RefundToGiftCardParameters? captured = null;

        _giftCardServiceMock
            .Setup(s => s.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RefundToGiftCardParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new CrudResult<GiftCard> { ResultObject = new GiftCard { Id = giftCardId } });

        var result = await _provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = paymentId,
            TransactionId = $"gc:{giftCardId:N}:{txId:N}",
            Amount = null,
            OriginalAmount = 55m,
            IdempotencyKey = "refund-retry-99",
            Reason = "Customer return"
        });

        result.Success.ShouldBeTrue();
        result.AmountRefunded.ShouldBe(55m);
        captured.ShouldNotBeNull();
        captured!.GiftCardId.ShouldBe(giftCardId);
        captured.Amount.ShouldBe(55m);
        captured.PaymentId.ShouldBe(paymentId);
        captured.TransactionReference.ShouldBe("gc-ref-refund-retry-99");
    }

    [Fact]
    public async Task RefundPaymentAsync_WithoutIdempotencyKey_LeavesTransactionReferenceNull()
    {
        var giftCardId = Guid.NewGuid();
        RefundToGiftCardParameters? captured = null;

        _giftCardServiceMock
            .Setup(s => s.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RefundToGiftCardParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new CrudResult<GiftCard> { ResultObject = new GiftCard { Id = giftCardId } });

        var result = await _provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = $"gc:{giftCardId:N}:{Guid.NewGuid():N}",
            Amount = 20m
        });

        result.Success.ShouldBeTrue();
        captured.ShouldNotBeNull();
        captured!.TransactionReference.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid-ref")]
    [InlineData("other:00000000000000000000000000000000:abc")]
    public async Task RefundPaymentAsync_WithInvalidTransactionId_ReturnsFailure(string transactionId)
    {
        var result = await _provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = transactionId,
            Amount = 10m
        });

        result.Success.ShouldBeFalse();
        _giftCardServiceMock.Verify(
            s => s.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
