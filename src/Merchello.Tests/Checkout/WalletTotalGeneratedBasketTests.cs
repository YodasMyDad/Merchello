using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The amount that the page gets for a wallet is the amount of the order, whatever is in the basket. The baskets are random,
/// but the same in every run.
/// </summary>
[Collection("Integration Tests")]
public class WalletTotalGeneratedBasketTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int Baskets = 12;

    [Theory]
    [InlineData("USD", 1, 2)]
    [InlineData("EUR", 1.07, 2)]
    [InlineData("GBP", 1.27, 2)]
    [InlineData("JPY", 0.0067, 0)]
    [InlineData("KWD", 3.25, 3)]
    public async Task PageGetsTheAmountOfTheOrder(string currency, decimal rate, int decimals)
    {
        var random = new Random(StableSeed(currency));
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var previous = (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry);
        List<string> differences = [];
        try
        {
            for (var i = 0; i < Baskets; i++)
            {
                var express = new ExpressCheckoutTestDriver(fixture);
                var stripe = new FakeStripeApi { NextStatus = "requires_payment_method" };
                express.Use(await stripe.CreateProviderAsync());
                fixture.PaymentProviderManagerMock
                    .Setup(m => m.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new PaymentMethodDto { ProviderAlias = "stripe", MethodAlias = "applepay", DisplayName = "Apple Pay" }]);
                (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) =
                    (random.Next(2) == 0, random.Next(2) == 0, "GB", "GB");
                if (random.Next(2) == 0)
                {
                    fixture.TaxProviderManagerMock
                        .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));
                }

                var name = $"{currency} {i}: gross {settings.PricesIncludeTax}/{settings.ShippingPricesIncludeTax}, " +
                           await FillAsync(express.Shopper, random);
                express.UseCurrency(currency, rate, decimals);
                var fee = random.Next(2) * random.Next(1, 500) / 100m;

                differences.AddRange(await CompareAsync(express, currency, fee, name));
            }
        }
        finally
        {
            (settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = previous;
            new ExpressCheckoutTestDriver(fixture).ForgetCurrency();
        }

        differences.ShouldBeEmpty(string.Join(Environment.NewLine, differences));
    }

    /// <summary>What the page gets when it loads, and for an address in the wallet, next to what the order costs.</summary>
    private async Task<List<string>> CompareAsync(ExpressCheckoutTestDriver express, string currency, decimal fee, string name)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var basket = (await fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters())).ShouldNotBeNull();
        if (fee > 0m)
        {
            // Another method is chosen on the page, and it has a fee
            basket.PaymentFee = fee;
            basket.Total += fee;
        }

        var loaded = await express.CreateService().BuildExpressConfigFromBasketAsync(basket);
        fixture.DbContext.ChangeTracker.Clear();
        var asked = await express.CreateService().GetExpressCheckoutConfigAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var quote = (await express.CreateService().QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "GB",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            TownCity = "London"
        })).Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote.Success.ShouldBeTrue(quote.ErrorMessage);
        if (quote.Total == 0m)
        {
            return [];
        }

        var withoutOrder = await express.CreateIntentAsync(quote.Total, hasCustomer: false, currency);
        var withOrder = await express.CreateIntentAsync(quote.Total, hasCustomer: true, currency);
        var order = (await express.LoadOrderAsync()).Total;

        return new (string Source, decimal? Amount)[]
            {
                ("page", loaded.Amount),
                ("express-config", asked.Amount),
                ("quote", quote.Total),
                ("payment without order", withoutOrder.Amount ?? withoutOrder.Total),
                ("payment", withOrder.Amount ?? withOrder.Total)
            }
            .Where(x => x.Amount != order)
            .Select(x => $"{name}, fee {fee}: {x.Source} {x.Amount}, order {order}")
            .ToList();
    }

    private async Task<string> FillAsync(CheckoutPaymentTestDriver shopper, Random random)
    {
        decimal[] taxRates = [0m, 5.5m, 8.875m, 20m];
        var price = random.Next(1, 20000) / 100m;
        var quantity = random.Next(1, 6);
        var taxRate = taxRates[random.Next(taxRates.Length)];
        await shopper.StartCheckoutAsync(price: price, taxRate: taxRate);
        await shopper.ChangeQuantityAsync(quantity);
        var name = $"{quantity} x {price} at {taxRate}%";

        var checkout = fixture.GetService<ICheckoutService>();
        var builder = fixture.CreateDataBuilder();
        List<(Product Product, int Quantity)> extra = [];
        for (var i = random.Next(3); i > 0; i--)
        {
            var delivery = random.Next(0, 1500) / 100m;
            var extraPrice = random.Next(1, 9000) / 100m;
            var extraRate = taxRates[random.Next(taxRates.Length)];
            var warehouse = builder.CreateWarehouse($"Extra {i}", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            builder.CreateShippingOption($"Post {i}", warehouse, fixedCost: delivery);
            var root = builder.CreateProductRoot($"Hat {i}", builder.CreateTaxGroup($"Tax {i}", extraRate));
            var product = builder.CreateProduct($"Hat {i}", root, extraPrice);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
            extra.Add((product, random.Next(1, 4)));
            name += $" + {extra[^1].Quantity} x {extraPrice} at {extraRate}% (delivery {delivery})";
        }

        await builder.SaveChangesAsync();
        var basket = (await checkout.GetBasket(new GetBasketParameters())).ShouldNotBeNull();
        foreach (var (product, count) in extra)
        {
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, count), "GB");
        }

        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        name += await DiscountAsync(basket, random);
        fixture.DbContext.ChangeTracker.Clear();
        await shopper.SaveAddressAsync();
        return name;
    }

    private async Task<string> DiscountAsync(Basket basket, Random random)
    {
        var kind = random.Next(3);
        if (kind == 0)
        {
            return string.Empty;
        }

        var valueType = kind == 1 ? DiscountValueType.Percentage : DiscountValueType.FixedAmount;
        var value = kind == 1 ? random.Next(1, 60) : random.Next(1, 500) / 100m;
        (await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "SALE",
            Code = "SALE",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = valueType,
            Value = value,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        })).Success.ShouldBeTrue();
        var discounted = await fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, "SALE", "GB");
        discounted.Success.ShouldBeTrue(string.Join("; ", discounted.Messages.Select(m => m.Message)));
        await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = discounted.ResultObject! });
        return $", {valueType} discount {value}";
    }

    private static int StableSeed(string text) => text.Aggregate(17, (hash, c) => (hash * 31) + c);
}
