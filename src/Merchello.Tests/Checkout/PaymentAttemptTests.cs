using System.Net;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Once nobody knows what became of a payment, that stays so until the gateway says what became of that very payment.
/// </summary>
[Collection("Integration Tests")]
public class PaymentAttemptTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly FakeStripeApi _stripe = new();
    private readonly SavedCardTestDriver _savedCards;

    public PaymentAttemptTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
        _savedCards = new SavedCardTestDriver(fixture, _shopper, _stripe.CreateProviderAsync().GetAwaiter().GetResult());
    }

    private static string NewKey() => $"pay_{Guid.NewGuid():N}";

    /// <summary>New cards go to the stand-in of <see cref="CheckoutPaymentTestDriver"/>, not to the saved cards' Stripe.</summary>
    private void UseCardFormGateway() => _fixture.PaymentProviderManagerMock
        .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new RegisteredPaymentProvider(
            _shopper.Gateway.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));

    /// <summary>
    /// The first charge went through but its answer was lost. Stripe then throttles the retry, or refuses the API key for a
    /// moment. That says nothing about the first charge, so it is no decline: the page would drop the key.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_error")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_request_error")]
    public async Task RetryIsRefused_IsNoDecline_AndTheShopperIsNotChargedTwice(HttpStatusCode status, string type)
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        first.Status.ShouldBe("unconfirmed", first.ErrorMessage);
        _stripe.LosesAnswers = false;
        await _savedCards.EndTheWaitAsync(first.InvoiceId);

        _stripe.Refusal = (status, type);
        var throttled = await _savedCards.PayAsync(card, key);
        _stripe.Refusal = null;

        // What payment-attempts.ts does: a plain failure drops the key, anything else keeps it
        var keepsKey = throttled.Status is "unconfirmed" or "notCharged";
        await _savedCards.PayAsync(card, keepsKey ? key : NewKey());

        _stripe.Charges.Count().ShouldBe(1, $"answer to the throttled retry: status '{throttled.Status}', '{throttled.ErrorMessage}'");
    }

    /// <summary>The same without any waiting: the shopper clicks "Pay" three times.</summary>
    [Fact]
    public async Task ImmediateRetryIsRefused_TheShopperIsNotChargedTwice()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        (await _savedCards.PayAsync(card, key)).Status.ShouldBe("unconfirmed");
        _stripe.LosesAnswers = false;

        _stripe.Refusal = (HttpStatusCode.TooManyRequests, "rate_limit_error");
        var throttled = await _savedCards.PayAsync(card, key);
        _stripe.Refusal = null;
        var keepsKey = throttled.Status is "unconfirmed" or "notCharged";
        var third = await _savedCards.PayAsync(card, keepsKey ? key : NewKey());

        _stripe.Charges.Count().ShouldBe(1, $"throttled: '{throttled.Status}' '{throttled.ErrorMessage}'; third: {third.Success} '{third.Status}' '{third.ErrorMessage}'");
    }

    /// <summary>
    /// The shopper pays another way after the warning. A retry that Stripe refused was no chance to name the payment, so
    /// the key is still needed. After two of those the shopper may start again, or an order could never be paid.
    /// </summary>
    [Fact]
    public async Task RetryIsRefused_DoesNotCountAsAskingTheGateway()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;

        _stripe.Refusal = (HttpStatusCode.TooManyRequests, "rate_limit_error");
        await GiveUpWaitingAsync();
        await _savedCards.PayAsync(card, key);
        (await GiveUpWaitingAsync()).ShouldBe([key]);
        await _savedCards.PayAsync(card, key);
        (await GiveUpWaitingAsync()).ShouldBe([]);
        _stripe.Refusal = null;
        _stripe.Charges.Count().ShouldBe(1);

        async Task<List<string>?> GiveUpWaitingAsync()
        {
            await _savedCards.LetTimePassAsync(first.InvoiceId, TimeSpan.FromMinutes(20));
            return (await _shopper.Holds.ReleasePaymentHoldAsync()).OpenPaymentKeys;
        }
    }

    /// <summary>Control: without the throttled answer the same flow charges once.</summary>
    [Fact]
    public async Task Control_RetryWithoutRefusal_ChargesOnce()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        await _savedCards.EndTheWaitAsync(first.InvoiceId);

        (await _savedCards.PayAsync(card, key)).Success.ShouldBeTrue();
        _stripe.Charges.Count().ShouldBe(1);
    }

    /// <summary>
    /// A pending payment keeps its key in the browser. Stripe repeats the stored answer for a known key, so once the
    /// payment has failed, every later try for this order still reads "processing".
    /// </summary>
    [Fact]
    public async Task PendingPaymentHasFailed_TheNextTryWithItsKeyIsNotPendingAgain()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.NextStatus = "processing";
        var first = await _savedCards.PayAsync(card, key);
        first.Status.ShouldBe("pending", first.ErrorMessage);

        var intent = _stripe.PaymentIntents.ShouldHaveSingleItem();
        intent["status"] = "requires_payment_method";
        await _shopper.Payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            InvoiceId = first.InvoiceId,
            ProviderAlias = SavedCardTestDriver.ProviderAlias,
            TransactionId = intent["id"]!.GetValue<string>()
        });
        _fixture.DbContext.ChangeTracker.Clear();
        _stripe.NextStatus = "succeeded";

        var second = await _savedCards.PayAsync(card, key);

        second.Status.ShouldNotBe("pending", "the payment behind this key has already failed");
    }

    /// <summary>
    /// Staff were told to check Stripe, found the payment there and refunded it. The shopper then retries on the same invoice.
    /// </summary>
    [Fact]
    public async Task FirstPaymentWasRefundedAtStripe_ARetryOnTheSameInvoiceIsNotPaid()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        await _savedCards.EndTheWaitAsync(first.InvoiceId);
        _stripe.PaymentIntents[0]["latest_charge"] = new JsonObject
        {
            ["id"] = "ch_1",
            ["object"] = "charge",
            ["refunded"] = true,
            ["amount_refunded"] = 10000
        };

        var retry = await _savedCards.PayAsync(card, key);

        retry.Success.ShouldBeFalse("all the money was given back");
    }

    /// <summary>
    /// As UnsettledSavedCardTests.Retry_TheWebhookRecordsTheFirstPaymentAtTheSameMoment, but the next try uses the key
    /// the page really has. A 500 makes the page keep it.
    /// </summary>
    [Fact]
    public async Task WebhookRecordedTheFirstPaymentAtTheSameMoment_TheNextTryWithTheSameKeyFindsTheOrderPaid()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        await _shopper.SaveAddressAsync("SW1A 2AA");
        await _savedCards.EndTheWaitAsync(first.InvoiceId);
        _stripe.OnLookup = async () =>
        {
            _stripe.OnLookup = null;
            (await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = first.InvoiceId,
                ProviderAlias = SavedCardTestDriver.ProviderAlias,
                TransactionId = _stripe.PaymentIntents[0]["id"]!.GetValue<string>(),
                Amount = 100m
            })).Success.ShouldBeTrue();
        };
        (await _savedCards.PayAsync(card, key)).Status.ShouldBe("unconfirmed");

        for (var i = 0; i < 3; i++)
        {
            var next = await _savedCards.PayAsync(card, key);
            if (next.Success)
            {
                next.InvoiceId.ShouldBe(first.InvoiceId);
                return;
            }
        }

        throw new ShouldAssertException("The order is paid, but every later try with this key says that the payment is unconfirmed.");
    }

    /// <summary>
    /// The shopper confirmed 3D Secure in the browser, which took the money. The webhook is faster than the page.
    /// </summary>
    [Fact]
    public async Task SavedCard3ds_WebhookIsFasterThanThePage_IsNotAnError()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.NextStatus = "requires_action";
        var first = await _savedCards.PayAsync(card, key);
        first.Status.ShouldBe("requiresAction", first.ErrorMessage);
        var intent = _stripe.PaymentIntents.ShouldHaveSingleItem();
        intent["status"] = "succeeded";
        intent["amount_received"] = intent["amount"]!.GetValue<long>();
        (await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = first.InvoiceId,
            ProviderAlias = SavedCardTestDriver.ProviderAlias,
            TransactionId = intent["id"]!.GetValue<string>(),
            WebhookEventId = "evt_1",
            Amount = 100m
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var confirm = await _savedCards.ConfirmAsync(card, $"{key}-3ds", first.InvoiceId, intent["id"]!.GetValue<string>());

        confirm.Success.ShouldBeTrue(confirm.ErrorMessage);
    }

    /// <summary>
    /// The page must not guess when a key is over: the server says so with the answer and with the hold.
    /// </summary>
    [Fact]
    public async Task ThePageIsTold_WhichKeysAPaymentStillNeeds()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        first.IsPaymentAttemptOver.ShouldBeFalse();
        (await _shopper.Holds.GetPaymentHoldAsync()).OpenPaymentKeys.ShouldBe([key]);
        await _savedCards.LetTimePassAsync(first.InvoiceId, TimeSpan.FromMinutes(20));
        // The gateway was asked once, so it gets one more chance to name the payment
        (await _shopper.Holds.ReleasePaymentHoldAsync()).OpenPaymentKeys.ShouldBe([key]);

        _stripe.PaymentIntents[0]["status"] = "requires_payment_method";
        var declined = await _savedCards.PayAsync(card, key);

        declined.Status.ShouldBeNull(declined.ErrorMessage);
        declined.IsPaymentAttemptOver.ShouldBeTrue();
        (await _shopper.Holds.GetPaymentHoldAsync()).OpenPaymentKeys.ShouldBe([]);
        (await _savedCards.PayAsync(card, NewKey())).Success.ShouldBeTrue();
        _stripe.Charges.Count().ShouldBe(1);
    }

    /// <summary>The gateway had to confirm the payment and never did. Asking again would only repeat "processing".</summary>
    [Fact]
    public async Task PendingPaymentIsGivenUp_ItsKeyIsReleased()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.NextStatus = "processing";
        var first = await _savedCards.PayAsync(card, key);
        await _savedCards.LetTimePassAsync(first.InvoiceId, TimeSpan.FromMinutes(20));

        (await _shopper.Holds.ReleasePaymentHoldAsync()).OpenPaymentKeys.ShouldBe([]);
    }

    /// <summary>
    /// The bank gave part of the money back before the shop knew about the payment. Both are recorded.
    /// </summary>
    [Fact]
    public async Task FirstPaymentWasPartlyRefundedAtStripe_BothAreRecorded()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        await _savedCards.EndTheWaitAsync(first.InvoiceId);
        _stripe.Refund(_stripe.PaymentIntents[0], 3000);

        var retry = await _savedCards.PayAsync(card, key);

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        var payments = (await _shopper.LoadAsync(first.InvoiceId)).Payments!;
        payments.Where(p => p.PaymentType == PaymentType.Payment).ShouldHaveSingleItem().Amount.ShouldBe(100m);
        Math.Abs(payments.Where(p => p.PaymentType != PaymentType.Payment).ShouldHaveSingleItem().Amount).ShouldBe(30m);
    }

    /// <summary>
    /// 3D Secure of the first tab is still open when the second tab pays. It must not be able to charge afterwards.
    /// </summary>
    [Fact]
    public async Task OpenChallengeOfAnotherTab_IsClosedBeforeTheNextPayment()
    {
        var card = await _savedCards.StartAsync();
        _stripe.NextStatus = "requires_action";
        (await _savedCards.PayAsync(card, NewKey())).Status.ShouldBe("requiresAction");
        _stripe.NextStatus = "succeeded";

        (await _savedCards.PayAsync(card, NewKey())).Success.ShouldBeTrue();

        _stripe.PaymentIntents.Select(p => p["status"]!.GetValue<string>()).ShouldBe(["canceled", "succeeded"]);
    }

    /// <summary>An event that only names the key ends the attempt, though its answer never told us the gateway's ID.</summary>
    [Fact]
    public async Task FailureEventNamesTheKey_TheUnclearPaymentIsOver()
    {
        var card = await _savedCards.StartAsync();
        var key = NewKey();
        _stripe.LosesAnswers = true;
        _stripe.HidesObjects = true;
        var first = await _savedCards.PayAsync(card, key);
        _stripe.LosesAnswers = false;
        first.Status.ShouldBe("unconfirmed");
        _stripe.PaymentIntents[0]["status"] = "requires_payment_method";

        await _shopper.Payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            InvoiceId = first.InvoiceId,
            ProviderAlias = SavedCardTestDriver.ProviderAlias,
            TransactionId = _stripe.PaymentIntents[0]["id"]!.GetValue<string>(),
            IdempotencyKey = key
        });
        _fixture.DbContext.ChangeTracker.Clear();

        (await _shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeFalse();
        (await _savedCards.PayAsync(card, NewKey())).Success.ShouldBeTrue();
        _stripe.Charges.Count().ShouldBe(1);
    }

    /// <summary>
    /// Another server has its own locks in memory. Here the second request runs inside the first, which holds those locks,
    /// so only the database can stop it.
    /// </summary>
    [Fact]
    public async Task AnotherServerPaysAtTheSameMoment_OnlyOneReachesTheGateway()
    {
        await _shopper.StartCheckoutAsync();
        UseCardFormGateway();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        var calls = 0;
        ProcessPaymentResultDto? second = null;
        _shopper.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest request, CancellationToken _) =>
            {
                calls++;
                if (calls == 1)
                {
                    second = await PayAsync("server-2");
                }

                return PaymentResult.Completed($"txn_{calls}", request.Amount!.Value);
            });

        var first = await PayAsync("server-1");

        first.Success.ShouldBeTrue(first.ErrorMessage);
        second.ShouldNotBeNull().Success.ShouldBeFalse();
        calls.ShouldBe(1);

        async Task<ProcessPaymentResultDto> PayAsync(string server) =>
            (await _shopper.Orchestration.ProcessPaymentAsync(new ProcessPaymentDto
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "stripe",
                MethodAlias = "cards",
                PaymentMethodToken = $"tok_{server}",
                IdempotencyKey = $"{server}-{invoice.Id:N}"
            })).Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }

    /// <summary>
    /// An invoice paid by its own link has no basket, so no basket lock. Two tabs pay by card at the same moment and the
    /// first gets no clear answer.
    /// </summary>
    [Fact]
    public async Task InvoiceWithoutBasket_TwoTabs_TheSecondWaitsForTheUnclearFirst()
    {
        await _shopper.StartCheckoutAsync();
        UseCardFormGateway();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).BasketId = null;
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var calls = 0;
        var firstIsCharging = new TaskCompletionSource();
        var gatewayAnswers = new TaskCompletionSource();
        _shopper.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest request, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                {
                    return PaymentResult.Completed("txn_2", request.Amount!.Value);
                }

                firstIsCharging.SetResult();
                await gatewayAnswers.Task;
                return PaymentResult.TransientFailure("No answer");
            });

        var tab1 = Task.Run(() => PayAsync("tab-1"));
        await firstIsCharging.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var tab2 = Task.Run(() => PayAsync("tab-2"));
        await Task.Delay(1500);
        gatewayAnswers.SetResult();
        var first = await tab1;
        var second = await tab2;

        first.Status.ShouldBe("unconfirmed", first.ErrorMessage);
        calls.ShouldBe(1, $"tab 2: success={second.Success}, '{second.ErrorMessage}'");

        async Task<ProcessPaymentResultDto> PayAsync(string tab) =>
            (await _shopper.Orchestration.ProcessPaymentAsync(new ProcessPaymentDto
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "stripe",
                MethodAlias = "cards",
                PaymentMethodToken = $"tok_{tab}",
                IdempotencyKey = $"{tab}-{invoice.Id:N}"
            })).Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }
}
