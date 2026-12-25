using System.Net;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Stripe did the work, its answer got lost, and the repeat of the request is refused. The refusal is about the repeat, so
/// nobody may be told that nothing happened.
/// </summary>
public class StripeLostAnswerTests
{
    private static readonly Guid InvoiceId = Guid.NewGuid();

    private readonly FakeStripeApi _stripe = new();
    private int _requests;

    [Fact]
    public async Task Capture_IsLookedUp()
    {
        var provider = await _stripe.CreateProviderAsync();
        var transactionId = await AuthorizeAsync(provider);
        LoseTheNextAnswerAndRefuseTheRepeat();

        var capture = await provider.CapturePaymentAsync(transactionId, 10m, "USD");

        capture.Success.ShouldBeTrue(capture.ErrorMessage);
        capture.AmountCaptured.ShouldBe(10m);
    }

    [Theory]
    [InlineData("refund-key")]
    [InlineData(null)]
    public async Task Refund_IsLookedUp_AndMadeOnce(string? key)
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "succeeded";
        var transactionId = (await provider.ChargeVaultedMethodAsync(Charge())).TransactionId!;
        LoseTheNextAnswerAndRefuseTheRepeat();

        var refund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = transactionId,
            Amount = 10m,
            CurrencyCode = "USD",
            IdempotencyKey = key
        });

        refund.Success.ShouldBeTrue(refund.ErrorMessage);
        refund.RefundTransactionId.ShouldBe(_stripe.Refunds.ShouldHaveSingleItem()["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Subscription_IsLookedUp_AndMadeOnce()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "active";
        LoseTheNextAnswerAndRefuseTheRepeat();

        var subscription = await provider.CreateSubscriptionAsync(new CreateProviderSubscriptionRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "shopper@example.com",
            ProviderCustomerId = "cus_1",
            ProviderPaymentMethodId = "pm_1",
            ProductId = Guid.NewGuid(),
            PlanName = "Monthly",
            ProviderPlanId = "price_1",
            UnitAmount = 10m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Metadata = new Dictionary<string, string> { ["idempotencyKey"] = "sub-create-1" }
        });

        subscription.Success.ShouldBeTrue(subscription.ErrorMessage);
        _stripe.Subscriptions.Count.ShouldBe(1);
    }

    /// <summary>Stripe cannot cancel the same payment twice, so the repeat of a void fails although the payment is cancelled.</summary>
    [Fact]
    public async Task Void_IsLookedUp()
    {
        var provider = await _stripe.CreateProviderAsync();
        var transactionId = await AuthorizeAsync(provider);
        _stripe.OnRequest = () => _stripe.LosesAnswers = ++_requests == 1;

        var cancelled = await provider.VoidPaymentAsync(transactionId);

        cancelled.Success.ShouldBeTrue(cancelled.ErrorMessage);
        _requests.ShouldBeGreaterThan(1);
    }

    /// <summary>A short disturbance needs nobody's attention: the repeat gets the first answer.</summary>
    [Fact]
    public async Task Charge_WhenTheRepeatIsAnswered_IsPaidOnce()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.OnRequest = () => _stripe.LosesAnswers = ++_requests == 1;

        var payment = await provider.ChargeVaultedMethodAsync(Charge());

        payment.Success.ShouldBeTrue(payment.ErrorMessage);
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    /// <summary>The bank's refusal is about the payment itself, so the shopper can use another card at once.</summary>
    [Fact]
    public async Task Charge_WhenTheRepeatSaysDeclined_IsADecline()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "declined";
        _stripe.OnRequest = () => _stripe.LosesAnswers = ++_requests == 1;

        var payment = await provider.ChargeVaultedMethodAsync(Charge());

        payment.Success.ShouldBeFalse();
        payment.IsTransientFailure.ShouldBeFalse(payment.ErrorMessage);
        payment.IsDefinitive.ShouldBeTrue();
    }

    [Fact]
    public async Task PaymentIsMade_ButItsCardCannotBeSaved_IsPaid()
    {
        var provider = await _stripe.CreateProviderAsync();
        var transactionId = (await provider.ChargeVaultedMethodAsync(Charge())).TransactionId!;
        _stripe.PaymentIntents[0]["payment_method"] = "pm_1"; // Stripe has no such card

        var payment = await provider.ProcessPaymentAsync(Return(transactionId, 25m, savesCard: true));

        payment.Success.ShouldBeTrue(payment.ErrorMessage);
        payment.VaultedMethodDetails.ShouldBeNull();
    }

    /// <summary>
    /// The order changed while the shopper paid. The payment does not fit any more, but the money is taken, so a second
    /// payment must wait until staff have looked.
    /// </summary>
    [Theory]
    [InlineData("succeeded", 30, "USD", "amount_mismatch", true)]
    [InlineData("processing", 30, "USD", "amount_mismatch", true)]
    [InlineData("requires_capture", 25, "EUR", "currency_mismatch", true)]
    [InlineData("requires_payment_method", 30, "USD", "amount_mismatch", false)]
    [InlineData("canceled", 25, "EUR", "currency_mismatch", false)]
    public async Task PaymentForAnotherAmount_IsUnclearOnlyWhenMoneyWasTaken(
        string status, int orderTotal, string orderCurrency, string errorCode, bool isUnclear)
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = status;
        await provider.ChargeVaultedMethodAsync(Charge());
        var transactionId = _stripe.PaymentIntents.ShouldHaveSingleItem()["id"]!.GetValue<string>();

        var payment = await provider.ProcessPaymentAsync(Return(transactionId, orderTotal, orderCurrency));

        payment.Success.ShouldBeFalse();
        payment.ErrorCode.ShouldBe(errorCode);
        payment.IsTransientFailure.ShouldBe(isUnclear);
        payment.TransactionId.ShouldBe(isUnclear ? transactionId : null);
    }

    private async Task<string> AuthorizeAsync(StripePaymentProvider provider)
    {
        _stripe.NextStatus = "requires_capture";
        return (await provider.ChargeVaultedMethodAsync(Charge())).TransactionId!;
    }

    private void LoseTheNextAnswerAndRefuseTheRepeat() => _stripe.OnRequest = () =>
    {
        _requests++;
        _stripe.LosesAnswers = _requests == 1;
        _stripe.Refusal = _requests == 2 ? (HttpStatusCode.TooManyRequests, "rate_limit_error") : null;
    };

    private static ProcessPaymentRequest Return(string transactionId, decimal amount, string currency = "USD", bool savesCard = false) => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "stripe",
        SessionId = transactionId,
        Amount = amount,
        CurrencyCode = currency,
        SavePaymentMethod = savesCard,
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "shopper@example.com"
    };

    private static ChargeVaultedMethodRequest Charge() => new()
    {
        InvoiceId = InvoiceId,
        CustomerId = Guid.NewGuid(),
        ProviderMethodId = "pm_1",
        ProviderCustomerId = "cus_1",
        Amount = 25m,
        CurrencyCode = "USD",
        IdempotencyKey = "key"
    };
}
