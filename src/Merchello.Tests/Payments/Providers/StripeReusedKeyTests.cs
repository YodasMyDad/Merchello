using System.Text.Json.Nodes;
using Merchello.Core.Payments.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Stripe refuses a key that was first used with other details. That says the first request reached Stripe, so it may
/// have charged. See https://docs.stripe.com/error-low-level#content-errors
/// </summary>
public class StripeReusedKeyTests
{
    private readonly FakeStripeApi _stripe = new();

    [Fact]
    public async Task SavedCard_KeyUsedWithOtherDetails_IsAnUnknownOutcomeWhenTheFirstPaymentCannotBeFound()
    {
        var provider = await _stripe.CreateProviderAsync();
        (await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()))).Success.ShouldBeTrue();
        _stripe.HidesObjects = true;

        var retry = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));

        retry.Success.ShouldBeFalse();
        retry.IsTransientFailure.ShouldBeTrue(retry.ErrorMessage);
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("succeeded", PaymentResultStatus.Completed)]
    [InlineData("requires_capture", PaymentResultStatus.Authorized)]
    [InlineData("processing", PaymentResultStatus.Pending)]
    public async Task SavedCard_KeyUsedWithOtherDetails_FindsTheFirstPayment(string status, PaymentResultStatus expected)
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = status;
        var first = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));
        var newInvoiceId = Guid.NewGuid();

        var retry = await provider.ChargeVaultedMethodAsync(Charge("key", newInvoiceId));

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        retry.Status.ShouldBe(expected);
        retry.TransactionId.ShouldBe(first.TransactionId);
        retry.Amount.ShouldBe(25m);
        // Later webhooks about this payment name the invoice it now belongs to
        _stripe.PaymentIntents.ShouldHaveSingleItem()["metadata"]!["invoiceId"]!.GetValue<string>().ShouldBe(newInvoiceId.ToString());
    }

    [Theory]
    [InlineData("requires_payment_method")]
    [InlineData("canceled")]
    [InlineData("requires_action")] // Never confirmed by the shopper. It is cancelled first, so it cannot charge later
    public async Task SavedCard_FirstPaymentTookNoMoney_IsADecline(string status)
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = status;
        await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));

        var retry = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));

        retry.Success.ShouldBeFalse();
        retry.IsTransientFailure.ShouldBeFalse();
        retry.Status.ShouldBe(PaymentResultStatus.Failed);
        _stripe.PaymentIntents.ShouldHaveSingleItem()["status"]!.GetValue<string>().ShouldNotBe("requires_action");
    }

    [Theory]
    [InlineData(true, 2500, false)] // Staff gave all the money back, so this order is not paid
    [InlineData(false, 500, true)]
    public async Task SavedCard_FirstPaymentWasRefundedAtStripe_IsNotTakenAsPaid(bool isRefunded, int amountRefunded, bool isUnknown)
    {
        var provider = await _stripe.CreateProviderAsync();
        await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));
        _stripe.PaymentIntents[0]["latest_charge"] = new JsonObject
        {
            ["id"] = "ch_1",
            ["object"] = "charge",
            ["refunded"] = isRefunded,
            ["amount_refunded"] = amountRefunded
        };

        var retry = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));

        retry.Success.ShouldBeFalse();
        retry.IsTransientFailure.ShouldBe(isUnknown);
    }

    /// <summary>
    /// The first request came from a version that did not send the key in the metadata, so Stripe refuses the key for the
    /// request of this version, and the payment cannot be found by its key.
    /// </summary>
    [Theory]
    [InlineData("succeeded", PaymentResultStatus.Completed)]
    [InlineData("processing", PaymentResultStatus.Pending)]
    public async Task SavedCard_FirstRequestWasSentBeforeTheUpgrade_FindsThePayment(string status, PaymentResultStatus expected)
    {
        var provider = await _stripe.CreateProviderAsync();
        var request = Charge("key", Guid.NewGuid());
        _stripe.NextStatus = status;
        _stripe.SentWithoutKeyMetadata = true;
        var first = await provider.ChargeVaultedMethodAsync(request);
        _stripe.SentWithoutKeyMetadata = false;

        var retry = await provider.ChargeVaultedMethodAsync(request);

        retry.Status.ShouldBe(expected, retry.ErrorMessage);
        retry.TransactionId.ShouldBe(first.TransactionId);
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    /// <summary>
    /// Stripe repeats "succeeded" for a known key, whatever has happened to the payment since.
    /// </summary>
    [Fact]
    public async Task SavedCard_RepeatedAnswer_IsNotPaidOnceAllMoneyWasGivenBack()
    {
        var provider = await _stripe.CreateProviderAsync();
        var request = Charge("key", Guid.NewGuid());
        await provider.ChargeVaultedMethodAsync(request);
        _stripe.Refund(_stripe.PaymentIntents[0], 2500);

        var retry = await provider.ChargeVaultedMethodAsync(request);

        retry.Success.ShouldBeFalse();
        retry.IsDefinitive.ShouldBeTrue();
        retry.Refunds.ShouldNotBeNull().ShouldHaveSingleItem().Amount.ShouldBe(25m);
    }

    [Fact]
    public async Task SavedCard_RepeatedAnswer_ReportsWhatWasGivenBackInPart()
    {
        var provider = await _stripe.CreateProviderAsync();
        var request = Charge("key", Guid.NewGuid());
        await provider.ChargeVaultedMethodAsync(request);
        var refund = _stripe.Refund(_stripe.PaymentIntents[0], 500);

        var retry = await provider.ChargeVaultedMethodAsync(request);

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        retry.Amount.ShouldBe(25m);
        var reported = retry.Refunds.ShouldNotBeNull().ShouldHaveSingleItem();
        reported.Amount.ShouldBe(5m);
        reported.TransactionId.ShouldBe(refund["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task SavedCard_RepeatedAnswer_IsForStaffWhenThePaymentIsDisputed()
    {
        var provider = await _stripe.CreateProviderAsync();
        var request = Charge("key", Guid.NewGuid());
        await provider.ChargeVaultedMethodAsync(request);
        _stripe.PaymentIntents[0]["latest_charge"] = new JsonObject
        {
            ["id"] = "ch_1",
            ["object"] = "charge",
            ["disputed"] = true
        };

        var retry = await provider.ChargeVaultedMethodAsync(request);

        retry.Success.ShouldBeFalse();
        retry.IsTransientFailure.ShouldBeTrue();
        retry.NeedsSettlement.ShouldBeTrue();
    }

    [Theory]
    [InlineData("succeeded", "canceled")]
    [InlineData("requires_capture", "canceled")]
    [InlineData("processing", "requires_payment_method")]
    public async Task SavedCard_RepeatedAnswer_IsADeclineOnceThePaymentHasEndedWithoutMoney(string then, string now)
    {
        var provider = await _stripe.CreateProviderAsync();
        var request = Charge("key", Guid.NewGuid());
        _stripe.NextStatus = then;
        await provider.ChargeVaultedMethodAsync(request);
        _stripe.PaymentIntents[0]["status"] = now;

        var retry = await provider.ChargeVaultedMethodAsync(request);

        retry.Success.ShouldBeFalse();
        retry.IsDefinitive.ShouldBeTrue(retry.ErrorMessage);
    }

    [Theory]
    [InlineData("succeeded", true)]
    [InlineData("requires_payment_method", false)] // Stripe may still be repairing it, so this proves nothing yet
    public async Task SavedCard_StripeKeepsRepeatingAServerError_LooksTheFirstPaymentUp(string status, bool isPaid)
    {
        var provider = await _stripe.CreateProviderAsync();
        var invoiceId = Guid.NewGuid();
        _stripe.NextStatus = status;
        _stripe.FailsAfterTheWork = true;

        var result = await provider.ChargeVaultedMethodAsync(Charge("key", invoiceId));

        result.Success.ShouldBe(isPaid);
        result.IsTransientFailure.ShouldBe(!isPaid);
        result.NeedsSettlement.ShouldBeFalse();
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SavedCard_FirstPaymentWasForAnotherAmount_IsAnUnknownOutcomeThatNamesThePayment()
    {
        var provider = await _stripe.CreateProviderAsync();
        var first = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid(), amount: 20m));

        var retry = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));

        retry.IsTransientFailure.ShouldBeTrue();
        retry.GatewayReference.ShouldBe(first.TransactionId);
    }

    [Fact]
    public async Task SavedCard_AnotherPaymentOfTheCustomer_IsNotTakenForTheFirstOne()
    {
        var provider = await _stripe.CreateProviderAsync();
        await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));
        _stripe.PaymentIntents.Clear();
        await provider.ChargeVaultedMethodAsync(Charge("other-key", Guid.NewGuid()));

        (await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()))).IsTransientFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task SavedCard_KeyIsInUseByAnotherRequest_IsAnUnknownOutcome()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.IsKeyInUse = true;

        (await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()))).IsTransientFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Capture_AnswerWasLost_IsLookedUpBeforeStaffAreToldAnything()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "requires_capture";
        var payment = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));
        _stripe.LosesAnswers = true;

        var capture = await provider.CapturePaymentAsync(payment.TransactionId!, 10m, "USD");

        capture.Success.ShouldBeTrue(capture.ErrorMessage);
        capture.AmountCaptured.ShouldBe(10m);
    }

    [Fact]
    public async Task Capture_KeyIsInUseAndNothingIsCaptured_TellsStaffToCheckStripe()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "requires_capture";
        var payment = await provider.ChargeVaultedMethodAsync(Charge("key", Guid.NewGuid()));
        _stripe.IsKeyInUse = true;

        var capture = await provider.CapturePaymentAsync(payment.TransactionId!, 10m, "USD");

        capture.Success.ShouldBeFalse();
        capture.ErrorMessage.ShouldNotBeNull().ShouldContain("Check the payment in Stripe before you try again");
    }

    [Fact]
    public async Task Refund_KeyUsedWithOtherDetails_FindsTheFirstRefund()
    {
        var provider = await _stripe.CreateProviderAsync();
        var first = await provider.RefundPaymentAsync(Refund("refund-key", "fraud"));

        var retry = await provider.RefundPaymentAsync(Refund("refund-key", "duplicate"));

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        retry.RefundTransactionId.ShouldBe(first.RefundTransactionId);
        retry.AmountRefunded.ShouldBe(10m);
        _stripe.Refunds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Refund_KeyUsedWithOtherDetailsAndNothingFound_TellsStaffToCheckStripe()
    {
        var provider = await _stripe.CreateProviderAsync();
        await provider.RefundPaymentAsync(Refund("refund-key", "fraud"));
        _stripe.HidesObjects = true;

        var retry = await provider.RefundPaymentAsync(Refund("refund-key", "duplicate"));

        retry.Success.ShouldBeFalse();
        retry.ErrorMessage.ShouldNotBeNull().ShouldContain("Check the payment in Stripe before you try again");
    }

    [Fact]
    public async Task Subscription_KeyUsedWithOtherDetails_FindsTheFirstSubscription()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.NextStatus = "active";
        var productId = Guid.NewGuid();
        var first = await provider.CreateSubscriptionAsync(Subscription(productId, "pm_1"));

        var retry = await provider.CreateSubscriptionAsync(Subscription(productId, "pm_2"));

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        retry.ProviderSubscriptionId.ShouldBe(first.ProviderSubscriptionId.ShouldNotBeNull());
        _stripe.Subscriptions.Count.ShouldBe(1);
    }

    private static ChargeVaultedMethodRequest Charge(string key, Guid invoiceId, decimal amount = 25m) => new()
    {
        InvoiceId = invoiceId,
        CustomerId = Guid.NewGuid(),
        ProviderMethodId = "pm_1",
        ProviderCustomerId = "cus_1",
        Amount = amount,
        CurrencyCode = "USD",
        IdempotencyKey = key
    };

    private static RefundRequest Refund(string key, string reason) => new()
    {
        PaymentId = Guid.NewGuid(),
        TransactionId = "pi_1",
        Amount = 10m,
        CurrencyCode = "USD",
        Reason = reason,
        IdempotencyKey = key
    };

    private static CreateProviderSubscriptionRequest Subscription(Guid productId, string paymentMethodId) => new()
    {
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "shopper@example.com",
        ProviderCustomerId = "cus_1",
        ProviderPaymentMethodId = paymentMethodId,
        ProductId = productId,
        PlanName = "Monthly",
        ProviderPlanId = "price_1",
        UnitAmount = 10m,
        CurrencyCode = "USD",
        BillingInterval = BillingInterval.Monthly,
        BillingIntervalCount = 1,
        Metadata = new Dictionary<string, string> { ["idempotencyKey"] = "sub-create-1" }
    };
}
