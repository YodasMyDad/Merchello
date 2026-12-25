using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Services;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A payment method with a fee: the rows of the checkout (subtotal, discount, delivery, fee and, where it has its own row,
/// tax) add up to the total, and are the same rows the shopper sees after the order.
/// </summary>
[Collection("Integration Tests")]
public class CheckoutPaymentFeeRowsTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Provider = "test-pay";
    private const string Method = "later";
    private static readonly (string Currency, decimal Rate)[] Currencies = [("GBP", 1m), ("EUR", 1.17m), ("JPY", 191.37m), ("USD", 1.31m)];

    [Theory]
    [InlineData(false, true, false, 120, 12, 6, 138)]
    [InlineData(true, true, false, 120, 12, 6, 138)]
    [InlineData(false, false, false, 100, 10, 5, 138)] // the tax has its own row
    [InlineData(false, true, true, 100, 10, 5, 115)]
    [InlineData(true, true, true, 100, 10, 5, 115)]
    public async Task Fee_IsShownLikeTheOtherRows(
        bool isGross, bool displayPricesIncTax, bool isExempt, decimal subTotal, decimal shipping, decimal fee, decimal total)
    {
        await RunAsync(isGross, PaymentFeeType.FixedAmount, 5m, isTaxed: true, async shop =>
        {
            var basket = await FillAsync(shop, "GBP", isExempt, 10m, [(isGross ? 120m : 100m, 1, 20m)]);

            var shown = Show(basket, "GBP", 1m, displayPricesIncTax);

            (displayPricesIncTax ? shown.TaxInclusiveDisplaySubTotal : shown.DisplaySubTotal).ShouldBe(subTotal);
            shown.DisplayShipping.ShouldBe(shipping);
            shown.DisplayPaymentFee.ShouldBe(fee);
            shown.FormattedDisplayPaymentFee.ShouldBe($"£{fee:0.00}");
            shown.DisplayTotal.ShouldBe(total);
            shown.Total.ShouldBe(total);
            AddRows(shown).ShouldBe(total);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task RowsOfAnyBasket_AddUpToTheTotal(int seed)
    {
        var random = new Random(seed);
        for (var i = 0; i < 6; i++)
        {
            var isGross = random.Next(2) == 0;
            var feeType = random.Next(2) == 0 ? PaymentFeeType.FixedAmount : PaymentFeeType.Percentage;
            var isTaxed = random.Next(4) > 0;
            var amount = random.Next(50, 700) / 100m;
            await RunAsync(isGross, feeType, amount, isTaxed, async shop =>
            {
                for (var j = 0; j < 15; j++)
                {
                    var (currency, rate) = Currencies[random.Next(Currencies.Length)];
                    var isExempt = random.Next(4) == 0;
                    var delivery = random.Next(3) == 0 ? 0m : random.Next(100, 2000) / 100m;
                    var lines = Enumerable.Range(0, random.Next(1, 5))
                        .Select(_ => (random.Next(100, 20000) / 100m, random.Next(1, 6), random.Next(3) * 10m))
                        .ToList();
                    List<LineItem> discounts = [];
                    if (random.Next(3) == 0)
                    {
                        discounts.Add(CreateDiscount("GOODS", random.Next(1, 90) / 100m, null));
                    }

                    if (random.Next(3) == 0)
                    {
                        discounts.Add(CreateDiscount("FEE", random.Next(1, 50) / 100m, DiscountRewardType.PaymentFee));
                    }

                    var basket = await FillAsync(shop, currency, isExempt, delivery, lines, discounts);
                    if (discounts.All(d => d.Name != "FEE"))
                    {
                        basket.PaymentFee.ShouldNotBeNull();
                    }

                    foreach (var displayPricesIncTax in isGross ? [true] : new[] { true, false })
                    {
                        var shown = Show(basket, currency, rate, displayPricesIncTax);

                        AddRows(shown).ShouldBe(shown.DisplayTotal,
                            $"seed {seed} shop {i} basket {j}: gross={isGross} {feeType} {amount} taxed={isTaxed} {currency} exempt={isExempt} delivery={delivery} " +
                            $"lines={string.Join(", ", lines)} discounts={string.Join(", ", discounts.Select(d => $"{d.Name} {d.Amount}"))} inc={displayPricesIncTax} | " +
                            $"{shown.TaxInclusiveDisplaySubTotal} - {shown.TaxInclusiveDisplayDiscount} + {shown.DisplayShipping} + {shown.DisplayPaymentFee}, tax {shown.DisplayTax}");
                        shown.Total.ShouldBe(basket.Total);
                    }
                }
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterTheBasketIsReadAgain_TheRowsAreTheSame(bool isGross)
    {
        await RunAsync(isGross, PaymentFeeType.FixedAmount, 5m, isTaxed: true, async shop =>
        {
            var basket = await FillAsync(shop, "GBP", isExempt: false, 10m, [(100m, 1, 20m), (30m, 2, 20m)]);
            var before = Show(basket, "GBP", 1m, true);
            await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            fixture.DbContext.ChangeTracker.Clear();

            var saved = await fixture.GetService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id });

            var after = Show(saved.ShouldNotBeNull(), "GBP", 1m, true);
            after.DisplayPaymentFee.ShouldBe(6m);
            (after.TaxInclusiveDisplaySubTotal, after.DisplayShipping, after.DisplayPaymentFee, after.DisplayTotal)
                .ShouldBe((before.TaxInclusiveDisplaySubTotal, before.DisplayShipping, before.DisplayPaymentFee, before.DisplayTotal));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaivedFee_IsShownBesideItsDiscount(bool isGross)
    {
        await RunAsync(isGross, PaymentFeeType.FixedAmount, 5m, isTaxed: true, async shop =>
        {
            var basket = await FillAsync(shop, "GBP", isExempt: false, 0m, [(120m, 1, 20m)], [CreateDiscount("FEE", 5m, DiscountRewardType.PaymentFee)]);

            var shown = Show(basket, "GBP", 1m, true);

            shown.DisplayPaymentFee.ShouldBe(5m);
            shown.TaxInclusiveDisplayDiscount.ShouldBe(5m);
            shown.DisplayTotal.ShouldBe(isGross ? 120m : 144m);
            AddRows(shown).ShouldBe(shown.DisplayTotal);
        });
    }

    [Theory]
    [InlineData(false, 11)]
    [InlineData(false, 12)]
    [InlineData(true, 13)]
    [InlineData(true, 14)]
    public async Task RowsAfterTheOrder_AreTheRowsOfTheCheckout(bool isGross, int seed)
    {
        var random = new Random(seed);
        await RunAsync(isGross, PaymentFeeType.FixedAmount, 2.35m, isTaxed: true, async shop =>
        {
            for (var i = 0; i < 12; i++)
            {
                var (currency, rate) = Currencies[i % Currencies.Length];
                var isExempt = i % 6 == 5;
                var basket = await FillWithProductsAsync(shop, random, currency, isExempt);
                var shown = Show(basket, currency, rate, true);
                var name = $"seed {seed} order {i} gross={isGross} {currency} exempt={isExempt}";

                var invoice = await OrderAsync(shop, basket);
                var after = await ShowOrderAsync(invoice, currency);

                (after.SubTotal + after.Shipping + after.PaymentFee).ShouldBe(invoice.Total, $"{name}: rows after the order");
                after.Shipping.ShouldBe(shown.DisplayShipping, $"{name}: delivery");
                if (rate == 1m)
                {
                    (shown.TaxInclusiveDisplaySubTotal, shown.DisplayPaymentFee, shown.DisplayTotal)
                        .ShouldBe((after.SubTotal, after.PaymentFee, invoice.Total), name);
                }
                else
                {
                    // The tax is converted from the store currency, so the total can be a little off, and the fee with it
                    var tolerance = Math.Abs(shown.DisplayTotal - invoice.Total) + (currency == "JPY" ? 1m : 0.01m);
                    shown.DisplayPaymentFee.ShouldBe(after.PaymentFee, tolerance, name);
                }
            }
        });
    }

    [Theory]
    [InlineData(false, PaymentFeeType.FixedAmount, 2.35, "GBP", true, false, 2.82)]
    [InlineData(true, PaymentFeeType.FixedAmount, 2.35, "GBP", true, false, 2.82)]
    [InlineData(true, PaymentFeeType.Percentage, 3, "GBP", true, false, 4.75)] // 3% of 132.00
    [InlineData(false, PaymentFeeType.FixedAmount, 2.35, "GBP", false, false, 2.35)] // the tax has its own row
    [InlineData(false, PaymentFeeType.FixedAmount, 2.35, "GBP", true, true, 2.35)]
    [InlineData(true, PaymentFeeType.FixedAmount, 2.35, "GBP", true, true, 2.35)]
    [InlineData(true, PaymentFeeType.FixedAmount, 2.35, "EUR", true, false, 3.30)]
    [InlineData(true, PaymentFeeType.FixedAmount, 2.35, "JPY", true, false, 540)]
    public async Task FeeBesideThePaymentMethod_IsTheFeeOfTheSummary(
        bool isGross, PaymentFeeType feeType, decimal feeAmount, string currency, bool displayPricesIncTax, bool isExempt, decimal expected)
    {
        await RunAsync(isGross, feeType, feeAmount, isTaxed: true, async shop =>
        {
            var basket = await FillAsync(shop, currency, isExempt, 10m, [(isGross ? 120m : 100m, 1, 20m)]);
            var context = CreateContext(currency, Currencies.Single(c => c.Currency == currency).Rate, displayPricesIncTax);

            var state = await CreateStateService(context, new PaymentMethodDto
            {
                ProviderAlias = Provider, MethodAlias = Method, DisplayName = "Pay later", FeeType = feeType, FeeAmount = feeAmount, FeeTaxGroupId = shop.TaxGroupId
            }).GetCheckoutStateAsync(new GetCheckoutStateParameters { PrecomputedBasket = basket, PrecomputedExpressConfig = new ExpressCheckoutConfigDto { Currency = "GBP" }, IncludeUpsells = false });

            var method = state.PaymentMethods.ShouldHaveSingleItem();
            method.DisplayFeeAmount.ShouldBe(expected);
            if (currency == "GBP")
            {
                method.FormattedFeeLabel.ShouldNotBeNull().ShouldContain(state.Basket.FormattedDisplayPaymentFee);
            }

            var tolerance = currency == "JPY" ? 2m : currency == "EUR" ? 0.01m : 0m;
            state.Basket.DisplayPaymentFee.ShouldBe(expected, tolerance);
        });
    }

    /// <summary>
    /// A quote is shown in its own currency without converting. A basket from the database has no PaymentFeeTax.
    /// </summary>
    [Theory]
    [InlineData(false, "GBP", "shop rate", 2.50, 3.00)]
    [InlineData(true, "GBP", "shop rate", 3.00, 3.00)]
    [InlineData(false, "EUR", "shop rate", 2.93, 3.52)]
    [InlineData(true, "EUR", "shop rate", 3.52, 3.52)]
    [InlineData(false, "EUR", "exempt", 2.93, 2.93)]
    public async Task FeeOfAQuote_AddsUpInTheCurrencyOfTheQuote(bool isGross, string currency, string tax, decimal feeBesideTaxRow, decimal feeWithTax)
    {
        fixture.ResetDatabase();
        using var store = new QuoteStore(fixture);
        var draft = await store.CreateQuoteAsync(isGross, isGross, currency, tax);
        store.SetPaymentFee(PaymentFeeType.FixedAmount, 2.5m);
        var basket = await store.OpenLinkAsync(draft);
        await store.MoveAsync(basket, QuoteStore.Address("GB"), QuoteStore.PaymentMethod);

        foreach (var isReadAgain in new[] { false, true })
        {
            basket.PaymentFeeTax = isReadAgain ? 0m : basket.PaymentFeeTax;
            foreach (var displayPricesIncTax in isGross ? [true] : new[] { true, false })
            {
                var shown = Show(basket, currency, currency == "GBP" ? 1m : 1.17m, displayPricesIncTax);
                var name = $"with tax: {displayPricesIncTax}, read again: {isReadAgain}";

                AddRows(shown).ShouldBe(shown.DisplayTotal, name);
                shown.DisplayPaymentFee.ShouldBe(displayPricesIncTax ? feeWithTax : feeBesideTaxRow, currency == "GBP" ? 0m : 0.01m, name);
            }
        }
    }

    private CheckoutStateService CreateStateService(StorefrontDisplayContext context, PaymentMethodDto method)
    {
        var storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(context);
        storefront.Setup(x => x.GetShippingLocationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new ShippingLocation("GB", "United Kingdom", null, null));
        var saved = new Mock<ICheckoutSavedPaymentService>();
        saved.Setup(x => x.GetPaymentOptionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new CheckoutPaymentOptionsDto { Providers = [method] }));
        return new CheckoutStateService(
            fixture.GetService<ICheckoutService>(),
            fixture.GetService<ICheckoutSessionService>(),
            CreateMapper(),
            Mock.Of<ICheckoutPaymentGuardService>(),
            saved.Object,
            Mock.Of<ICheckoutExpressPaymentService>(),
            storefront.Object,
            fixture.GetService<ICurrencyService>(),
            Mock.Of<IDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            fixture.GetService<AddressFactory>(),
            Mock.Of<IMemberManager>(),
            Options.Create(new CheckoutSettings()),
            fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<CheckoutStateService>.Instance,
            storeSettingsService: fixture.GetService<IMerchelloStoreSettingsService>(),
            taxService: fixture.GetService<ITaxService>());
    }

    private static decimal AddRows(CheckoutBasketDto shown) => shown.DisplayPricesIncTax
        ? shown.TaxInclusiveDisplaySubTotal - (shown.TaxInclusiveDisplayDiscount > 0m ? shown.TaxInclusiveDisplayDiscount : shown.DisplayDiscount) + shown.DisplayShipping + shown.DisplayPaymentFee
        : shown.DisplaySubTotal - shown.DisplayDiscount + shown.DisplayShipping + shown.DisplayPaymentFee + shown.DisplayTax;

    private CheckoutDtoMapper CreateMapper() => new(
        fixture.GetService<IStorefrontContextService>(),
        fixture.GetService<ICurrencyService>(),
        fixture.GetService<IOptions<MerchelloSettings>>());

    private CheckoutBasketDto Show(Basket basket, string currency, decimal rate, bool displayPricesIncTax) =>
        CreateMapper().MapBasketToDto(basket, CreateContext(currency, rate, displayPricesIncTax));

    private StorefrontDisplayContext CreateContext(string currency, decimal rate, bool displayPricesIncTax)
    {
        var info = fixture.GetService<ICurrencyService>().GetCurrency(currency);
        return new StorefrontDisplayContext(
            currency, info.Symbol, info.DecimalPlaces, rate, "GBP", displayPricesIncTax, "GB", null, true, 20m, ShippingTaxMode.FixedRate);
    }

    /// <summary>
    /// The rows of the confirmation page. An invoice whose tax is included shows delivery with its own tax and the rest on the fee.
    /// </summary>
    private async Task<(decimal SubTotal, decimal Shipping, decimal PaymentFee)> ShowOrderAsync(Invoice invoice, string currency)
    {
        var confirmation = (await fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(invoice.Id)).ShouldNotBeNull();
        CreateMapper().EnrichOrderConfirmationDisplay(confirmation, CreateContext(currency, 1m, true), "GBP");
        if (!invoice.PricesIncludeTax || confirmation.IsTaxExempt)
        {
            // Without tax for an exempt buyer
            var subTotal = confirmation.IsTaxExempt ? confirmation.DisplaySubTotal : confirmation.TaxInclusiveDisplaySubTotal;
            return (subTotal, confirmation.DisplayShipping, confirmation.DisplayPaymentFee);
        }

        var delivery = fixture.GetService<ICurrencyService>().Round(invoice.Orders!.Sum(o => o.ShippingCost) * 1.2m, currency);
        return (confirmation.SubTotal, delivery, invoice.Total - confirmation.SubTotal - delivery);
    }

    private async Task<Invoice> OrderAsync(Shop shop, Basket basket)
    {
        await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        fixture.DbContext.ChangeTracker.Clear();
        var created = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedPaymentProviderAlias = Provider,
            SelectedPaymentMethodAlias = Method,
            SelectedShippingOptions = new Dictionary<Guid, string> { [shop.Warehouse.Id] = $"so:{shop.Delivery.Id}" }
        }, suppressNotifications: true);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
        return created.ResultObject!;
    }

    private async Task<Basket> FillWithProductsAsync(Shop shop, Random random, string currency, bool isExempt)
    {
        var checkout = fixture.GetService<ICheckoutService>();
        var basket = CreateBasket(shop, currency, isExempt);
        foreach (var product in shop.Products.Take(random.Next(1, shop.Products.Count + 1)))
        {
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, random.Next(1, 5)), "GB");
        }

        await CalculateAsync(basket, shop.Delivery.FixedCost!.Value);
        return basket;
    }

    private async Task<Basket> FillAsync(
        Shop shop, string currency, bool isExempt, decimal delivery, List<(decimal Price, int Quantity, decimal TaxRate)> lines, List<LineItem>? discounts = null)
    {
        var basket = CreateBasket(shop, currency, isExempt);
        foreach (var (price, quantity, taxRate) in lines)
        {
            basket.LineItems.Add(LineItemFactory.CreateCustomLineItem(
                Guid.Empty, "Item", $"S{basket.LineItems.Count}", price, 0m, quantity, isTaxable: taxRate > 0m, taxRate));
        }

        basket.LineItems.AddRange(discounts ?? []);
        await CalculateAsync(basket, delivery);
        return basket;
    }

    private Basket CreateBasket(Shop shop, string currency, bool isExempt)
    {
        var basket = fixture.GetService<ICheckoutService>().CreateBasket(currency);
        basket.CustomerId = isExempt ? shop.ExemptBuyer.Id : shop.Buyer.Id;
        basket.ShippingAddress = CreateAddress();
        basket.BillingAddress = CreateAddress();
        return basket;
    }

    private Task CalculateAsync(Basket basket, decimal delivery) =>
        fixture.GetService<ICheckoutService>().CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = delivery,
            SelectedPaymentProviderAlias = Provider,
            SelectedPaymentMethodAlias = Method
        });

    private static LineItem CreateDiscount(string name, decimal amount, DiscountRewardType? rewardType)
    {
        var discount = LineItemFactory.CreateCustomLineItem(Guid.Empty, name, $"DISC-{name}", -amount, 0m, 1, isTaxable: false, 0m);
        discount.LineItemType = LineItemType.Discount;
        if (rewardType is { } type)
        {
            discount.ExtendedData["DiscountRewardType"] = type.ToString();
        }

        return discount;
    }

    private async Task RunAsync(bool isGross, PaymentFeeType feeType, decimal feeAmount, bool isTaxed, Func<Shop, Task> test)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.MockHttpContext.ClearSession();
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry);
        try
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) =
                ("GBP", isGross, false, "GB", "GB");
            await test(await CreateShopAsync(feeType, feeAmount, isTaxed));
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = previous!;
            fixture.ResetMocks();
        }
    }

    private async Task<Shop> CreateShopAsync(PaymentFeeType feeType, decimal feeAmount, bool isTaxed)
    {
        foreach (var (currency, rate) in Currencies.Where(c => c.Rate != 1m))
        {
            fixture.SetExchangeRate("GBP", currency, rate);
            fixture.SetExchangeRate(currency, "GBP", 1m / rate);
        }

        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var tax = builder.CreateTaxGroup("VAT", 20m);
        var delivery = builder.CreateShippingOption("Van", warehouse, fixedCost: 4.95m);
        List<Product> products = [];
        foreach (var price in new[] { 19.99m, 7.35m, 142.5m })
        {
            var root = builder.CreateProductRoot($"P{price}", tax);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct($"P{price}", root, price);
            product.Sku = $"P{price}";
            builder.CreateProductWarehouse(product, warehouse, stock: 100000);
            products.Add(product);
        }

        var buyer = builder.CreateCustomer("a@example.com");
        var exempt = builder.CreateCustomer("exempt@example.com");
        exempt.TaxExempt = true;
        exempt.MemberKey = Guid.NewGuid();
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Provider, DisplayName = Provider });
        provider.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [new PaymentMethodDefinition { Alias = Method, DisplayName = "Pay later", MethodType = PaymentMethodTypes.Cards, IntegrationType = PaymentIntegrationType.HostedFields }]);
        var setting = new PaymentProviderSetting { ProviderAlias = Provider, DisplayName = Provider, IsEnabled = true };
        setting.SetMethodSettings(
            [new PaymentMethodSetting { MethodAlias = Method, IsEnabled = true, FeeType = feeType, FeeAmount = feeAmount, FeeTaxGroupId = isTaxed ? tax.Id : null }]);
        fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Provider, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting));

        return new Shop(products, buyer, exempt, warehouse, delivery, tax.Id);
    }

    private static Address CreateAddress() => new()
    {
        Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Town", PostalCode = "N1 1AA", Country = "GB", CountryCode = "GB"
    };

    private sealed record Shop(List<Product> Products, Customer Buyer, Customer ExemptBuyer, Warehouse Warehouse, ShippingOption Delivery, Guid TaxGroupId);
}
