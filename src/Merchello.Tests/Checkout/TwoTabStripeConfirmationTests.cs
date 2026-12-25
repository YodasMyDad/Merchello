using System.Text.Json.Nodes;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Stripe's Payment Element confirms the payment in the browser, so the server sees a charge only afterwards. The check right
/// before it is the last moment to stop a second tab of the same basket.
/// </summary>
[Collection("Integration Tests")]
public class TwoTabStripeConfirmationTests : IClassFixture<ServiceTestFixture>
{
    private const string Method = "cards-elements";

    private readonly FakeStripeApi _stripe = new() { NextStatus = "requires_payment_method" };
    private readonly CheckoutPaymentTestDriver _shopper;

    public TwoTabStripeConfirmationTests(ServiceTestFixture fixture)
    {
        _shopper = new CheckoutPaymentTestDriver(fixture);
        var provider = _stripe.CreateProviderAsync().GetAwaiter().GetResult();
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider,
                new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));
    }

    [Fact]
    public async Task SecondTabMayConfirm_TheFirstCannotAnyMore()
    {
        await _shopper.StartCheckoutAsync();
        var first = await OpenAsync();
        (await _shopper.CheckAsync(first, Method)).IsCurrent.ShouldBeTrue();

        var second = await OpenAsync();
        (await _shopper.CheckAsync(second, Method)).IsCurrent.ShouldBeTrue();

        Get(first)["status"]!.GetValue<string>().ShouldBe("canceled", "both tabs could be charged");
        Get(second)["status"]!.GetValue<string>().ShouldBe("requires_payment_method");
    }

    [Fact]
    public async Task FirstTabWasFaster_TheSecondIsNotCharged()
    {
        await _shopper.StartCheckoutAsync();
        var first = await OpenAsync();
        (await _shopper.CheckAsync(first, Method)).IsCurrent.ShouldBeTrue();
        var second = await OpenAsync();
        _stripe.Settle(Get(first), "succeeded");

        var check = await _shopper.CheckAsync(second, Method);

        check.IsCurrent.ShouldBeFalse();
        CheckoutPaymentTestDriver.ShouldBeTranslatable(check.ErrorMessage, check.ErrorMessageKey);
        (await _shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeTrue();

        // The first tab still finishes its order
        (await _shopper.SubmitConfirmedPaymentAsync(first.InvoiceId!.Value, first.SessionId!, Method)).Success.ShouldBeTrue();
        (await _shopper.LoadAsync(first.InvoiceId.Value)).Payments.ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task DeclinedCard_TheSameTabTriesAgain()
    {
        await _shopper.StartCheckoutAsync();
        var session = await OpenAsync();
        (await _shopper.CheckAsync(session, Method)).IsCurrent.ShouldBeTrue();

        // The browser shows the refusal of the bank. The server hears nothing, or only gets the event.
        (await _shopper.CheckAsync(session, Method)).IsCurrent.ShouldBeTrue();
        (await _shopper.Holds.GetPaymentHoldAsync()).IsHeld.ShouldBeFalse();
        _stripe.Settle(Get(session), "succeeded");

        (await _shopper.SubmitConfirmedPaymentAsync(session.InvoiceId!.Value, session.SessionId!, Method)).Success.ShouldBeTrue();
        _stripe.Charges.Count().ShouldBe(1);
    }

    private async Task<PaymentSessionResultDto> OpenAsync()
    {
        var session = await _shopper.OpenPaymentFormAsync(methodAlias: Method);
        session.Success.ShouldBeTrue(session.ErrorMessage);
        return session;
    }

    private JsonObject Get(PaymentSessionResultDto session) =>
        _stripe.PaymentIntents.Single(p => p["id"]!.GetValue<string>() == session.SessionId);
}
