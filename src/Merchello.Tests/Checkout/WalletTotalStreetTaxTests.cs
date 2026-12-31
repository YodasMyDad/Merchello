using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The tax depends on the street, which a wallet only gives once the shopper approves. The first press is refused. The amount
/// that the wallet gets for the second press must be the one of the order, or the shopper could never pay.
/// </summary>
[Collection("Integration Tests")]
public class WalletTotalStreetTaxTests : IClassFixture<ServiceTestFixture>
{
    private const string OldStreet = "9 Low Road";
    private readonly ExpressCheckoutTestDriver _express;

    public WalletTotalStreetTaxTests(ServiceTestFixture fixture)
    {
        _express = new ExpressCheckoutTestDriver(fixture);
        var provider = new Mock<ITaxProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("street", "Street", null, null, true, false));
        provider.Setup(p => p.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TaxCalculationRequest request, CancellationToken _) =>
            {
                var rate = request.ShippingAddress.AddressOne == OldStreet ? 5m : 6m;
                var lines = request.LineItems
                    .Select(l => new LineTaxResult { LineItemId = l.LineItemId, Sku = l.Sku, TaxRate = rate, TaxAmount = l.Amount * l.Quantity * rate / 100m })
                    .ToList();
                return new TaxCalculationResult { Success = true, TotalTax = lines.Sum(l => l.TaxAmount), LineResults = lines };
            });
        fixture.TaxProviderManagerMock
            .Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider.Object, null, null));
    }

    private CheckoutPaymentTestDriver Shopper => _express.Shopper;

    [Fact]
    public async Task StripeWallet_IsPaidAtTheSecondPress()
    {
        var stripe = new FakeStripeApi { NextStatus = "requires_payment_method" };
        _express.Use(await stripe.CreateProviderAsync());
        await StartAsync();
        var shown = await QuoteAsync();
        shown.ShouldBe(105m);

        var first = await _express.CreateIntentAsync(shown);
        first.Success.ShouldBeFalse();
        first.Total.ShouldBe(106m);
        first.Currency.ShouldBe("USD");
        shown = await QuoteAsync();

        shown.ShouldBe(106m);
        var second = await _express.CreateIntentAsync(shown);
        second.Success.ShouldBeTrue(second.ErrorMessage);
        second.Amount.ShouldBe(106m);
    }

    /// <summary>The server makes PayPal's order, and PayPal's window shows the amount of it.</summary>
    [Theory]
    [InlineData("braintree")]
    [InlineData("paypal")]
    public async Task WalletThatTheServerCharges_IsPaidAtTheSecondPress(string alias)
    {
        var gateway = ExpressCheckoutTestDriver.CreateGateway(alias);
        var windowTotal = 0m;
        gateway.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback((PaymentRequest request, CancellationToken _) => windowTotal = request.Amount)
            .ReturnsAsync(PaymentSessionResult.HostedFields(alias, "applepay", "/a.js", "/s.js", sessionId: "ORDER12345"));
        gateway.Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest request, CancellationToken _) => ExpressCheckoutResult.Completed("txn_1", request.Amount));
        _express.Use(gateway.Object);
        await StartAsync();

        List<(decimal Shown, bool IsPaid, decimal? NewTotal)> presses = [];
        for (var i = 0; i < 2; i++)
        {
            var shown = alias == "paypal" ? await OpenWindowAsync() : await QuoteAsync();
            var answer = await _express.PayAsync(alias, "ORDER12345", shown);
            presses.Add((shown, answer.Success, answer.Total));
        }

        presses.ShouldBe([(105m, false, 106m), (106m, true, null)]);
        (await _express.LoadOrderAsync()).Payments.ShouldHaveSingleItem().Amount.ShouldBe(106m);

        async Task<decimal> OpenWindowAsync()
        {
            var opened = (await _express.CreateService().CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
            {
                ProviderAlias = alias,
                MethodAlias = "applepay",
                Amount = 100m, // The page can be behind
                Currency = "USD"
            })).Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
            opened.Success.ShouldBeTrue(opened.ErrorMessage);
            return windowTotal;
        }
    }

    private async Task StartAsync()
    {
        await Shopper.StartCheckoutAsync();
        _express.UseCurrency("USD", 1m, 2);
        await Shopper.SaveAddressAsync(street: OldStreet);
    }

    private async Task<decimal> QuoteAsync()
    {
        var quote = (await _express.CreateService().QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "GB",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            TownCity = "London"
        })).Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote.Success.ShouldBeTrue(quote.ErrorMessage);
        return quote.Total;
    }
}
