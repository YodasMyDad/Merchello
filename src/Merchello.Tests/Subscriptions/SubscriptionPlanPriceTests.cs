using Merchello.Core;
using Merchello.Core.Products.Models;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A price that a merchant set at one payment provider says nothing about what another provider charges.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionPlanPriceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionPlanPriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Fact]
    public async Task APlanAtPayPal_StillChargesDelivery_WhenTheShopperPaysWithStripe()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        site.EnabledProviders.Add("paypal");
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, payPalPlanId: "P-1");

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        (request.ProviderPlanId, request.ShippingAmount, request.RenewalTotal).ShouldBe((null, 4m, 14m));
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal.ShouldBe(14m);
        (await site.RenewAsync(subscription, 14m)).Orders!.Single().ShippingCost.ShouldBe(4m);
    }

    [Fact]
    public async Task AStripePrice_IsUsedAsItIs_WhenTheShopperPaysWithStripe()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        site.EnabledProviders.Add("paypal");
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, stripePriceId: "price_1");
        invoice.Orders!.Single().LineItems!.Single().GetRenewalShipping()!.Amount.ShouldBe(4m); // For whoever pays with PayPal

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        (request.ProviderPlanId, request.ShippingAmount, request.RenewalTotal).ShouldBe(("price_1", null, 10m));
        subscription.GetRenewalShipping()!.Mode.ShouldBe(RenewalShippingMode.InPlanPrice);
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal.ShouldBe(10m);
    }

    [Theory]
    [InlineData("price_1", null, "stripe", RenewalShippingMode.InPlanPrice)]
    [InlineData("price_1", null, "stripe,paypal", RenewalShippingMode.Charged)]
    [InlineData("price_1", null, "paypal", RenewalShippingMode.Charged)]
    [InlineData("price_1", "P-1", "stripe,paypal", RenewalShippingMode.InPlanPrice)]
    [InlineData("price_1", "P-1", "stripe,paypal,braintree", RenewalShippingMode.Charged)]
    [InlineData(null, null, "stripe,paypal", RenewalShippingMode.Charged)]
    [InlineData("price_1", null, "", RenewalShippingMode.Charged)]
    public void TheShopperReadsThatDeliveryIsAdded_UnlessEveryProviderHasItsOwnPrice(
        string? stripePriceId, string? payPalPlanId, string providers, RenewalShippingMode expected)
    {
        var enabled = providers.Split(',', StringSplitOptions.RemoveEmptyEntries);
        new ProductRoot().GetRenewalShippingMode(isFree: false, stripePriceId, payPalPlanId, enabled).ShouldBe(expected);
        new ProductRoot().GetRenewalShippingMode(isFree: true, stripePriceId, payPalPlanId, enabled).ShouldBe(RenewalShippingMode.Free);

        var withIdsOnProduct = new ProductRoot { ExtendedData = [] };
        if (stripePriceId != null) withIdsOnProduct.ExtendedData[Constants.ExtendedDataKeys.StripePriceId] = stripePriceId;
        if (payPalPlanId != null) withIdsOnProduct.ExtendedData[Constants.ExtendedDataKeys.PayPalPlanId] = payPalPlanId;
        withIdsOnProduct.GetRenewalShippingMode(isFree: false, stripePriceId: null, payPalPlanId: null, enabled).ShouldBe(expected);
    }
}
