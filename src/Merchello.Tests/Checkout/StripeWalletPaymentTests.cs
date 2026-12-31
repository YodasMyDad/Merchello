using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Stripe's wallets take the money in the browser. The order exists before that, so the payment is never lost.
/// </summary>
[Collection("Integration Tests")]
public class StripeWalletPaymentTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly FakeStripeApi _stripe = new() { NextStatus = "requires_payment_method" };
    private readonly ExpressCheckoutTestDriver _express;

    public StripeWalletPaymentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _express = new ExpressCheckoutTestDriver(fixture);
        _express.Use(_stripe.CreateProviderAsync().GetAwaiter().GetResult());
    }

    private CheckoutPaymentTestDriver Shopper => _express.Shopper;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserClosesAfterPaying_TheOrderIsStillPaid(bool hasGiftCard)
    {
        await Shopper.StartCheckoutAsync();
        var card = await Shopper.IssueGiftCardAsync(30m);
        if (hasGiftCard)
        {
            await _express.ApplyGiftCardAsync(card);
        }

        var due = hasGiftCard ? 70m : 100m;
        var intent = await _express.CreateIntentAsync(due);
        intent.Success.ShouldBeTrue(intent.ErrorMessage);
        intent.InvoiceId.ShouldNotBeNull();
        (await Shopper.LoadAsync(intent.InvoiceId.Value)).Payments.ShouldBeEmpty();
        Get(intent.PaymentIntentId)["amount"]!.GetValue<long>().ShouldBe((long)(due * 100));
        _stripe.Settle(Get(intent.PaymentIntentId), "succeeded");

        (await _express.DeliverAsync(_stripe.Events[^1])).ShouldBeTrue();

        var order = await Shopper.LoadAsync(intent.InvoiceId.Value);
        order.Payments!.Sum(p => p.Amount).ShouldBe(100m);
        order.Payments!.ShouldContain(p => p.TransactionId == intent.PaymentIntentId && p.Amount == due);
        (await _express.GetBalanceAsync(card)).ShouldBe(hasGiftCard ? 0m : 30m);
        (await Shopper.HasBasketAsync()).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShopperComesBack_TheReturnPageFinishesTheOrder(bool isEventFaster)
    {
        await Shopper.StartCheckoutAsync();
        var intent = await _express.CreateIntentAsync(100m);
        _stripe.Settle(Get(intent.PaymentIntentId), "succeeded");
        if (isEventFaster)
        {
            (await _express.DeliverAsync(_stripe.Events[^1])).ShouldBeTrue();
        }
        else
        {
            // A front end that still sends the payment to /express is sent to the return page as well
            var answer = await _express.PayAsync("stripe", intent.PaymentIntentId!);
            answer.Success.ShouldBeTrue(answer.ErrorMessage);
            answer.RedirectUrl.ShouldNotBeNull().ShouldContain($"return?invoiceId={intent.InvoiceId}&provider=stripe&payment_intent={intent.PaymentIntentId}");
        }

        var back = await Shopper.ReturnAsync(intent.InvoiceId!.Value, intent.PaymentIntentId!);

        back.Success.ShouldBeTrue(back.Message);
        (await Shopper.LoadAsync(intent.InvoiceId.Value)).Payments.ShouldHaveSingleItem().Amount.ShouldBe(100m);
        _stripe.Refunds.ShouldBeEmpty();
    }

    [Fact]
    public async Task ShopperTriesAgain_OnlyTheLastPaymentCanBeConfirmed()
    {
        await Shopper.StartCheckoutAsync();
        var first = await _express.CreateIntentAsync(100m);
        var second = await _express.CreateIntentAsync(100m);

        second.InvoiceId.ShouldBe(first.InvoiceId);
        Get(first.PaymentIntentId)["status"]!.GetValue<string>().ShouldBe("canceled");
        Get(second.PaymentIntentId)["status"]!.GetValue<string>().ShouldBe("requires_payment_method");

        // The first one went through at the same moment
        _stripe.Settle(Get(second.PaymentIntentId), "succeeded");
        (await _express.CreateIntentAsync(100m)).Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BasketBecameDearer_ThereIsNothingToConfirm(bool hasCustomer)
    {
        await Shopper.StartCheckoutAsync();
        await Shopper.ChangeQuantityAsync(2);

        var intent = await _express.CreateIntentAsync(100m, hasCustomer);

        intent.Success.ShouldBeFalse();
        intent.ErrorMessageKey.ShouldBe("checkout.totalChangedPayAgain");
        intent.FormattedTotal.ShouldNotBeNull().ShouldContain("200");
        _stripe.PaymentIntents.ShouldBeEmpty();
        (await _express.CreateIntentAsync(200m, hasCustomer)).Success.ShouldBeTrue();
    }

    /// <summary>
    /// A front end that does not send the shopper's details yet makes the order afterwards. Here that fails, and so does
    /// giving the money back.
    /// </summary>
    [Fact]
    public async Task MoneyCannotBeGivenBack_StaffSeeIt_AndTheShopperIsNotAskedToPayAgain()
    {
        await Shopper.StartCheckoutAsync();
        var gateway = ExpressCheckoutTestDriver.CreateGateway("stripe");
        gateway.Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExpressCheckoutResult.Failed("Another amount.", "amount_mismatch"));
        _express.Use(gateway.Object);
        await Shopper.Sessions.SaveActiveExpressOrderAsync(Shopper.BasketId, "pi_taken", "stripe");

        var answer = await _express.PayAsync("stripe", "pi_taken");

        answer.ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");
        answer.ErrorMessage.ShouldNotBeNull().ShouldNotContain("try again.");
        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();
        (await _express.LoadOrderAsync()).Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("pi_taken"));
        (await Shopper.OpenPaymentFormAsync()).Success.ShouldBeFalse();
    }

    /// <summary>The refusal comes before there is an order, so one is made to hold the note.</summary>
    [Fact]
    public async Task MoneyCannotBeGivenBack_BeforeThereIsAnOrder_StaffSeeIt()
    {
        await Shopper.StartCheckoutAsync();
        var gateway = ExpressCheckoutTestDriver.CreateGateway("stripe");
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]); // Switched off while the wallet was open
        _express.Use(gateway.Object);
        await Shopper.Sessions.SaveActiveExpressOrderAsync(Shopper.BasketId, "pi_taken", "stripe");

        (await _express.PayAsync("stripe", "pi_taken")).ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");

        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();
        (await _express.LoadOrderAsync()).Notes.ShouldContain(n => n.Description!.Contains("pi_taken"));
    }

    [Fact]
    public async Task MoneyIsGivenBack_TheShopperCanPayAtOnce()
    {
        await Shopper.StartCheckoutAsync();
        var gateway = ExpressCheckoutTestDriver.CreateGateway("stripe");
        gateway.Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExpressCheckoutResult.TransientFailure("timeout"));
        gateway.Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefundResult.Successful("re_1", 100m));
        _express.Use(gateway.Object);
        await Shopper.Sessions.SaveActiveExpressOrderAsync(Shopper.BasketId, "pi_taken", "stripe");

        await _express.PayAsync("stripe", "pi_taken");

        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeFalse();
    }

    /// <summary>
    /// The browser paid for an order, but the request that follows fails before that order is found. The payment belongs to the
    /// order, so it is not given back: the return page finishes the order.
    /// </summary>
    [Fact]
    public async Task RequestFailsBeforeTheOrderIsFound_ThePaymentStaysWithItsOrder()
    {
        await Shopper.StartCheckoutAsync();
        var intent = await _express.CreateIntentAsync(100m);
        _stripe.Settle(Get(intent.PaymentIntentId), "succeeded");
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(i => i.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        _express.InvoicesOverride = invoices.Object;
        var answer = await _express.PayAsync("stripe", intent.PaymentIntentId!);
        _express.InvoicesOverride = null;

        answer.Success.ShouldBeFalse();
        _stripe.Refunds.ShouldBeEmpty();
        Get(intent.PaymentIntentId)["status"]!.GetValue<string>().ShouldBe("succeeded");
        var back = await Shopper.ReturnAsync(intent.InvoiceId!.Value, intent.PaymentIntentId!);
        back.Success.ShouldBeTrue(back.Message);
        (await Shopper.LoadAsync(intent.InvoiceId.Value)).Payments.ShouldHaveSingleItem().Amount.ShouldBe(100m);
        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeFalse();
    }

    /// <summary>
    /// The bank declines the card in the first tab. The shopper presses Pay again and is busy with 3D Secure when Stripe's
    /// event about the decline arrives. Then another tab pays.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateNewsOfADecline_DoesNotHideThePaymentThatIsTriedAgain(bool paysWithWallet)
    {
        const string method = "cards-elements";
        await Shopper.StartCheckoutAsync();
        var first = await Shopper.OpenPaymentFormAsync(methodAlias: method);
        (await Shopper.CheckAsync(first, method)).IsCurrent.ShouldBeTrue();
        _stripe.Settle(Get(first.SessionId), "requires_payment_method");
        var declined = _stripe.Events[^1];
        (await Shopper.CheckAsync(first, method)).IsCurrent.ShouldBeTrue();
        (await _express.DeliverAsync(declined)).ShouldBeTrue();

        if (paysWithWallet)
        {
            var wallet = await _express.CreateIntentAsync(100m);
            wallet.Success.ShouldBeTrue(wallet.ErrorMessage);
        }
        else
        {
            var second = await Shopper.OpenPaymentFormAsync(methodAlias: method);
            (await Shopper.CheckAsync(second, method)).IsCurrent.ShouldBeTrue();
        }

        Get(first.SessionId)["status"]!.GetValue<string>().ShouldBe("canceled");
    }

    /// <summary>
    /// A decline ends the try that it is about. When the browser was allowed to pay again since, or in the same second, the
    /// payment is still open.
    /// </summary>
    [Theory]
    [InlineData("payment_intent.payment_failed", -60, true)]
    [InlineData("payment_intent.payment_failed", 0, true)]
    [InlineData("payment_intent.payment_failed", 60, false)]
    [InlineData("payment_intent.canceled", -60, false)]
    public async Task Decline_OnlyEndsTheTryThatItIsAbout(string type, int secondsAfterPress, bool isStillOpen)
    {
        await Shopper.StartCheckoutAsync();
        var intent = await _express.CreateIntentAsync(100m);
        var order = await Shopper.LoadAsync(intent.InvoiceId!.Value);
        var pressedUtc = PaymentAttemptLedger.FindInBrowser(order, "stripe", intent.PaymentIntentId!).ShouldNotBeNull().SentUtc;
        _stripe.Settle(Get(intent.PaymentIntentId), type == "payment_intent.canceled" ? "canceled" : "requires_payment_method");
        _stripe.Events[^1]["created"] = new DateTimeOffset(pressedUtc.AddSeconds(secondsAfterPress), TimeSpan.Zero).ToUnixTimeSeconds();

        (await _express.DeliverAsync(_stripe.Events[^1])).ShouldBeTrue();

        order = await Shopper.LoadAsync(intent.InvoiceId.Value);
        PaymentAttemptLedger.FindInBrowser(order, "stripe", intent.PaymentIntentId!).ShouldNotBeNull().State
            .ShouldBe(isStillOpen ? PaymentAttemptState.NeedsAction : PaymentAttemptState.Failed);
        order.ExtendedData.ContainsKey("LastPaymentFailure").ShouldBe(!isStillOpen);
    }

    /// <summary>
    /// The payment is saved, but telling the shop about the order fails. Stripe sends the event again only when it gets an
    /// error.
    /// </summary>
    [Fact]
    public async Task OrderNotificationsFail_TheRepeatedEventSendsThem()
    {
        await Shopper.StartCheckoutAsync();
        var intent = await _express.CreateIntentAsync(100m);
        _stripe.Settle(Get(intent.PaymentIntentId), "succeeded");
        var isBroken = true;
        var sent = 0;
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<InvoiceSavedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(() => isBroken ? throw new InvalidOperationException("The mail server is down.") : Task.FromResult(sent++));
        IInvoiceService invoices = ActivatorUtilities.CreateInstance<InvoiceService>(_fixture.ServiceProvider, publisher.Object);

        (await _express.DeliverAsync(_stripe.Events[^1], invoices)).ShouldBeFalse();
        (await Shopper.LoadAsync(intent.InvoiceId!.Value)).Payments.ShouldHaveSingleItem();
        isBroken = false;
        (await _express.DeliverAsync(_stripe.Events[^1], invoices)).ShouldBeTrue();
        (await _express.DeliverAsync(_stripe.Events[^1], invoices)).ShouldBeTrue();

        sent.ShouldBe(1);
        (await Shopper.LoadAsync(intent.InvoiceId.Value)).Payments.ShouldHaveSingleItem();
    }

    private JsonObject Get(string? intentId) => _stripe.PaymentIntents.Single(p => p["id"]!.GetValue<string>() == intentId);
}
