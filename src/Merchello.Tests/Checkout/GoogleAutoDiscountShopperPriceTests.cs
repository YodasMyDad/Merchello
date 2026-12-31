using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The order costs exactly the price Google signed for what the product page shows, whatever the store's tax settings and
/// currencies are. The tax is 20%.
/// </summary>
[Collection("Integration Tests")]
public class GoogleAutoDiscountShopperPriceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    // Prices with tax: the page shows them that way, also when "show prices with tax" is off
    [InlineData("GBP", "GBP", true, true, 120, 96, 96)]
    [InlineData("GBP", "GBP", true, false, 120, 96, 96)]
    [InlineData("GBP", "GBP", true, false, 120, 120, 120)]
    [InlineData("GBP", "GBP", true, true, 120, 130, 120)]
    // Prices without tax, shown with tax
    [InlineData("GBP", "GBP", false, true, 100, 96, 96)]
    [InlineData("GBP", "GBP", false, true, 33.33, 32, 32)]
    [InlineData("GBP", "GBP", false, true, 100, 119.99, 119.99)]
    // Prices without tax, shown without tax: 80 plus tax
    [InlineData("GBP", "GBP", false, false, 100, 80, 96)]
    // No decimals
    [InlineData("JPY", "JPY", true, true, 14800, 11843, 11843)]
    [InlineData("GBP", "JPY", true, true, 61.37, 9873, 9873)]
    // The order is saved in pounds before tax, and a penny is two yen: one yen less is as near as it gets
    [InlineData("GBP", "JPY", false, true, 61.37, 9873, 9872)]
    // Three decimals
    [InlineData("KWD", "KWD", true, true, 45.755, 33.335, 33.335)]
    [InlineData("KWD", "KWD", false, true, 45.755, 33.336, 33.336)]
    [InlineData("GBP", "KWD", true, true, 120, 41.237, 41.237)]
    public async Task OrderCosts_ThePriceGoogleSigned(
        string storeCurrency, string currency, bool pricesIncludeTax, bool displayPricesIncTax, double price, double signed, double expected)
    {
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.DisplayPricesIncTax);
        try
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.DisplayPricesIncTax) =
                (storeCurrency, pricesIncludeTax, "GB", "GB", displayPricesIncTax);
            fixture.ResetDatabase();
            fixture.ResetMocks();
            fixture.MockHttpContext.ClearSession();
            fixture.MockHttpContext.HttpContext!.Items.Clear();
            foreach (var (code, toStore) in new[] { ("JPY", 0.005m), ("KWD", 2.5m) })
            {
                fixture.SetExchangeRate(code, "GBP", toStore);
                fixture.SetExchangeRate("GBP", code, 1m / toStore);
            }

            fixture.TaxProviderManagerMock
                .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(0m));
            var builder = fixture.CreateDataBuilder();
            var tax = builder.CreateTaxGroup("VAT", 0m);
            tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "GB", TaxPercentage = 20m });
            var warehouse = builder.CreateWarehouse("Main", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var delivery = builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
            var root = builder.CreateProductRoot("Lamp", tax);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("Lamp", root, (decimal)price);
            product.Sku = "LAMP";
            builder.CreateProductWarehouse(product, warehouse, stock: 100);
            await builder.SaveChangesAsync();
            fixture.DbContext.ChangeTracker.Clear();

            var checkout = fixture.GetService<ICheckoutService>();
            var basket = checkout.CreateBasket(currency);
            basket.ShippingAddress = CreateAddress();
            basket.BillingAddress = CreateAddress();
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "GB");
            await checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB", ShippingAmountOverride = 0m });
            var line = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
            var applied = await fixture.GetService<ICheckoutDiscountService>().ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
            {
                Basket = basket,
                LinkedSku = line.Sku!,
                ParentLineItemId = line.Id,
                DiscountPercentage = 20,
                DiscountedPrice = (decimal)signed,
                CurrencyCode = currency,
                DiscountCode = "GOOGLE",
                OfferId = product.Id.ToString(),
                CountryCode = "GB"
            });
            applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
            basket = applied.ResultObject!;
            await checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB", ShippingAmountOverride = 0m });
            fixture.DbContext.ChangeTracker.Clear();

            var created = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateAddress(),
                ShippingAddress = CreateAddress(),
                SelectedShippingOptions = new Dictionary<Guid, string> { [warehouse.Id] = $"so:{delivery.Id}" }
            }, suppressNotifications: true);

            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
            created.ResultObject!.CurrencyCode.ShouldBe(currency);
            created.ResultObject.Total.ShouldBe((decimal)expected);
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry, settings.DisplayPricesIncTax) = previous!;
            fixture.MockHttpContext.ClearSession();
            fixture.ResetMocks();
        }
    }

    private static Address CreateAddress() => new()
    {
        Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "London", PostalCode = "N1 1AA", Country = "United Kingdom", CountryCode = "GB"
    };
}
