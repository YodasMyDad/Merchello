using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// An express wallet shows an amount in the shopper's currency before there is an invoice. With both kinds of price in
/// the basket it is still the amount of the invoice. The expected amounts are worked out by hand: two list products with
/// 20% VAT and three store products with 5% VAT, rounded in the shopper's currency. The 10% discount is worked out in GBP and then converted.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisExpressTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("GBP", true, false, null, 387.97)]
    [InlineData("GBP", false, true, null, 344.97)]
    [InlineData("EUR", true, false, null, 453.94)]
    [InlineData("EUR", false, true, null, 403.63)]
    [InlineData("EUR", true, false, MixedTaxBasisStore.PercentageCode, 408.54)]
    [InlineData("EUR", false, true, MixedTaxBasisStore.PercentageCode, 363.26)]
    [InlineData("JPY", true, false, MixedTaxBasisStore.PercentageCode, 65467)]
    [InlineData("KWD", false, true, null, 134.539)]
    public async Task WalletAmount_IsTheInvoiceTotal(string shopperCurrency, bool storePricesIncludeTax, bool listPricesIncludeTax, string? code, decimal expectedAmount)
    {
        // The list has a price in the shopper's currency; the store product's 33.33 GBP is converted.
        var listPrice = shopperCurrency switch { "EUR" => 140.39m, "JPY" => 22498m, "KWD" => 46.796m, _ => 119.99m };
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice: listPrice, storePrice: 33.33m, listCurrency: shopperCurrency);
        var rate = shopperCurrency switch { "EUR" => 1.17m, "JPY" => 187.5m, "KWD" => 0.39m, _ => 1m };
        if (shopperCurrency != "GBP")
        {
            fixture.SetExchangeRate("GBP", shopperCurrency, rate);
            fixture.SetExchangeRate(shopperCurrency, "GBP", 1m / rate);
        }

        var basket = await store.FillBasketAsync(store.Buyer, 2, 3, code, currency: shopperCurrency);
        await store.SaveAsync(basket);
        var express = CreateExpressService(shopperCurrency, rate, storePricesIncludeTax);

        var config = await express.BuildExpressConfigFromBasketAsync(basket);
        var invoice = await store.CheckOutAsync(basket);

        invoice.CurrencyCode.ShouldBe(shopperCurrency);
        (config.Amount, invoice.Total).ShouldBe((expectedAmount, expectedAmount));
    }

    private CheckoutExpressPaymentService CreateExpressService(string currency, decimal rate, bool catalogPricesIncludeTax)
    {
        var storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext(currency, currency, 2, rate, "GBP"));
        storefront.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(currency, currency, 2, rate, "GBP", true, "GB", null, true, 20m, ShippingTaxMode.FixedRate, catalogPricesIncludeTax));
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "gateway", DisplayName = "Gateway" });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [new PaymentMethodDefinition { Alias = "wallet", DisplayName = "Wallet", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true }]);
        gateway
            .Setup(p => p.GetExpressCheckoutClientConfigAsync("wallet", It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpressCheckoutClientConfig { ProviderAlias = "gateway", MethodAlias = "wallet", MethodType = "ApplePay", IsAvailable = true });
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PaymentMethodDto { ProviderAlias = "gateway", MethodAlias = "wallet", DisplayName = "Wallet", MethodType = "ApplePay", IsExpressCheckout = true }]);
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("gateway", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(gateway.Object, new PaymentProviderSetting { ProviderAlias = "gateway", DisplayName = "Gateway", IsEnabled = true }));
        var guard = new CheckoutPaymentGuardService(
            fixture.GetService<IPaymentService>(),
            fixture.GetService<ICheckoutService>(),
            fixture.GetService<ICheckoutSessionService>(),
            fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            fixture.MockHttpContext,
            NullLogger<CheckoutPaymentGuardService>.Instance);
        return ActivatorUtilities.CreateInstance<CheckoutExpressPaymentService>(
            fixture.GetService<IServiceProvider>(),
            storefront.Object,
            guard,
            Mock.Of<IMemberManager>(),
            Mock.Of<ISavedPaymentMethodService>(),
            fixture.GetService<IOptions<MerchelloSettings>>());
    }
}
