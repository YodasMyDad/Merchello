using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// In a foreign currency the checkout shows exactly what the order costs, and its rows add up to it. The order converts
/// every price, and each delivery, on its own; converting the total of the basket gives a cent more or less now and then.
/// </summary>
[Collection("Integration Tests")]
public class ShownTotalIsOrderTotalTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Provider = "test-pay";
    private const string Method = "later";
    private static readonly Dictionary<string, decimal> PerPound = new() { ["GBP"] = 1m, ["EUR"] = 1.1737m, ["JPY"] = 191.37m, ["KWD"] = 0.4013m };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task AnyBasket_ShowsWhatItsOrderCosts(int seed)
    {
        var random = new Random(seed);
        List<string> differences = [];
        for (var i = 0; i < 12; i++)
        {
            await RunAsync(random, async (shop, name) =>
            {
                var basket = await shop.FillAsync(random);
                name += await shop.DiscountAsync(basket, random);
                var session = await shop.OpenCheckoutAsync(basket);
                basket = await LoadAsync(basket.Id);

                var shown = Show(basket, shop);
                var order = await shop.OrderAsync(basket, session);

                if (shown.DisplayTotal != order.Total)
                {
                    differences.Add($"seed {seed} {i} {name}: shown {shown.DisplayTotal}, order {order.Total}");
                }

                // One product with a discount, shown with tax: its row stays the price on its page, so the rows can be a cent off
                var isOnePricedRow = shop.ShowsTax && basket.LineItems.Count(li => li.LineItemType == LineItemType.Product) == 1 && shown.DisplayDiscount > 0m;
                if (AddRows(shown) != shown.DisplayTotal && !isOnePricedRow)
                {
                    differences.Add($"seed {seed} {i} {name}: rows {AddRows(shown)}, total {shown.DisplayTotal}");
                }
            });
        }

        differences.ShouldBeEmpty(string.Join(Environment.NewLine, differences));
    }

    /// <summary>
    /// Totals kept from another calculation are never shown: not for another currency or rate, and not when the basket changed.
    /// </summary>
    [Fact]
    public async Task KeptTotals_AreOnlyUsedForTheBasketTheyBelongTo()
    {
        await RunAsync(new Random(1), async (shop, _) =>
        {
            var basket = await shop.FillAsync(new Random(1));
            var currencies = fixture.GetService<ICurrencyService>();
            var context = CreateContext(shop);
            OrderCurrencyTotals.ForDisplay(basket, context, currencies).ShouldNotBeNull().Context.ExchangeRate.ShouldBe(1m);

            OrderCurrencyTotals.ForDisplay(basket, context with { CurrencyCode = "USD" }, currencies).ShouldBeNull();
            OrderCurrencyTotals.ForDisplay(basket, context with { ExchangeRate = context.ExchangeRate * 1.001m }, currencies).ShouldBeNull();
            OrderCurrencyTotals.ForDisplay(basket, context with { CurrencyCode = "GBP", ExchangeRate = 1m }, currencies).ShouldBeNull();
            basket.Total += 1m;
            OrderCurrencyTotals.ForDisplay(basket, context, currencies).ShouldBeNull();
        }, "EUR");
    }

    private CheckoutBasketDto Show(Basket basket, Shop shop) =>
        new CheckoutDtoMapper(
                fixture.GetService<IStorefrontContextService>(),
                fixture.GetService<ICurrencyService>(),
                fixture.GetService<IOptions<MerchelloSettings>>())
            .MapBasketToDto(basket, CreateContext(shop));

    private StorefrontDisplayContext CreateContext(Shop shop)
    {
        var info = fixture.GetService<ICurrencyService>().GetCurrency(shop.Currency);
        return new StorefrontDisplayContext(
            shop.Currency, info.Symbol, info.DecimalPlaces, shop.Rate, "GBP", shop.ShowsTax, shop.Country, null, shop.DeliveryTax > 0m, shop.DeliveryTax,
            ShippingTaxMode.FixedRate) { CatalogPricesIncludeTax = shop.IsGross, ShippingPricesIncludeTax = shop.IsDeliveryGross, CrossBorderHomeTaxCountryCode = shop.ReplacesHomeTax ? "GB" : null };
    }

    private static decimal AddRows(CheckoutBasketDto shown) => shown.DisplayPricesIncTax
        ? shown.TaxInclusiveDisplaySubTotal - (shown.TaxInclusiveDisplayDiscount > 0m ? shown.TaxInclusiveDisplayDiscount : shown.DisplayDiscount) + shown.DisplayShipping + shown.DisplayPaymentFee
        : shown.DisplaySubTotal - shown.DisplayDiscount + shown.DisplayShipping + shown.DisplayPaymentFee + shown.DisplayTax;

    private async Task<Basket> LoadAsync(Guid id)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == id);
    }

    private async Task RunAsync(Random random, Func<Shop, string, Task> test, string? currency = null)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.MockHttpContext.ClearSession();
        fixture.MockHttpContext.HttpContext!.Items.Clear();
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.EnableCrossBorderDynamicVat);
        try
        {
            currency ??= new[] { "EUR", "JPY", "KWD" }[random.Next(3)];
            var rate = PerPound[currency];
            var isGross = random.Next(2) == 0;
            var isDeliveryGross = isGross && random.Next(2) == 0;
            var (country, replacesHomeTax) = (random.Next(2) == 0 ? "GB" : "DE", isGross && random.Next(2) == 0);
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.EnableCrossBorderDynamicVat) =
                ("GBP", isGross, isDeliveryGross, "GB", "GB", replacesHomeTax);
            fixture.SetExchangeRate("GBP", currency, rate);
            fixture.SetExchangeRate(currency, "GBP", 1m / rate);
            var deliveryTax = random.Next(2) * 20m;
            fixture.TaxProviderManagerMock
                .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(deliveryTax));
            var shop = new Shop(fixture, currency, rate, isGross, isDeliveryGross, deliveryTax, ShowsTax: isGross || random.Next(2) == 0, country, replacesHomeTax);
            var name = $"{country} {(replacesHomeTax ? "destination VAT " : "")}{currency} gross {isGross}/{isDeliveryGross} delivery tax {deliveryTax} shows tax {shop.ShowsTax}" + await shop.StockAsync(random);
            await test(shop, name);
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.EnableCrossBorderDynamicVat) = previous!;
            fixture.ResetMocks();
        }
    }

    private sealed record Shop(
        ServiceTestFixture Fixture, string Currency, decimal Rate, bool IsGross, bool IsDeliveryGross, decimal DeliveryTax, bool ShowsTax, string Country, bool ReplacesHomeTax)
    {
        private readonly List<Product> _products = [];
        private Customer? _customer;
        private bool _hasFee;

        private ICheckoutService Checkout => Fixture.GetService<ICheckoutService>();

        /// <summary>One to three products, each in a warehouse of its own, so one to three orders with their own delivery.</summary>
        public async Task<string> StockAsync(Random random)
        {
            var builder = Fixture.CreateDataBuilder();
            var name = string.Empty;
            for (var i = random.Next(1, 4); i > 0; i--)
            {
                var (price, delivery, tax) = (random.Next(100, 20000) / 100m, random.Next(0, 1500) / 100m, random.Next(3) * 10m);
                var warehouse = builder.CreateWarehouse($"W{i}", "GB");
                builder.AddServiceRegion(warehouse, "GB");
                builder.AddServiceRegion(warehouse, "DE");
                builder.CreateShippingOption($"Post {i}", warehouse, fixedCost: delivery);
                var taxGroup = builder.CreateTaxGroup($"T{i}", tax);
                taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = tax });
                taxGroup.Rates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = tax * 0.95m });
                var root = builder.CreateProductRoot($"P{i}", taxGroup);
                var product = builder.CreateProduct($"P{i}", root, price);
                product.Sku = $"P{i}";
                builder.AddWarehouseToProductRoot(root, warehouse);
                builder.CreateProductWarehouse(product, warehouse, stock: 1000);
                _products.Add(product);
                name += $" + {price} at {tax}% (delivery {delivery})";
            }

            _customer = builder.CreateCustomer("a@example.com");
            if (random.Next(4) == 0)
            {
                (_customer.TaxExempt, _customer.MemberKey) = (true, Guid.NewGuid());
                name += " exempt";
            }

            var feeTax = builder.CreateTaxGroup("Fee", 20m);
            await builder.SaveChangesAsync();
            Fixture.DbContext.ChangeTracker.Clear();
            if (random.Next(2) == 0)
            {
                var (type, amount) = (random.Next(2) == 0 ? PaymentFeeType.FixedAmount : PaymentFeeType.Percentage, random.Next(50, 700) / 100m);
                OfferPaymentWithFee(type, amount, random.Next(2) == 0 ? feeTax.Id : null);
                name += $" fee {type} {amount}";
            }

            return name;
        }

        public async Task<Basket> FillAsync(Random random)
        {
            var basket = Checkout.CreateBasket(Currency);
            basket.CustomerId = _customer!.Id;
            basket.ShippingAddress.CountryCode = Country;
            foreach (var product in _products)
            {
                await Checkout.AddToBasketAsync(basket, Checkout.CreateLineItem(product, random.Next(1, 8)), Country);
            }

            await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            Fixture.DbContext.ChangeTracker.Clear();
            return basket;
        }

        public async Task<string> DiscountAsync(Basket basket, Random random)
        {
            var kind = random.Next(3);
            if (kind == 0)
            {
                return string.Empty;
            }

            var type = kind == 1 ? DiscountValueType.Percentage : DiscountValueType.FixedAmount;
            var value = kind == 1 ? random.Next(1, 60) : random.Next(1, 90) / 100m;
            (await Fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
            {
                Name = "SALE", Code = "SALE", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Code, ValueType = type, Value = value,
                StartsAt = DateTime.UtcNow.AddHours(-1)
            })).Success.ShouldBeTrue();
            var applied = await Fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, "SALE", Country);
            applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
            await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = applied.ResultObject! });
            Fixture.DbContext.ChangeTracker.Clear();
            return $" {type} discount {value}";
        }

        /// <summary>Address, delivery and, when there is one, the payment method with the fee.</summary>
        public async Task<CheckoutSession> OpenCheckoutAsync(Basket basket)
        {
            var address = new AddressDto { Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Town", PostalCode = Country == "GB" ? "N1 1AA" : "10115", CountryCode = Country };
            (await Checkout.SaveAddressesAsync(new SaveAddressesParameters
            {
                Basket = basket, Email = "a@example.com", BillingAddress = address, ShippingSameAsBilling = true
            })).Success.ShouldBeTrue();
            var opened = await Checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
            {
                Basket = (await Checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id })).ShouldNotBeNull(),
                CountryCode = Country,
                AutoSelectShipping = true
            });
            opened.Success.ShouldBeTrue();
            opened.ResultObject!.GroupingResult.Groups.Count.ShouldBe(_products.Count);
            if (_hasFee)
            {
                // The page asks for the total again without naming the deliveries
                var chosen = opened.ResultObject.Basket;
                await Checkout.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = chosen, CountryCode = Country, SelectedPaymentProviderAlias = Provider, SelectedPaymentMethodAlias = Method,
                    ShippingAmountOverride = opened.ResultObject.CombinedShippingTotal
                });
                await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = chosen });
            }

            Fixture.DbContext.ChangeTracker.Clear();
            return await Fixture.GetService<ICheckoutSessionService>().GetSessionAsync(basket.Id);
        }

        public async Task<Invoice> OrderAsync(Basket basket, CheckoutSession session)
        {
            if (_hasFee)
            {
                (session.SelectedPaymentProviderAlias, session.SelectedPaymentMethodAlias) = (Provider, Method);
            }

            var created = await Fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);
            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
            created.ResultObject!.CurrencyCode.ShouldBe(Currency);
            Fixture.DbContext.ChangeTracker.Clear();
            return created.ResultObject;
        }

        private void OfferPaymentWithFee(PaymentFeeType type, decimal amount, Guid? taxGroupId)
        {
            _hasFee = true;
            var provider = new Mock<IPaymentProvider>();
            provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Provider, DisplayName = Provider });
            provider.Setup(p => p.GetAvailablePaymentMethods()).Returns(
                [new PaymentMethodDefinition { Alias = Method, DisplayName = "Pay later", MethodType = PaymentMethodTypes.Cards, IntegrationType = PaymentIntegrationType.HostedFields }]);
            var setting = new PaymentProviderSetting { ProviderAlias = Provider, DisplayName = Provider, IsEnabled = true };
            setting.SetMethodSettings([new PaymentMethodSetting { MethodAlias = Method, IsEnabled = true, FeeType = type, FeeAmount = amount, FeeTaxGroupId = taxGroupId }]);
            Fixture.PaymentProviderManagerMock
                .Setup(x => x.GetProviderAsync(Provider, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting));
        }
    }
}
