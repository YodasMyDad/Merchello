using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The shop shows another currency than the store. A wallet that shows a few cents less than the order would be refused for
/// nothing, so both must round in the same way.
/// </summary>
[Collection("Integration Tests")]
public class WalletTotalCurrencyTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly FakeStripeApi _stripe = new() { NextStatus = "requires_payment_method" };
    private readonly ExpressCheckoutTestDriver _express;

    public WalletTotalCurrencyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _express = new ExpressCheckoutTestDriver(fixture);
        _express.Use(_stripe.CreateProviderAsync().GetAwaiter().GetResult());
    }

    private CheckoutPaymentTestDriver Shopper => _express.Shopper;

    public void Dispose()
    {
        _express.ForgetCurrency();
        _fixture.AmountAfterTax = 0m;
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("USD", 1, 2, 19.99, 3, 20)]
    [InlineData("EUR", 1.07, 2, 10, 5, 0)]
    [InlineData("EUR", 1.07, 2, 7.35, 4, 8.875)]
    [InlineData("JPY", 0.0067, 0, 19.99, 3, 20)]
    [InlineData("KWD", 3.25, 3, 19.99, 3, 20)]
    public async Task SheetShowsTheQuote_TheOrderCostsTheSame(string currency, decimal rate, int decimals, decimal price, int quantity, decimal taxRate)
    {
        await Shopper.StartCheckoutAsync(price: price, taxRate: taxRate);
        await Shopper.ChangeQuantityAsync(quantity);
        UseCurrency(currency, rate, decimals);

        await ShouldChargeWhatTheSheetShowsAsync();
    }

    /// <summary>The shop rounds the total up for charity or takes a credit off, after tax.</summary>
    [Theory]
    [InlineData("USD", 1, 2, 3)]
    [InlineData("EUR", 1.07, 2, 3)]
    [InlineData("EUR", 1.07, 2, -4)]
    public async Task ShopChangesTheTotal_TheSheetShowsIt(string currency, decimal rate, int decimals, decimal amount)
    {
        UseCurrency(currency, rate, decimals);
        _fixture.AmountAfterTax = amount;
        await Shopper.StartCheckoutAsync(currency);

        await ShouldChargeWhatTheSheetShowsAsync();
    }

    /// <summary>
    /// Two extra warehouses deliver for 2.50 each. The invoice converts the delivery of each order (2.34 + 2.34 EUR), so the
    /// sheet must not convert the sum (4.67 EUR).
    /// </summary>
    [Theory]
    [InlineData("USD", 1, 2)]
    [InlineData("EUR", 1.07, 2)]
    [InlineData("JPY", 0.0067, 0)]
    public async Task SeveralWarehouses_TheOrderCostsWhatTheSheetShows(string currency, decimal rate, int decimals)
    {
        await Shopper.StartCheckoutAsync();
        await AddFromOtherWarehousesAsync();
        UseCurrency(currency, rate, decimals);

        await ShouldChargeWhatTheSheetShowsAsync();
    }

    /// <summary>
    /// Prices and delivery hold the tax of the shop's own country, with two rates, and the shopper is abroad. The home tax in
    /// the delivery is a mix of both rates.
    /// </summary>
    [Theory]
    [InlineData("USD", 1, 2)]
    [InlineData("EUR", 1.1713716762, 2)]
    [InlineData("JPY", 0.0067, 0)]
    public async Task ShopperAbroad_TheOrderCostsWhatTheSheetShows(string currency, decimal rate, int decimals)
    {
        var settings = _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettings().Merchello;
        var previous = (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode);
        try
        {
            (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode) =
                (true, true, true, "US");
            var builder = _fixture.CreateDataBuilder();
            var warehouse = builder.CreateWarehouse("Main", "US");
            builder.AddServiceRegion(warehouse, "GB");
            builder.CreateShippingOption("Standard", warehouse, fixedCost: 12m);
            List<Product> products = [];
            foreach (var (homeRate, price) in new[] { (20m, 120m), (5m, 84m) })
            {
                var tax = builder.CreateTaxGroup($"Tax {homeRate}", homeRate);
                _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "GB", TaxPercentage = 27m });
                var root = builder.CreateProductRoot($"Hat {homeRate}", tax);
                products.Add(builder.CreateProduct($"Hat {homeRate}", root, price));
                builder.AddWarehouseToProductRoot(root, warehouse);
                builder.CreateProductWarehouse(products[^1], warehouse, stock: 5, trackStock: true);
            }

            await builder.SaveChangesAsync();
            await Shopper.StartCheckoutAsync(products[0]);
            var checkout = _fixture.GetService<ICheckoutService>();
            var basket = (await checkout.GetBasket(new GetBasketParameters())).ShouldNotBeNull();
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(products[1], 1), "GB");
            await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            _fixture.DbContext.ChangeTracker.Clear();
            await Shopper.SaveAddressAsync();
            UseCurrency(currency, rate, decimals);

            await ShouldChargeWhatTheSheetShowsAsync();
        }
        finally
        {
            (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode) = previous;
        }
    }

    /// <summary>
    /// The page converts its total as a whole and the order converts each unit. PayPal's own window shows the amount of the
    /// order, so the page's total must not stand in the way.
    /// </summary>
    [Theory]
    [InlineData("EUR", 1.07, 2, 10, 5)]
    [InlineData("GBP", 1.27, 2, 19.99, 3)]
    [InlineData("JPY", 0.0067, 0, 19.99, 3)]
    public async Task PayPalButton_IsNotRefusedForACentOnThePage(string currency, decimal rate, int decimals, decimal price, int quantity)
    {
        await Shopper.StartCheckoutAsync(price: price);
        await Shopper.ChangeQuantityAsync(quantity);
        UseCurrency(currency, rate, decimals);
        var gateway = ExpressCheckoutTestDriver.CreateGateway("paypal");
        gateway.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.HostedFields("paypal", "applepay", "/a.js", "/s.js", sessionId: "ORDER12345"));
        _express.Use(gateway.Object);
        await using var db = _fixture.CreateDbContext();
        var basket = await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == Shopper.BasketId);
        var pageTotal = basket.GetDisplayAmounts(
            await _fixture.GetService<IStorefrontContextService>().GetDisplayContextAsync(),
            _fixture.GetService<ICurrencyService>()).Total;

        var answer = (await _express.CreateService().CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "paypal",
            MethodAlias = "applepay",
            Amount = pageTotal,
            Currency = currency
        })).Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();

        answer.Success.ShouldBeTrue($"The page shows {pageTotal}. {answer.ErrorMessage}");
    }

    private async Task ShouldChargeWhatTheSheetShowsAsync()
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var quote = (await _express.CreateService().QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "GB",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            TownCity = "London"
        })).Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote.Success.ShouldBeTrue(quote.ErrorMessage);
        foreach (var hasCustomer in new[] { false, true })
        {
            var intent = await _express.CreateIntentAsync(quote.Total, hasCustomer, quote.CurrencyCode);
            intent.Success.ShouldBeTrue($"The sheet shows {quote.Total}. {intent.ErrorMessage}");
            intent.Amount.ShouldBe(quote.Total, $"with an order: {hasCustomer}");
        }
    }

    private async Task AddFromOtherWarehousesAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var checkout = _fixture.GetService<ICheckoutService>();
        List<Merchello.Core.Products.Models.Product> products = [];
        for (var i = 1; i <= 2; i++)
        {
            var warehouse = builder.CreateWarehouse($"Extra {i}", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            builder.CreateShippingOption($"Post {i}", warehouse, fixedCost: 2.50m);
            var root = builder.CreateProductRoot($"Hat {i}", builder.CreateTaxGroup($"None {i}", 0m));
            var product = builder.CreateProduct($"Hat {i}", root, 10m);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
            products.Add(product);
        }

        await builder.SaveChangesAsync();
        Basket basket = (await checkout.GetBasket(new GetBasketParameters())).ShouldNotBeNull();
        foreach (var product in products)
        {
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "GB");
        }

        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.DbContext.ChangeTracker.Clear();
        await Shopper.SaveAddressAsync();
    }

    /// <summary>The rate is presentment to store.</summary>
    private void UseCurrency(string code, decimal rate, int decimals) => _express.UseCurrency(code, rate, decimals);
}
