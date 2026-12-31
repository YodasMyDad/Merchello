using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The check checkout makes right before it charges: only a session for the current basket, address and total passes.
/// </summary>
[Collection("Integration Tests")]
public class PaymentSessionCheckTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Fact]
    public async Task AnUnchangedCheckout_CanBeCharged_EveryTimeItIsChecked()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        session.Success.ShouldBeTrue(session.ErrorMessage);
        session.SupportsSessionCheck.ShouldBeTrue(); // Without it the page takes a 404 from the check for an old server, and charges

        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();

        // Saving the same details again, or a corrected street, does not need a new session
        await _shopper.SaveAddressAsync();
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        await _shopper.SaveAddressAsync(street: "2 High Street");
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        (await _shopper.LoadAsync(session.InvoiceId!.Value)).ShippingAddress.AddressOne.ShouldBe("2 High Street");
    }

    /// <summary>
    /// PayPal, Shop Pay and Braintree local payments never go through the Pay button, which copies the address itself.
    /// </summary>
    [Fact]
    public async Task AStreetCorrectedRightBeforeAWalletCharges_IsOnTheOrder()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();

        await _shopper.CaptureAddressAsync(street: "2 High Street", name: "Corrected Shopper");

        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        var invoice = await _shopper.LoadAsync(session.InvoiceId!.Value);
        (invoice.ShippingAddress.AddressOne, invoice.ShippingAddress.Name).ShouldBe(("2 High Street", "Corrected Shopper"));
        (invoice.BillingAddress.AddressOne, invoice.BillingAddress.Name).ShouldBe(("2 High Street", "Corrected Shopper"));

        // A new postcode can change the price, so it still needs a new session
        await _shopper.CaptureAddressAsync(postcode: "SW1A 2AA", street: "3 High Street");
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeFalse();
        (await _shopper.LoadAsync(session.InvoiceId!.Value)).ShippingAddress.AddressOne.ShouldBe("2 High Street");
    }

    /// <summary>
    /// A second browser of the same member has the basket open with another street. Its session is not in the database.
    /// </summary>
    [Fact]
    public async Task AnotherBrowserMadeTheInvoiceForAnotherStreet_ThisOneGetsItsOwn()
    {
        await _shopper.StartCheckoutAsync();
        var first = await _shopper.OpenPaymentFormAsync();
        (await _shopper.OpenPaymentFormAsync()).InvoiceId.ShouldBe(first.InvoiceId);

        var session = await _shopper.Sessions.GetSessionAsync(_shopper.BasketId);
        var address = QuoteBuyer.Copy(session.BillingAddress);
        address.AddressOne = "9 Other Street";
        await _shopper.Sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = _shopper.BasketId,
            Billing = address,
            Shipping = address,
            SameAsBilling = true
        });
        var second = await _shopper.OpenPaymentFormAsync();

        second.Success.ShouldBeTrue(second.ErrorMessage);
        second.InvoiceId.ShouldNotBe(first.InvoiceId);
        var invoice = await _shopper.LoadAsync(second.InvoiceId!.Value);
        (invoice.BillingAddress.AddressOne, invoice.ShippingAddress.AddressOne).ShouldBe(("9 Other Street", "9 Other Street"));
    }

    [Fact]
    public async Task AnOrderToCollect_KeepsItsInvoice_UntilTheShopOrTheShopperChanges()
    {
        await _shopper.StartCheckoutAsync();
        var first = await _shopper.AddPickupShopAsync("First Shop", "1 King Street");
        var second = await _shopper.AddPickupShopAsync("Second Shop", "2 King Street");
        await _shopper.ChoosePickupAsync(first);
        var atFirst = await OpenAsync();
        (await OpenAsync()).ShouldBe(atFirst);

        await _shopper.ChoosePickupAsync(second);
        var atSecond = await OpenAsync();
        atSecond.ShouldNotBe(atFirst);
        (await OpenAsync()).ShouldBe(atSecond);

        var session = await _shopper.Sessions.GetSessionAsync(_shopper.BasketId);
        var billing = QuoteBuyer.Copy(session.BillingAddress);
        billing.AddressOne = "9 Other Street";
        await _shopper.Sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = _shopper.BasketId,
            Billing = billing,
            PreservePickupShippingAddress = true
        });
        var forAnother = await OpenAsync();
        forAnother.ShouldNotBe(atSecond);

        await _shopper.ChoosePickupAsync(null);
        (await OpenAsync()).ShouldNotBe(forAnother);

        async Task<Guid> OpenAsync()
        {
            var form = await _shopper.OpenPaymentFormAsync();
            form.Success.ShouldBeTrue(form.ErrorMessage);
            return form.InvoiceId!.Value;
        }
    }

    /// <summary>
    /// The delivery address of the invoice is the shop's. The shopper's own details in it follow what the shopper enters.
    /// </summary>
    [Fact]
    public async Task AnOrderToCollect_KeepsTheNameOfTheShop_WhenTheShopperPays()
    {
        await _shopper.StartCheckoutAsync();
        await _shopper.ChoosePickupAsync(await _shopper.AddPickupShopAsync("First Shop", "1 King Street"));
        var session = await _shopper.OpenPaymentFormAsync();
        (await DeliveryAsync(session)).ShouldBe(("First Shop", "1 King Street", "Test Shopper"));

        // The page saves everything before the first attempt to pay
        await _shopper.SaveAddressAsync(name: "Other Name");
        (await DeliveryAsync(session)).ShouldBe(("First Shop", "1 King Street", "Other Name"));

        await _shopper.CaptureAddressAsync(name: "Third Name");
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        (await DeliveryAsync(session)).ShouldBe(("First Shop", "1 King Street", "Third Name"));
    }

    [Fact]
    public async Task AnOrderToCollect_KeepsItsInvoice_AfterTheFirstTryToPay()
    {
        await _shopper.StartCheckoutAsync();
        await _shopper.ChoosePickupAsync(await _shopper.AddPickupShopAsync("First Shop", "1 King Street"));
        var session = await _shopper.OpenPaymentFormAsync();

        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        (await DeliveryAsync(session)).ShouldBe(("First Shop", "1 King Street", "Test Shopper"));
        (await _shopper.OpenPaymentFormAsync()).InvoiceId.ShouldBe(session.InvoiceId);
    }

    private async Task<(string?, string?, string?)> DeliveryAsync(PaymentSessionResultDto session)
    {
        var address = (await _shopper.LoadAsync(session.InvoiceId!.Value)).ShippingAddress;
        return (address.Company, address.AddressOne, address.Name);
    }

    /// <summary>
    /// The page takes a refusal of type Redirect that names a provider as "this method is now a redirect", and hides it.
    /// </summary>
    [Fact]
    public async Task AFormTheGatewayRefusesToOpen_KeepsItsOwnType_SoThePageShowsTheReason()
    {
        await _shopper.StartCheckoutAsync();
        _shopper.Gateway
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.Failed("The gateway is down."));

        var session = await _shopper.OpenPaymentFormAsync();

        (session.Success, session.ErrorMessage).ShouldBe((false, "The gateway is down."));
        session.IntegrationType.ShouldBe(PaymentIntegrationType.HostedFields);
    }

    [Theory]
    [InlineData("SW1A 2AA", CheckoutPaymentTestDriver.Email, 1)]
    [InlineData(CheckoutPaymentTestDriver.Postcode, "corrected@example.com", 1)]
    [InlineData(CheckoutPaymentTestDriver.Postcode, CheckoutPaymentTestDriver.Email, 2)]
    public async Task AChangedCheckout_NeedsANewSession_WhichThenPasses(string postcode, string email, int quantity)
    {
        await _shopper.StartCheckoutAsync();
        var stale = await _shopper.OpenPaymentFormAsync();
        if (quantity > 1)
        {
            await _shopper.ChangeQuantityAsync(quantity);
        }
        else
        {
            await _shopper.SaveAddressAsync(postcode, email);
        }

        var check = await _shopper.CheckAsync(stale);
        check.IsCurrent.ShouldBeFalse();
        check.ErrorMessage.ShouldBeNull();

        var rebuilt = await _shopper.OpenPaymentFormAsync();
        rebuilt.Success.ShouldBeTrue(rebuilt.ErrorMessage);
        (await _shopper.CheckAsync(rebuilt)).IsCurrent.ShouldBeTrue();
        (await _shopper.CheckAsync(stale)).IsCurrent.ShouldBeFalse();
        var invoice = await _shopper.LoadAsync(rebuilt.InvoiceId!.Value);
        invoice.Total.ShouldBe(100m * quantity);
        invoice.ShippingAddress.PostalCode.ShouldBe(postcode);
    }

    [Fact]
    public async Task ConfirmingTheSuggestedDelivery_KeepsTheSession_ButSwappingDeliveriesDoesNot()
    {
        Guid firstGroup = Guid.NewGuid(), secondGroup = Guid.NewGuid(), firstWarehouse = Guid.NewGuid(), secondWarehouse = Guid.NewGuid();
        const string Economy = "dyn:carrier:economy";
        const string Priority = "dyn:carrier:priority";
        await _shopper.StartCheckoutAsync();
        await SelectAsync(Economy, Priority, isSavedByShopper: false);
        var session = await _shopper.OpenPaymentFormAsync();
        session.Success.ShouldBeTrue(session.ErrorMessage);

        // Checkout suggests a delivery per group. Saving that choice stores it again under the group's warehouse.
        await SelectAsync(Economy, Priority, isSavedByShopper: true);
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();

        await SelectAsync(Priority, Economy, isSavedByShopper: true);
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeFalse();

        Task SelectAsync(string first, string second, bool isSavedByShopper)
        {
            Dictionary<Guid, string> selections = new() { [firstGroup] = first, [secondGroup] = second };
            if (isSavedByShopper)
            {
                selections[firstWarehouse] = first;
                selections[secondWarehouse] = second;
            }

            return _shopper.Sessions.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
            {
                BasketId = _shopper.BasketId,
                Selections = selections,
                QuotedCosts = new Dictionary<Guid, QuotedShippingCost>
                {
                    [firstGroup] = new(5m, DateTime.UtcNow, first),
                    [secondGroup] = new(5m, DateTime.UtcNow, second)
                }
            });
        }
    }

    [Fact]
    public async Task ASessionReplacedInAnotherTab_OrForAnotherMethod_CannotBeCharged()
    {
        await _shopper.StartCheckoutAsync();
        var firstTab = await _shopper.OpenPaymentFormAsync();
        var secondTab = await _shopper.OpenPaymentFormAsync();
        secondTab.InvoiceId.ShouldBe(firstTab.InvoiceId);

        (await _shopper.CheckAsync(firstTab)).IsCurrent.ShouldBeFalse();
        (await _shopper.CheckAsync(secondTab)).IsCurrent.ShouldBeTrue();
        (await _shopper.CheckAsync(secondTab, methodAlias: "klarna")).IsCurrent.ShouldBeFalse();
    }

    [Fact]
    public async Task AnAppliedGiftCard_NeedsANewSession()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var card = await _shopper.IssueGiftCardAsync(40m);
        await _shopper.Sessions.SaveAppliedGiftCardsAsync(
            _shopper.BasketId,
            [new AppliedGiftCardSessionItem { GiftCardId = card.Id, Code = card.Code, CurrencyCode = "USD", AppliedAmount = 40m, AvailableBalance = 40m }]);

        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeFalse();

        var rebuilt = await _shopper.OpenPaymentFormAsync();
        (await _shopper.CheckAsync(rebuilt)).IsCurrent.ShouldBeTrue();
        _shopper.Gateway.Verify(p => p.CreatePaymentSessionAsync(It.Is<PaymentRequest>(r => r.Amount == 60m), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhileAPaymentIsInFlight_NothingCanBeChargedAndTheShopperIsTold()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(session.InvoiceId!.Value, "stripe", "pi_bank");

        var check = await _shopper.CheckAsync(session);
        check.IsCurrent.ShouldBeFalse();
        check.ErrorMessage.ShouldNotBeNull().ShouldContain("still being processed");

        var retry = await _shopper.OpenPaymentFormAsync();
        retry.Success.ShouldBeFalse();
        retry.ErrorMessage.ShouldBe(check.ErrorMessage);
        CheckoutPaymentTestDriver.ShouldBeTranslatable(check.ErrorMessage, check.ErrorMessageKey);
        CheckoutPaymentTestDriver.ShouldBeTranslatable(retry.ErrorMessage, retry.ErrorMessageKey);
        (await _shopper.LoadAsync(session.InvoiceId.Value)).IsCancelled.ShouldBeFalse();
    }

    [Fact]
    public async Task WhileAPaymentIsInFlight_NoExpressWalletOrSavedCardCanBeCharged()
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        var express = new ExpressCheckoutRequestDto
        {
            ProviderAlias = "worldpay",
            MethodAlias = "applepay",
            PaymentToken = "token",
            CustomerData = new ExpressCheckoutCustomerDataDto { Email = CheckoutPaymentTestDriver.Email }
        };
        var intent = new ExpressPaymentIntentRequestDto { ProviderAlias = "stripe", Amount = 100m, Currency = "USD" };
        var widget = new CreateWidgetOrderDto();
        var saved = new ProcessSavedPaymentMethodDto { SavedPaymentMethodId = Guid.NewGuid() };
        var checkout = _shopper.Orchestration;

        foreach (var isInFlight in new[] { false, true })
        {
            if (isInFlight)
            {
                await _shopper.Payments.MarkInvoicePendingPaymentAsync(session.InvoiceId!.Value, "stripe", "pi_bank");
            }

            await checkout.ProcessExpressCheckoutAsync(express);
            await checkout.CreateExpressPaymentIntentAsync(intent);
            await checkout.CreateWidgetOrderAsync("paypal", widget);
            await checkout.ProcessSavedPaymentAsync(saved);
        }

        _shopper.Express.Verify(e => e.ProcessExpressCheckoutAsync(express, It.IsAny<CancellationToken>()), Times.Once);
        _shopper.Express.Verify(e => e.CreateExpressPaymentIntentAsync(intent, It.IsAny<CancellationToken>()), Times.Once);
        _shopper.Express.Verify(e => e.CreateWidgetOrderAsync("paypal", widget, It.IsAny<CancellationToken>()), Times.Once);
        _shopper.Saved.Verify(s => s.ProcessSavedPaymentAsync(saved, It.IsAny<CancellationToken>()), Times.Once);

        // Money already taken must still reach the service that records or refunds it
        express.PaymentToken = "pi_charged";
        saved.ConfirmedPaymentIntentId = "pi_charged";
        await checkout.ProcessExpressCheckoutAsync(express);
        await checkout.ProcessSavedPaymentAsync(saved);
        _shopper.Express.Verify(e => e.ProcessExpressCheckoutAsync(express, It.IsAny<CancellationToken>()), Times.Exactly(2));
        _shopper.Saved.Verify(s => s.ProcessSavedPaymentAsync(saved, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovingAWallet_AfterTheBasketChanged_CapturesNothing(bool isChanged)
    {
        await _shopper.StartCheckoutAsync();
        var session = await _shopper.OpenPaymentFormAsync();
        if (isChanged)
        {
            await _shopper.ChangeQuantityAsync(2);
        }

        var capture = new CaptureWidgetOrderDto { OrderId = "ORDER-1", InvoiceId = session.InvoiceId };
        await _shopper.Orchestration.CaptureWidgetOrderAsync("stripe", capture);

        _shopper.Express.Verify(
            e => e.CaptureWidgetOrderAsync("stripe", capture, It.IsAny<CancellationToken>()),
            isChanged ? Times.Never : Times.Once);
    }
}
