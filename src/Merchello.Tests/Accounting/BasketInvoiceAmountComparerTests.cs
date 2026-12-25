using Merchello.Core;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

public class BasketInvoiceAmountComparerTests
{
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    public static TheoryData<string, string, decimal, decimal> ForeignCurrencies => new()
    {
        { "USD", "EUR", 1.1612m, 10.01m },
        { "GBP", "JPY", 0.00512345m, 19.99m },
        { "GBP", "KWD", 2.4317m, 19.99m },
        { "JPY", "EUR", 163.37m, 1255m },
        { "KWD", "GBP", 0.41123456m, 4.255m }
    };

    [Theory]
    [MemberData(nameof(ForeignCurrencies))]
    public void UnchangedForeignBasket_Matches_AtAnyQuantity(string storeCurrency, string shopperCurrency, decimal pricingExchangeRate, decimal price)
    {
        foreach (var quantity in new[] { 1, 10, 97, 1000 })
        {
            var basket = CreateBasket(storeCurrency, price, quantity);
            BasketInvoiceAmountComparer.AmountsMatch(basket, CreateInvoice(basket, storeCurrency, shopperCurrency, pricingExchangeRate))
                .ShouldBeTrue($"quantity {quantity}");
        }
    }

    [Theory]
    [MemberData(nameof(ForeignCurrencies))]
    public void RealChanges_AreFound_EvenInALargeBasket(string storeCurrency, string shopperCurrency, decimal pricingExchangeRate, decimal price)
    {
        // The smallest change the shopper can see, or one store minor unit when that is larger.
        var storeMinorUnit = Currencies.FromMinorUnits(1, storeCurrency);
        var shopperStepInStoreCurrency = Currencies.FromMinorUnits(1, shopperCurrency) * pricingExchangeRate;
        var step = Math.Max(1m, Math.Ceiling(shopperStepInStoreCurrency / storeMinorUnit)) * storeMinorUnit;
        const int quantity = 1000;

        ShouldDiffer(b => b.LineItems[0].Amount += step, "unit price");
        ShouldDiffer(b => b.LineItems[0].Quantity--, "quantity");
        ShouldDiffer(b => b.Shipping += 3m * step, "shipping");
        ShouldDiffer(b => b.PaymentFee = 3m * step, "payment fee");
        ShouldDiffer(b => b.Tax = 0m, "tax");
        ShouldDiffer(b => b.Discount += b.SubTotal * 0.01m, "discount");

        void ShouldDiffer(Action<Basket> change, string what)
        {
            var basket = CreateBasket(storeCurrency, price, quantity);
            var invoice = CreateInvoice(basket, storeCurrency, shopperCurrency, pricingExchangeRate);
            change(basket);
            Recalculate(basket);
            BasketInvoiceAmountComparer.AmountsMatch(basket, invoice).ShouldBeFalse(what);
        }
    }

    [Fact]
    public void ChangedFixedPrice_IsFound_WhenTheStorePriceRoundsTheSame()
    {
        var basket = CreateBasket("GBP", 8.62m, 10);
        basket.LineItems[0].PresentmentUnitPriceOverride = 10.01m;
        basket.LineItems[0].ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = "EUR";
        var invoice = CreateInvoice(basket, "GBP", "EUR", 0.8612m);
        BasketInvoiceAmountComparer.AmountsMatch(basket, invoice).ShouldBeTrue();

        basket.LineItems[0].PresentmentUnitPriceOverride = 10.00m;

        BasketInvoiceAmountComparer.AmountsMatch(basket, invoice).ShouldBeFalse();
    }

    [Theory]
    [InlineData("GBP", 0.02, true)]
    [InlineData("GBP", 0.03, false)]
    [InlineData("JPY", 1, false)]
    [InlineData("KWD", 0.002, true)]
    [InlineData("KWD", 0.003, false)]
    public void SameCurrencyBasket_AllowsOnlyTwoMinorUnits(string currency, decimal difference, bool isMatch)
    {
        var basket = CreateBasket(currency, 100m, 10);
        var invoice = CreateInvoice(basket, currency, currency, null);

        basket.Total += difference;

        BasketInvoiceAmountComparer.AmountsMatch(basket, invoice).ShouldBe(isMatch);
    }

    private static Basket CreateBasket(string storeCurrency, decimal price, int quantity)
    {
        var basket = new Basket
        {
            Shipping = Currencies.Round(price / 2m, storeCurrency),
            LineItems =
            [
                new LineItem { LineItemType = LineItemType.Product, ProductId = Guid.NewGuid(), Sku = "SKU-1", Quantity = quantity, Amount = price, IsTaxable = true, TaxRate = 20m }
            ],
            Currency = storeCurrency
        };
        Recalculate(basket);
        return basket;
    }

    private static void Recalculate(Basket basket)
    {
        var line = basket.LineItems[0];
        var isTaxRemoved = basket.SubTotal > 0m && basket.Tax == 0m;
        basket.SubTotal = line.Amount * line.Quantity;
        basket.Tax = isTaxRemoved ? 0m : Currencies.Round((basket.SubTotal - basket.Discount) * 0.2m, basket.Currency!);
        basket.Total = basket.SubTotal - basket.Discount + basket.Tax + basket.Shipping + (basket.PaymentFee ?? 0m);
    }

    private static Invoice CreateInvoice(Basket basket, string storeCurrency, string shopperCurrency, decimal? pricingExchangeRate)
    {
        var rate = pricingExchangeRate ?? 1m;
        var basketLine = basket.LineItems[0];
        var unitPrice = basketLine.PresentmentUnitPriceOverride ?? Currencies.Round(basketLine.Amount / rate, shopperCurrency);
        var shipping = Currencies.Round(basket.Shipping / rate, shopperCurrency);
        var tax = Currencies.Round(unitPrice * basketLine.Quantity * 0.2m, shopperCurrency);
        var total = (unitPrice * basketLine.Quantity) + tax + shipping;
        decimal ToStore(decimal amount) => pricingExchangeRate.HasValue ? Currencies.Round(amount * rate, storeCurrency) : amount;
        return new Invoice
        {
            CurrencyCode = shopperCurrency,
            StoreCurrencyCode = storeCurrency,
            PricingExchangeRate = pricingExchangeRate,
            Tax = tax,
            TaxInStoreCurrency = ToStore(tax),
            Total = total,
            TotalInStoreCurrency = ToStore(total),
            DiscountInStoreCurrency = 0m,
            Orders =
            [
                new Order
                {
                    ShippingCost = shipping,
                    ShippingCostInStoreCurrency = ToStore(shipping),
                    LineItems =
                    [
                        new LineItem
                        {
                            LineItemType = LineItemType.Product,
                            ProductId = basketLine.ProductId,
                            Sku = basketLine.Sku,
                            Quantity = basketLine.Quantity,
                            Amount = unitPrice,
                            AmountInStoreCurrency = ToStore(unitPrice),
                            IsTaxable = true,
                            TaxRate = 20m
                        }
                    ]
                }
            ]
        };
    }
}
