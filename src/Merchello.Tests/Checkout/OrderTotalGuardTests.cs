using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The shopper pays what the page showed. The merchant raises the price of the shop's own delivery option while the payment
/// step is open: within half an hour the shown price still counts, after that the shopper is told the new total first.
/// </summary>
[Collection("Integration Tests")]
public class OrderTotalGuardTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Key = "checkout.totalChangedPayAgain";

    [Fact]
    public async Task PaymentForm_KeepsTheShownDeliveryPrice()
    {
        var shopper = await ShowCheckoutAsync();
        await SetDeliveryPriceAsync(8m);

        var form = await shopper.OpenPaymentFormAsync(orderTotalShown: 105m);

        form.Success.ShouldBeTrue(form.ErrorMessage);
        (await shopper.LoadAsync(form.InvoiceId!.Value)).Total.ShouldBe(105m);
    }

    /// <summary>Pay saves the address and the delivery choice again first. The page sends an empty county as text.</summary>
    [Fact]
    public async Task PayButton_KeepsTheShownDeliveryPrice()
    {
        var shopper = await ShowCheckoutAsync();
        var checkout = fixture.GetService<ICheckoutService>();
        var selections = (await shopper.Sessions.GetSessionAsync(shopper.BasketId)).SelectedShippingOptions.ToDictionary();
        await SetDeliveryPriceAsync(8m);

        var address = new AddressDto
        {
            Name = "Test Shopper",
            AddressOne = "1 High Street",
            TownCity = "London",
            CountyState = "",
            RegionCode = "",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            CountryCode = "GB",
            Phone = "+442079460000"
        };
        (await checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = await GetBasketAsync(),
            Email = CheckoutPaymentTestDriver.Email,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true
        })).Success.ShouldBeTrue();
        (await checkout.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = await GetBasketAsync(),
            Session = await shopper.Sessions.GetSessionAsync(shopper.BasketId),
            Selections = selections
        })).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();

        (await GetBasketAsync()).Total.ShouldBe(105m);
        (await shopper.OpenPaymentFormAsync(orderTotalShown: 105m)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task PaymentForm_FollowsALowerDeliveryPrice_AfterTellingTheShopper()
    {
        var shopper = await ShowCheckoutAsync();
        await SetDeliveryPriceAsync(2m);

        ShouldBeRefused(await shopper.OpenPaymentFormAsync(orderTotalShown: 105m), 102m);
        (await shopper.OpenPaymentFormAsync(orderTotalShown: 102m)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task PaymentForm_AfterThePriceExpired_IsRefusedOnce_WithTheNewTotalAndDeliveryPrice()
    {
        var shopper = await ShowCheckoutAsync();
        await SetDeliveryPriceAsync(8m);
        await AgeQuotesAsync(shopper);

        ShouldBeRefused(await shopper.OpenPaymentFormAsync(orderTotalShown: 105m), 108m);
        shopper.Gateway.Verify(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        var basket = await GetBasketAsync();
        (basket.Shipping, basket.Total).ShouldBe((8m, 108m));

        var form = await shopper.OpenPaymentFormAsync(orderTotalShown: basket.Total);

        form.Success.ShouldBeTrue(form.ErrorMessage);
        (await shopper.LoadAsync(form.InvoiceId!.Value)).Total.ShouldBe(108m);
    }

    /// <summary>
    /// A custom checkout from before the page sent its total. The order then costs something else than the saved basket, but
    /// nothing changed after the form was opened, so the check may not refuse it without end.
    /// </summary>
    [Theory]
    [InlineData(2, false, 102)]
    [InlineData(8, true, 108)]
    public async Task PaymentForm_WithoutAShownTotal_CanBeCharged(int newDeliveryPrice, bool isExpired, int orderTotal)
    {
        var shopper = await ShowCheckoutAsync();
        await SetDeliveryPriceAsync(newDeliveryPrice);
        if (isExpired)
        {
            await AgeQuotesAsync(shopper);
        }

        var form = await shopper.OpenPaymentFormAsync();

        form.Success.ShouldBeTrue(form.ErrorMessage);
        (await shopper.LoadAsync(form.InvoiceId!.Value)).Total.ShouldBe(orderTotal);
        (await shopper.CheckAsync(form)).IsCurrent.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, null, true)] // A custom checkout from before this existed
    [InlineData(105d, "USD", true)]
    [InlineData(105d, "EUR", false)]
    [InlineData(105.01, "USD", false)]
    [InlineData(0d, "USD", false)]
    public async Task OpenForm_IsOnlyChargedWithTheTotalOnThePage(double? shown, string? currency, bool isCurrent)
    {
        var shopper = await ShowCheckoutAsync();
        var form = await shopper.OpenPaymentFormAsync();

        var check = await shopper.Holds.CheckPaymentSessionAsync(new CheckPaymentSessionDto
        {
            InvoiceId = form.InvoiceId!.Value,
            SessionId = form.SessionId,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            OrderTotalShown = (decimal?)shown,
            OrderCurrencyShown = currency
        });

        check.IsCurrent.ShouldBe(isCurrent);
    }

    /// <summary>No gateway is involved: the order itself is what the shopper agrees to.</summary>
    [Theory]
    [InlineData("banktransfer")]
    [InlineData(Constants.PaymentProviders.Aliases.PurchaseOrder)]
    public async Task OrderWithoutPaymentForm_IsRefusedOnce(string method)
    {
        var shopper = await ShowCheckoutAsync();
        var manual = OfferManualPayment(method);
        await SetDeliveryPriceAsync(8m);
        (await PayAsync(105m)).Success.ShouldBeTrue();

        shopper = await ShowCheckoutAsync();
        manual = OfferManualPayment(method);
        await SetDeliveryPriceAsync(8m);
        await AgeQuotesAsync(shopper);

        var refused = await PayAsync(105m);
        refused.Success.ShouldBeFalse();
        (refused.ErrorMessageKey, refused.OrderTotal, refused.Status).ShouldBe((Key, 108m, "notCharged"));
        manual.Verify(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await GetBasketAsync()).Total.ShouldBe(108m);

        var paid = await PayAsync(108m);
        paid.Success.ShouldBeTrue(paid.ErrorMessage);
        var order = await shopper.LoadAsync(paid.InvoiceId);
        (order.Total, order.PurchaseOrder).ShouldBe((108m, method == Constants.PaymentProviders.Aliases.PurchaseOrder ? "PO-1" : null));

        async Task<ProcessPaymentResultDto> PayAsync(decimal shown)
        {
            var result = await shopper.Orchestration.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                MethodAlias = method,
                FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-1" },
                IdempotencyKey = Guid.NewGuid().ToString(),
                AcceptedTerms = true,
                OrderTotalShown = shown,
                OrderCurrencyShown = "USD"
            });
            fixture.DbContext.ChangeTracker.Clear();
            return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        }
    }

    [Fact]
    public async Task SavedCard_IsRefusedOnce_AndNotCharged()
    {
        var shopper = new CheckoutPaymentTestDriver(fixture);
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe", SupportsVaultedPayments = true });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields }]);
        gateway.Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeVaultedMethodRequest request, CancellationToken _) => PaymentResult.Completed("pi_1", request.Amount));
        var cards = new SavedCardTestDriver(fixture, shopper, gateway.Object);
        var card = await cards.StartAsync();
        await ShowAsync(shopper);
        await SetDeliveryPriceAsync(8m);
        await AgeQuotesAsync(shopper);

        var refused = await cards.PayAsync(card, "key-1", orderTotalShown: 105m);
        (refused.Success, refused.ErrorMessageKey, refused.OrderTotal).ShouldBe((false, Key, 108m));
        gateway.Verify(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        var paid = await cards.PayAsync(card, "key-2", orderTotalShown: 108m);
        paid.Success.ShouldBeTrue(paid.ErrorMessage);
        gateway.Verify(p => p.ChargeVaultedMethodAsync(It.Is<ChargeVaultedMethodRequest>(r => r.Amount == 108m), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>PayPal and Shop Pay ask for the order themselves, when the shopper presses their button.</summary>
    [Fact]
    public async Task Widget_IsRefusedOnce_BeforeTheGatewayHearsOfIt()
    {
        var express = new ExpressCheckoutTestDriver(fixture);
        express.Shopper.Gateway.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.Widget("stripe", "cards", "/a.js", "/s.js", sdkConfig: new() { ["orderId"] = "order_1" }));
        await express.Shopper.StartCheckoutAsync();
        await ShowAsync(express.Shopper);
        await SetDeliveryPriceAsync(8m);
        await AgeQuotesAsync(express.Shopper);

        var refused = await CreateOrderAsync(105m);
        (refused.Success, refused.ErrorMessageKey, refused.OrderTotal, refused.OrderCurrency).ShouldBe((false, Key, 108m, "USD"));
        express.Shopper.Gateway.Verify(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await GetBasketAsync()).Total.ShouldBe(108m);

        var created = await CreateOrderAsync(108m);
        created.Success.ShouldBeTrue(created.ErrorMessage);
        express.Shopper.Gateway.Verify(p => p.CreatePaymentSessionAsync(It.Is<PaymentRequest>(r => r.Amount == 108m), It.IsAny<CancellationToken>()), Times.Once);

        async Task<CreateWidgetOrderResultDto> CreateOrderAsync(decimal shown)
        {
            fixture.DbContext.ChangeTracker.Clear();
            var result = await express.CreateService().CreateWidgetOrderAsync("stripe", new CreateWidgetOrderDto
            {
                MethodAlias = "cards",
                OrderTotalShown = shown,
                OrderCurrencyShown = "USD"
            });
            fixture.DbContext.ChangeTracker.Clear();
            return result.Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
        }
    }

    /// <summary>An express wallet shows a total of its own, which the shopper approves.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public async Task ExpressWallet_NeverChargesMoreThanItShowed(int minutesOnThePage)
    {
        var express = new ExpressCheckoutTestDriver(fixture);
        List<decimal> charged = [];
        var gateway = ExpressCheckoutTestDriver.CreateGateway("wallet");
        gateway.Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest request, CancellationToken _) =>
            {
                charged.Add(request.Amount);
                return ExpressCheckoutResult.Completed("txn_1", request.Amount);
            });
        express.Use(gateway.Object);
        await express.Shopper.StartCheckoutAsync();
        await ShowAsync(express.Shopper);
        await SetDeliveryPriceAsync(8m);
        if (minutesOnThePage > 0)
        {
            await AgeQuotesAsync(express.Shopper);
        }

        var paid = await express.PayAsync("wallet", "token_1", approvedTotal: 105m);
        if (!paid.Success)
        {
            (paid.ErrorMessageKey, charged.Count).ShouldBe((Key, 0));
            (await express.PayAsync("wallet", "token_2", approvedTotal: 108m)).Success.ShouldBeTrue();
        }

        charged.ShouldBe([paid.Success ? 105m : 108m]);
        (await express.LoadOrderAsync()).Total.ShouldBe(charged[0]);
    }

    private static void ShouldBeRefused(PaymentSessionResultDto form, decimal newTotal)
    {
        (form.Success, form.ErrorMessageKey, form.OrderTotal).ShouldBe((false, Key, newTotal));
        form.FormattedTotal.ShouldNotBeNullOrWhiteSpace();
        form.ErrorMessage.ShouldNotBeNull().ShouldContain(form.FormattedTotal);
        form.ErrorMessage.ShouldContain("You haven't been charged");
    }

    private Mock<IPaymentProvider> OfferManualPayment(string method)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Constants.PaymentProviders.Aliases.Manual, DisplayName = "Manual" });
        provider.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [new PaymentMethodDefinition { Alias = method, DisplayName = method, IntegrationType = PaymentIntegrationType.DirectForm }]);
        provider.Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) => PaymentResult.Pending($"manual-{Guid.NewGuid():N}", request.Amount ?? 0m));
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider.Object,
                new PaymentProviderSetting { ProviderAlias = Constants.PaymentProviders.Aliases.Manual, DisplayName = "Manual", IsEnabled = true }));
        return provider;
    }

    private async Task<CheckoutPaymentTestDriver> ShowCheckoutAsync()
    {
        var shopper = new CheckoutPaymentTestDriver(fixture);
        await shopper.StartCheckoutAsync();
        await ShowAsync(shopper);
        return shopper;
    }

    private async Task ShowAsync(CheckoutPaymentTestDriver shopper)
    {
        await SetDeliveryPriceAsync(5m);
        await AgeQuotesAsync(shopper); // The checkout starts with free delivery, which is a promise as well
        await shopper.SaveAddressAsync();
        (await GetBasketAsync()).Total.ShouldBe(105m);
    }

    private async Task<Basket> GetBasketAsync() =>
        (await fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters())).ShouldNotBeNull();

    private async Task AgeQuotesAsync(CheckoutPaymentTestDriver shopper)
    {
        var session = await shopper.Sessions.GetSessionAsync(shopper.BasketId);
        await shopper.Sessions.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = shopper.BasketId,
            Selections = session.SelectedShippingOptions,
            DeliveryDates = session.SelectedDeliveryDates,
            QuotedCosts = session.QuotedShippingCosts.ToDictionary(q => q.Key, q => q.Value with { QuotedAt = q.Value.QuotedAt.AddMinutes(-31) })
        });
    }

    private async Task SetDeliveryPriceAsync(decimal price)
    {
        await using var db = fixture.CreateDbContext();
        (await db.ShippingOptions.SingleAsync()).FixedCost = price;
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }
}
