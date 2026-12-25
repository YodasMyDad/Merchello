using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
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
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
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
    /// The same with the tax of a provider, and with what the shop's own code adds or takes off: before tax, with or without
    /// tax, as an amount or as a share of the total, and after tax. Some lines can be priced with tax and others without.
    /// </summary>
    [Theory]
    [InlineData(1, true, false, null)]
    [InlineData(2, true, false, "GBP")]
    [InlineData(3, false, true, null)]
    [InlineData(4, false, true, "GBP")]
    [InlineData(5, true, true, null)]
    [InlineData(6, true, true, "GBP")]
    public async Task AnyBasket_WithProviderTaxOrPriceAdjusters_ShowsWhatItsOrderCosts(
        int seed, bool hasTaxProvider, bool hasAdjusters, string? currency)
    {
        AssemblyManager.AddAssembly(typeof(TestPriceAdjuster).Assembly);
        var random = new Random(seed);
        List<string> differences = [];
        for (var i = 0; i < 24; i++)
        {
            await RunAsync(random, async (shop, name) =>
            {
                List<TaxCalculationRequest> asked = [];
                if (hasTaxProvider)
                {
                    UseTaxProvider(asked);
                }

                if (hasAdjusters)
                {
                    name += UseAdjusters(random);
                }

                var basket = await shop.FillAsync(random, isMixed: random.Next(3) == 0);
                name += (basket.LineItems.Select(li => li.GetOwnPricesIncludeTax()).Distinct().Count() > 1 ? " mixed prices" : "") + await shop.DiscountAsync(basket, random);
                var session = await shop.OpenCheckoutAsync(basket);
                basket = await LoadAsync(basket.Id);

                var shown = Show(basket, shop);
                var order = await shop.OrderAsync(basket, session);

                if (shown.DisplayTotal != order.Total)
                {
                    differences.Add($"seed {seed} {i} {name}: shown {shown.DisplayTotal}, order {order.Total}; tax {shown.DisplayTax} and {order.Tax}, discount {shown.DisplayDiscount} and {order.Discount}");
                }
            }, currency);
        }

        differences.ShouldBeEmpty($"{differences.Count} of 24{Environment.NewLine}{string.Join(Environment.NewLine, differences)}");
    }

    /// <summary>
    /// A card form that is opened for any basket can be charged as long as nothing changes, also after the page saved the same
    /// address and delivery again, and no longer once the shopper has one more of an item.
    /// </summary>
    [Theory]
    [InlineData(1, false, false, null)]
    [InlineData(2, false, false, "GBP")]
    [InlineData(3, true, false, null)]
    [InlineData(4, true, false, "GBP")]
    [InlineData(5, false, true, null)]
    [InlineData(6, false, true, "GBP")]
    [InlineData(7, true, true, "GBP")]
    public async Task AnyBasket_CanBeChargedUntilItChanges(int seed, bool hasTaxProvider, bool hasAdjusters, string? currency)
    {
        AssemblyManager.AddAssembly(typeof(TestPriceAdjuster).Assembly);
        var random = new Random(seed);
        List<string> wrong = [];
        for (var i = 0; i < 20; i++)
        {
            await RunAsync(random, async (shop, name) =>
            {
                if (hasTaxProvider)
                {
                    UseTaxProvider([]);
                }

                name = $"seed {seed} {i} {name}" + (hasAdjusters ? UseAdjusters(random) : string.Empty);
                var basket = await shop.FillAsync(random, isMixed: random.Next(3) == 0);
                name += await shop.DiscountInManyWaysAsync(basket, random);
                await shop.OpenCheckoutAsync(basket);
                var shopper = new CheckoutPaymentTestDriver(fixture, existingBasketId: basket.Id);
                var (provider, method) = shop.PaymentMethod;
                var shown = Show(await LoadAsync(basket.Id), shop).DisplayTotal;

                var form = await shopper.OpenPaymentFormAsync(provider, method, orderTotalShown: shown);
                if (!form.Success)
                {
                    wrong.Add($"{name}: no form for {shown}: {form.ErrorMessage}");
                    return;
                }

                if (!(await shopper.CheckAsync(form, method, provider, shown)).IsCurrent)
                {
                    wrong.Add($"{name}: refused, but nothing changed");
                }

                await shop.OpenCheckoutAsync(await LoadAsync(basket.Id));
                if (!(await shopper.CheckAsync(form, method, provider)).IsCurrent)
                {
                    wrong.Add($"{name}: refused after saving the same again");
                }

                basket = await LoadAsync(basket.Id);
                var line = basket.LineItems.First(li => li.LineItemType == LineItemType.Product);
                await fixture.GetService<ICheckoutService>().UpdateLineItemQuantity(line.Id, line.Quantity + 1, shop.Country);
                fixture.DbContext.ChangeTracker.Clear();
                if ((await shopper.CheckAsync(form, method, provider)).IsCurrent)
                {
                    wrong.Add($"{name}: not refused for one more item");
                }
            }, currency);
        }

        wrong.ShouldBeEmpty($"{wrong.Count} wrong{Environment.NewLine}{string.Join(Environment.NewLine, wrong)}");
    }

    /// <summary>
    /// Every answer of a tax provider costs the shop money. A basket needs one, for the amounts that its order will have.
    /// </summary>
    [Theory]
    [InlineData("GBP")]
    [InlineData("EUR")]
    public async Task TaxProvider_IsAskedOnceForABasket_WithWhatTheOrderAsks(string currency)
    {
        AssemblyManager.AddAssembly(typeof(TestPriceAdjuster).Assembly);
        await RunAsync(new Random(1), async (shop, _) =>
        {
            List<TaxCalculationRequest> asked = [];
            UseTaxProvider(asked);
            TestPriceAdjusters.Price = _ => [TestPriceAdjusters.Create(2.35m, isTaxable: true)];
            var basket = await shop.FillAsync(new Random(1));
            var session = await shop.OpenCheckoutAsync(basket);
            basket = await LoadAsync(basket.Id);
            asked.Clear();

            await fixture.GetService<ICheckoutService>().CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = shop.Country });
            asked.Count.ShouldBe(1);
            await shop.OrderAsync(basket, session);
            asked.Count.ShouldBe(4); // The automatic discounts of the basket are refreshed first, which asks before and after

            (asked[0].CurrencyCode, asked[0].ShippingAmount).ShouldBe((asked[^1].CurrencyCode, asked[^1].ShippingAmount));
            asked[0].CurrencyCode.ShouldBe(currency);
            asked[0].LineItems.Select(li => (li.Sku, li.Amount, li.Quantity)).Order().ShouldBe(asked[^1].LineItems.Select(li => (li.Sku, li.Amount, li.Quantity)).Order());
            asked[0].LineItems.ShouldContain(li => li.Sku == "ADJ-TEST-HANDLING");
        }, currency);
    }

    /// <summary>
    /// The order takes over what the shopper saw. A share of the total can be a cent off when it is worked out again from the
    /// amounts of the order, and an adjuster can depend on the time.
    /// </summary>
    [Fact]
    public async Task Order_KeepsTheAdjustmentsThatWereShown_UnlessTheBasketChanged()
    {
        AssemblyManager.AddAssembly(typeof(TestPriceAdjuster).Assembly);
        await RunAsync(new Random(1), async (shop, _) =>
        {
            TestPriceAdjusters.Price = _ => [TestPriceAdjusters.Create(5m)];
            var basket = await shop.FillAsync(new Random(1));
            await shop.OpenCheckoutAsync(basket);
            basket = await LoadAsync(basket.Id);
            ShownPriceAdjustments.Read(basket).ShouldNotBeNull().PriceAdjustments.ShouldHaveSingleItem().Amount.ShouldBe(5m);
            basket.LineItems.ShouldNotContain(li => li.Sku == "ADJ-TEST-HANDLING");

            TestPriceAdjusters.Price = _ => [TestPriceAdjusters.Create(9m)];
            basket.Total += 1m;
            ShownPriceAdjustments.Read(basket).ShouldBeNull();
            basket.Total -= 1m;
            ShownPriceAdjustments.Read(basket).ShouldNotBeNull();

            await fixture.GetService<ICheckoutService>().CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = shop.Country });
            ShownPriceAdjustments.Read(basket).ShouldNotBeNull().PriceAdjustments.ShouldHaveSingleItem().Amount.ShouldBe(9m);

            TestPriceAdjusters.Price = null;
            await fixture.GetService<ICheckoutService>().CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = shop.Country });
            ShownPriceAdjustments.Read(basket).ShouldBeNull();
        }, "GBP");
    }

    private static string UseAdjusters(Random random)
    {
        var (kind, amount, isTaxable) = (random.Next(4), random.Next(1, 900) / 100m, random.Next(2) == 0);
        TestPriceAdjusters.Price = kind switch
        {
            0 => null,
            1 => _ => [TestPriceAdjusters.Create(amount, isTaxable)],
            2 => _ => [TestPriceAdjusters.Create(-amount, isTaxable), TestPriceAdjusters.Create(amount / 2m, !isTaxable, "test-packing")],
            _ => context => [TestPriceAdjusters.Create(context.Total * 0.0137m, isTaxable)]
        };
        var after = random.Next(3);
        TestPriceAdjusters.Amount = after switch
        {
            0 => null,
            1 => context => [TestPriceAdjusters.Create(Math.Ceiling(context.Total) - context.Total, alias: "test-charity")],
            _ => context => [TestPriceAdjusters.Create(-context.Total * 0.0211m, alias: "test-credit")]
        };
        return $" adjuster {kind} {amount} taxed {isTaxable}, after tax {after}";
    }

    /// <summary>A provider with rates of its own, which rounds each line.</summary>
    private void UseTaxProvider(List<TaxCalculationRequest> asked)
    {
        var provider = new Mock<ITaxProvider>();
        provider.Setup(x => x.Metadata).Returns(new TaxProviderMetadata("test-tax", "Test tax", null, null, true, false));
        provider.Setup(x => x.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TaxCalculationRequest request, CancellationToken _) =>
            {
                asked.Add(request);
                var lines = request.LineItems.Select(li =>
                {
                    var rate = li.IsTaxable ? li.Sku == "P1" ? 7.25m : 19.6m : 0m;
                    return new LineTaxResult
                    {
                        LineItemId = li.LineItemId, Sku = li.Sku, TaxRate = request.IsTaxExempt ? 0m : rate, IsTaxable = li.IsTaxable,
                        TaxAmount = Tax(li.Amount * li.Quantity, rate, li.PricesIncludeTax ?? request.PricesIncludeTax)
                    };
                }).ToList();
                var shipping = Tax(request.ShippingAmount, 19.6m, request.ShippingPricesIncludeTax);
                return TaxCalculationResult.Successful(lines.Sum(l => l.TaxAmount) + shipping, lines, shipping);

                decimal Tax(decimal amount, decimal rate, bool isIncluded) => request.IsTaxExempt
                    ? 0m
                    : fixture.GetService<ICurrencyService>().Round(isIncluded ? amount - (amount / (1m + (rate / 100m))) : amount * rate / 100m, request.CurrencyCode);
            });
        fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider.Object, new TaxProviderSetting { ProviderKey = "test-tax", IsEnabled = true }, configuration: null));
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
            (TestPriceAdjusters.Price, TestPriceAdjusters.Amount) = (null, null);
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

        public async Task<Basket> FillAsync(Random random, bool isMixed = false)
        {
            var basket = Checkout.CreateBasket(Currency);
            basket.CustomerId = _customer!.Id;
            basket.ShippingAddress.CountryCode = Country;
            foreach (var product in _products)
            {
                var line = Checkout.CreateLineItem(product, random.Next(1, 8));
                if (isMixed && product == _products[^1])
                {
                    line.SetPricesIncludeTax(!IsGross); // From a price list of the other kind
                }

                await Checkout.AddToBasketAsync(basket, line, Country);
            }

            await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            Fixture.DbContext.ChangeTracker.Clear();
            return basket;
        }

        public (string Provider, string Method) PaymentMethod => _hasFee ? (ShownTotalIsOrderTotalTests.Provider, ShownTotalIsOrderTotalTests.Method) : ("stripe", "cards");

        /// <summary>None to three discounts: with a code or automatic, on the order, an item or the delivery, or a free item.</summary>
        public async Task<string> DiscountInManyWaysAsync(Basket basket, Random random)
        {
            var name = string.Empty;
            for (var i = random.Next(4); i > 0; i--)
            {
                var category = (DiscountCategory)random.Next(4);
                var (isCode, isPercentage) = (random.Next(2) == 0, random.Next(2) == 0);
                var value = isPercentage ? random.Next(1, 40) : random.Next(1, 300) / 100m;
                var item = _products[random.Next(_products.Count)].Id;
                (await Fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
                {
                    Name = $"SALE{i}", Code = isCode ? $"SALE{i}" : null, Category = category, Method = isCode ? DiscountMethod.Code : DiscountMethod.Automatic,
                    ValueType = category == DiscountCategory.FreeShipping ? DiscountValueType.Free : isPercentage ? DiscountValueType.Percentage : DiscountValueType.FixedAmount,
                    Value = category == DiscountCategory.FreeShipping ? 0m : value, StartsAt = DateTime.UtcNow.AddHours(-1),
                    CanCombineWithOrderDiscounts = true, CanCombineWithProductDiscounts = true, CanCombineWithShippingDiscounts = true,
                    TargetRules = category == DiscountCategory.AmountOffProducts
                        ? [new CreateDiscountTargetRuleParameters { TargetType = DiscountTargetType.SpecificProducts, TargetIds = [item] }]
                        : null,
                    FreeShippingConfig = category == DiscountCategory.FreeShipping ? new CreateFreeShippingParameters() : null,
                    BuyXGetYConfig = category == DiscountCategory.BuyXGetY
                        ? new CreateBuyXGetYParameters
                        {
                            BuyTriggerValue = 1, BuyTargetType = DiscountTargetType.AllProducts, GetQuantity = 1, GetTargetType = DiscountTargetType.AllProducts,
                            GetValueType = DiscountValueType.Percentage, GetValue = 50m
                        }
                        : null
                })).Success.ShouldBeTrue();
                if (isCode)
                {
                    // A code can be refused, for example next to a better discount. The basket then stays as it is.
                    var applied = await Fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, $"SALE{i}", Country);
                    basket = applied.ResultObject ?? basket;
                }

                name += $" {(isCode ? "code" : "automatic")} {category} {value}{(isPercentage ? "%" : "")}";
            }

            basket = await Fixture.GetService<ICheckoutDiscountService>().RefreshAutomaticDiscountsAsync(basket, Country);
            await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            Fixture.DbContext.ChangeTracker.Clear();
            return $"{name} ({basket.LineItems.Count(li => li.LineItemType == LineItemType.Discount)} discount lines)";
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
            provider.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => PaymentSessionResult.HostedFields(Provider, Method, "/a.js", "/s.js", sessionId: Guid.NewGuid().ToString("N")));
            var setting = new PaymentProviderSetting { ProviderAlias = Provider, DisplayName = Provider, IsEnabled = true };
            setting.SetMethodSettings([new PaymentMethodSetting { MethodAlias = Method, IsEnabled = true, FeeType = type, FeeAmount = amount, FeeTaxGroupId = taxGroupId }]);
            Fixture.PaymentProviderManagerMock
                .Setup(x => x.GetProviderAsync(Provider, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting));
        }
    }
}
