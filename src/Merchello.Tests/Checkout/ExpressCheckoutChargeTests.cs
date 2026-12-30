using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A wallet that the server charges, as with Braintree, WorldPay and PayPal: never twice, never more than the wallet showed,
/// and never without a trace.
/// </summary>
[Collection("Integration Tests")]
public class ExpressCheckoutChargeTests : IClassFixture<ServiceTestFixture>
{
    private const string Alias = "braintree";
    private const string AccountEmail = "account@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly ExpressCheckoutTestDriver _express;
    private readonly Mock<IPaymentProvider> _gateway = ExpressCheckoutTestDriver.CreateGateway(Alias);
    private readonly List<ExpressCheckoutRequest> _requests = [];

    public ExpressCheckoutChargeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _express = new ExpressCheckoutTestDriver(fixture);
        _express.Use(_gateway.Object);
    }

    private CheckoutPaymentTestDriver Shopper => _express.Shopper;

    private void Answers(Mock<IPaymentProvider> gateway, Func<ExpressCheckoutRequest, ExpressCheckoutResult> answer) => gateway
        .Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync((ExpressCheckoutRequest request, CancellationToken _) =>
        {
            _requests.Add(request);
            return answer(request);
        });

    /// <summary>
    /// Some wallets take the money in the browser. Staff can switch the provider off in the seconds before the order.
    /// </summary>
    [Fact]
    public async Task PaidInTheBrowser_ProviderWasSwitchedOff_TheMoneyGoesBack()
    {
        var stripe = ExpressCheckoutTestDriver.CreateGateway("stripe");
        stripe.Setup(p => p.VoidPaymentAsync("pi_paid", It.IsAny<CancellationToken>())).ReturnsAsync(PaymentVoidResult.Successful("pi_paid"));
        _express.Use(stripe.Object);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredPaymentProvider?)null);
        await Shopper.StartCheckoutAsync();
        await Shopper.Sessions.SaveActiveExpressOrderAsync(Shopper.BasketId, "pi_paid", "stripe");

        var answer = await _express.PayAsync("stripe", "pi_paid");

        answer.Success.ShouldBeFalse();
        answer.ErrorMessage!.ShouldContain("is not available");
        stripe.Verify(p => p.VoidPaymentAsync("pi_paid", It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The basket is still priced for another country than the wallet delivers to. That refuses an order to the shopper, but
    /// staff need one to see the money.
    /// </summary>
    [Fact]
    public async Task PaidInTheBrowser_ForAnotherCountry_AndNotGivenBack_StaffStillSeeIt()
    {
        _express.Use(ExpressCheckoutTestDriver.CreateGateway("stripe").Object);
        await Shopper.StartCheckoutAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var basket = await db.Baskets.SingleAsync(b => b.Id == Shopper.BasketId);
            basket.ShippingAddress.CountryCode = "US";
            db.Entry(basket).State = EntityState.Modified;
            await db.SaveChangesAsync();
        }

        await Shopper.Sessions.SaveActiveExpressOrderAsync(Shopper.BasketId, "pi_paid", "stripe");
        Mock.Get(_fixture.GetService<IStorefrontContextService>())
            .Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The exchange rates cannot be read."));
        try
        {
            (await _express.PayAsync("stripe", "pi_paid")).ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");
        }
        finally
        {
            _express.ForgetCurrency();
        }

        var order = await _express.LoadOrderAsync();
        order.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("pi_paid"));
        order.ShippingAddress.CountryCode.ShouldBe("GB");
        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();
    }

    /// <summary>
    /// The first answer got lost. The gateway only recognises the second request by its key, and by the same order number.
    /// </summary>
    [Fact]
    public async Task LostAnswer_TheRetryAsksAboutTheSamePayment()
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => _requests.Count == 1 ? ExpressCheckoutResult.TransientFailure("timeout") : ExpressCheckoutResult.Completed("txn_1", r.Amount));

        var lost = await _express.PayAsync(Alias, "nonce_1");
        lost.ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");
        lost.Status.ShouldBe("unconfirmed"); // What the page looks at, to not call it a failed payment
        (await _express.PayAsync(Alias, "nonce_1")).Success.ShouldBeTrue();

        _requests[0].ProviderData!["idempotencyKey"].ShouldNotBeNullOrWhiteSpace();
        _requests[1].ProviderData!["idempotencyKey"].ShouldBe(_requests[0].ProviderData!["idempotencyKey"]);
        _requests[1].ProviderData!["invoiceId"].ShouldBe(_requests[0].ProviderData!["invoiceId"]);
        (await _express.LoadOrderAsync()).Payments.ShouldHaveSingleItem().TransactionId.ShouldBe("txn_1");
    }

    /// <summary>Another wallet approval while nobody knows what became of the first would be a second charge.</summary>
    [Fact]
    public async Task LostAnswer_AnotherApprovalIsNotCharged()
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, _ => ExpressCheckoutResult.TransientFailure("timeout"));

        await _express.PayAsync(Alias, "nonce_1");
        (await _express.PayAsync(Alias, "nonce_2")).Success.ShouldBeFalse();

        _requests.Count.ShouldBe(1);
    }

    /// <summary>PayPal and Braintree repeat a refusal for its key, so with the old key the shopper could never pay.</summary>
    [Fact]
    public async Task Refused_TheNextTryIsANewPayment()
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => _requests.Count == 1 ? ExpressCheckoutResult.Failed("Declined.") : ExpressCheckoutResult.Completed("txn_1", r.Amount));

        (await _express.PayAsync(Alias, "order_1")).ErrorMessage.ShouldBe("Declined.");
        (await _express.PayAsync(Alias, "order_1")).Success.ShouldBeTrue();

        _requests[1].ProviderData!["idempotencyKey"].ShouldNotBe(_requests[0].ProviderData!["idempotencyKey"]);
    }

    [Fact]
    public async Task ThePageCannotChooseTheKey()
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));

        await _express.PayAsync(Alias, "nonce_1", providerData: new() { ["idempotencyKey"] = "mine", ["deviceData"] = "device" });

        _requests[0].ProviderData!["idempotencyKey"].ShouldNotBe("mine");
        _requests[0].ProviderData!["deviceData"].ShouldBe("device");
    }

    [Theory]
    [InlineData(Alias, null, "order {0}")]
    [InlineData("worldpay", "wp-ref-7", "reference wp-ref-7")]
    [InlineData("paypal", null, "reference token_1")]
    public async Task LostAnswer_StaffCanFindThePaymentAtTheGateway(string alias, string? reference, string expected)
    {
        await Shopper.StartCheckoutAsync();
        var gateway = ExpressCheckoutTestDriver.CreateGateway(alias);
        _express.Use(gateway.Object);
        Answers(gateway, _ => new ExpressCheckoutResult
        {
            Status = PaymentResultStatus.Failed,
            IsTransientFailure = true,
            ErrorMessage = "timeout",
            GatewayReference = reference
        });

        await _express.PayAsync(alias, "token_1");

        var order = await _express.LoadOrderAsync();
        order.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains(string.Format(expected, order.Id)));
        if (alias != "paypal")
        {
            order.Notes.ShouldNotContain(n => n.Description!.Contains("token_1"), "a wallet token is a secret");
        }
    }

    /// <summary>The shopper adds an item in another tab while the wallet is open.</summary>
    [Fact]
    public async Task BasketBecameDearer_TheWalletIsNotCharged_UntilTheShopperKnows()
    {
        await Shopper.StartCheckoutAsync();
        var card = await Shopper.IssueGiftCardAsync(30m);
        await _express.ApplyGiftCardAsync(card);
        await Shopper.ChangeQuantityAsync(2);
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));

        var refused = await _express.PayAsync(Alias, "nonce_1", approvedTotal: 70m);

        refused.Success.ShouldBeFalse();
        refused.ErrorMessageKey.ShouldBe("checkout.totalChangedPayAgain");
        refused.FormattedTotal.ShouldNotBeNull().ShouldContain("170");
        refused.ErrorMessage.ShouldNotBeNull().ShouldContain(refused.FormattedTotal);
        refused.Total.ShouldBe(170m);
        refused.Currency.ShouldBe("USD");
        _requests.ShouldBeEmpty();
        (await _express.GetBalanceAsync(card)).ShouldBe(30m);
        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeFalse();

        // The same press again, or a wallet in another tab, is not a shopper who read the new total
        foreach (var token in new[] { "nonce_1", "nonce_2" })
        {
            (await _express.PayAsync(Alias, token, approvedTotal: 70m)).ErrorMessageKey.ShouldBe("checkout.totalChangedPayAgain");
        }

        _requests.ShouldBeEmpty();

        (await _express.PayAsync(Alias, "nonce_3", approvedTotal: 170m)).Success.ShouldBeTrue();
        _requests.ShouldHaveSingleItem().Amount.ShouldBe(170m);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(120)] // The wallet still had a fee or delivery that is gone
    public async Task TotalIsNotHigherThanShown_IsCharged(int approved)
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));

        (await _express.PayAsync(Alias, "nonce_1", approved)).Success.ShouldBeTrue();

        _requests.ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    /// <summary>The gateway does not accept the idempotency key, so it could charge a repeated request again.</summary>
    [Fact]
    public async Task SentWithoutKey_StaffSeeItOnTheOrder()
    {
        await Shopper.StartCheckoutAsync();
        _gateway.Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest request, CancellationToken _) =>
            {
                request.WasSentWithoutKey = true;
                return ExpressCheckoutResult.Completed("txn_1", request.Amount);
            });

        (await _express.PayAsync(Alias, "nonce_1")).Success.ShouldBeTrue();

        (await _express.LoadOrderAsync()).Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("charged only once"));
    }

    /// <summary>
    /// A wallet often has another e-mail address than the account. The order of a signed-in shopper belongs to the account,
    /// as with the checkout form.
    /// </summary>
    [Theory]
    [InlineData(true, GuestCheckoutPolicy.AllowGuest, AccountEmail)]
    [InlineData(true, GuestCheckoutPolicy.GuestOnly, CheckoutPaymentTestDriver.Email)]
    [InlineData(false, GuestCheckoutPolicy.AllowGuest, CheckoutPaymentTestDriver.Email)]
    public async Task TheOrderHasTheAddressOfTheAccount_UnlessTheShopperIsAGuest(bool isSignedIn, GuestCheckoutPolicy policy, string expected)
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings { Checkout = new CheckoutSettings { GuestCheckoutPolicy = policy } });
        _express.StoreSettingsOverride = settings.Object;
        _express.Member = isSignedIn ? new MemberIdentityUser { Key = Guid.NewGuid(), Email = AccountEmail, UserName = AccountEmail } : null;

        (await _express.PayAsync(Alias, "nonce_1")).Success.ShouldBeTrue();

        var order = await _express.LoadOrderAsync();
        order.BillingAddress.Email.ShouldBe(expected);
        order.ShippingAddress.Email.ShouldBe(expected);
        _requests.ShouldHaveSingleItem().CustomerData.Email.ShouldBe(expected);
    }

    /// <summary>
    /// The order was made, but the answer never reached the page. The page only knows which gateway it was.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerNeverArrived_TheReturnPageFindsTheOrder_OnlyInThatBrowser(bool isSameBrowser)
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));
        (await _express.PayAsync(Alias, "nonce_1")).Success.ShouldBeTrue();
        (await Shopper.HasBasketAsync()).ShouldBeFalse();
        var order = await _express.LoadOrderAsync();

        var request = _fixture.MockHttpContext.HttpContext!.Request;
        request.Headers.Cookie = $"{Constants.Cookies.BasketId}={(isSameBrowser ? Shopper.BasketId : Guid.NewGuid())}";
        request.QueryString = new QueryString($"?provider={Alias}");
        var returned = await Shopper.Orchestration.HandleReturnAsync(new PaymentReturnQueryDto { Provider = Alias });

        returned.Success.ShouldBeTrue("money may have been taken, so it is not called a failure");
        returned.InvoiceId.ShouldBe(isSameBrowser ? order.Id : null);
        returned.PaymentId.HasValue.ShouldBe(isSameBrowser);
    }

    /// <summary>A member who starts to shop after signing in gets no basket cookie.</summary>
    [Theory]
    [InlineData("their order", true)]
    [InlineData("an order of last week", false)]
    [InlineData("the order of somebody else", false)]
    public async Task AnswerNeverArrived_TheReturnPageFindsTheOrder_OfASignedInMemberWithoutABasketCookie(string order, bool isFound)
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));
        _express.Member = new MemberIdentityUser { Key = Guid.NewGuid(), Email = AccountEmail, UserName = AccountEmail };
        (await _express.PayAsync(Alias, "nonce_1")).Success.ShouldBeTrue();
        var paid = await _express.LoadOrderAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == paid.CustomerId)).MemberKey = order == "the order of somebody else" ? Guid.NewGuid() : _express.Member.Key;
            if (order == "an order of last week")
            {
                (await db.Invoices.SingleAsync(i => i.Id == paid.Id)).DateCreated = DateTime.UtcNow.AddDays(-7);
            }

            await db.SaveChangesAsync();
        }

        var member = _express.Member;
        var signedIn = new CheckoutPaymentTestDriver(
            _fixture,
            members: Mock.Of<IMemberManager>(m => m.IsLoggedIn() && m.GetCurrentMemberAsync() == Task.FromResult<MemberIdentityUser?>(member)),
            existingBasketId: Guid.NewGuid());
        var request = _fixture.MockHttpContext.HttpContext!.Request;
        request.Headers.Remove("Cookie");
        request.QueryString = new QueryString($"?provider={Alias}");

        var returned = await signedIn.Orchestration.HandleReturnAsync(new PaymentReturnQueryDto { Provider = Alias });

        returned.Success.ShouldBeTrue();
        returned.InvoiceId.ShouldBe(isFound ? paid.Id : null);
        returned.PaymentId.HasValue.ShouldBe(isFound);
    }

    /// <summary>The gateway took the money, but neither saving the payment nor giving it back worked.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChargedButNotSaved_TheOrderWaitsForStaff_UnlessTheMoneyIsGivenBack(bool isGivenBack)
    {
        await Shopper.StartCheckoutAsync();
        Answers(_gateway, r => ExpressCheckoutResult.Completed("txn_1", r.Amount));
        if (isGivenBack)
        {
            _gateway.Setup(p => p.VoidPaymentAsync("txn_1", It.IsAny<CancellationToken>())).ReturnsAsync(PaymentVoidResult.Successful("txn_1"));
        }

        DatabaseOutage outage = new();
        _express.PaymentsOverride = ActivatorUtilities.CreateInstance<PaymentService>(
            _fixture.CreateScope().ServiceProvider,
            InterceptedScopeProviderFactory.Create(_fixture, outage));
        outage.Start(isTotal: false);
        var answer = await _express.PayAsync(Alias, "nonce_1");
        _express.PaymentsOverride = null;

        answer.Success.ShouldBeFalse();
        (await Shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBe(!isGivenBack);
        (await _express.LoadOrderAsync()).Notes.ShouldContain(n => n.Description!.Contains("txn_1"));
        if (!isGivenBack)
        {
            answer.ErrorCode.ShouldBe("PAYMENT_UNCONFIRMED");
            answer.ErrorMessage.ShouldNotBeNull().ShouldContain("may have been charged");
            (await _express.PayAsync(Alias, "nonce_2")).Success.ShouldBeFalse();
            _requests.Count.ShouldBe(1);
        }
    }
}
