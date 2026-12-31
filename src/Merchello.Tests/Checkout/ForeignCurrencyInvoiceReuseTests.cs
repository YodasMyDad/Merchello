using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// An unchanged basket in a foreign currency must reuse its unpaid invoice however many units it holds. A basket that
/// really changed must not.
/// </summary>
[Collection("Integration Tests")]
public class ForeignCurrencyInvoiceReuseTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly IInvoiceService _invoices;

    public ForeignCurrencyInvoiceReuseTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkout = fixture.GetService<ICheckoutService>();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Theory]
    [InlineData("USD", "EUR", 0.8612, 10.01, 1, 0, false)]
    [InlineData("USD", "EUR", 0.8612, 10.01, 10, 0, false)]
    [InlineData("USD", "EUR", 0.8612, 10.01, 250, 20, false)]
    [InlineData("USD", "GBP", 0.7431, 19.99, 37, 20, true)]
    [InlineData("USD", "JPY", 149.37, 10.01, 10, 10, true)]
    [InlineData("USD", "KWD", 0.3071, 10.01, 33, 5, false)]
    [InlineData("JPY", "EUR", 0.0061, 1255, 12, 10, true)]
    [InlineData("KWD", "GBP", 2.4317, 4.255, 15, 20, false)]
    public async Task UnchangedBasket_ReusesItsInvoice_AndAChangedOneDoesNot(
        string storeCurrency,
        string shopperCurrency,
        decimal storeToShopperRate,
        decimal price,
        int quantity,
        decimal taxRate,
        bool pricesIncludeTax)
    {
        var settings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode);
        try
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode) =
                (storeCurrency, pricesIncludeTax, pricesIncludeTax, "GB");
            _fixture.SetExchangeRate(storeCurrency, shopperCurrency, storeToShopperRate);
            _fixture.SetExchangeRate(shopperCurrency, storeCurrency, 1m / storeToShopperRate);
            var (basket, invoice) = await CheckOutAsync(storeCurrency, shopperCurrency, price, quantity, taxRate);
            invoice.CurrencyCode.ShouldBe(shopperCurrency);

            (await FindReusableInvoiceAsync(basket)).ShouldNotBeNull().Id.ShouldBe(invoice.Id);
            (await FindReusableInvoiceAsync(basket)).ShouldNotBeNull(
                $"basket={basket.Total} {storeCurrency}, invoice={invoice.Total} {shopperCurrency} = {invoice.TotalInStoreCurrency}");

            // The smallest price change the shopper can see. With few units this is less than two cents in total.
            var line = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
            var storeUnit = SmallestUnit(storeCurrency);
            var priceChange = Math.Max(storeUnit, Math.Ceiling(1.01m * SmallestUnit(shopperCurrency) / storeToShopperRate / storeUnit) * storeUnit);
            line.Amount += priceChange;
            await SaveAsync(basket);
            (await FindReusableInvoiceAsync(basket)).ShouldBeNull($"price + {priceChange}");
            line.Amount -= priceChange;

            line.Quantity++;
            await SaveAsync(basket);
            (await FindReusableInvoiceAsync(basket)).ShouldBeNull();
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode) = previous;
        }
    }

    private async Task<(Basket Basket, Invoice Invoice)> CheckOutAsync(
        string storeCurrency,
        string shopperCurrency,
        decimal price,
        int quantity,
        decimal taxRate)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Widget", builder.CreateTaxGroup("VAT", taxRate));
        var product = builder.CreateProduct("Widget", root, price);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 1000);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkout.CreateBasket(shopperCurrency);
        basket.BillingAddress = CreateAddress();
        basket.ShippingAddress = CreateAddress();
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(product, quantity), "GB");
        await SaveAsync(basket);
        await _fixture.GetService<ICheckoutSessionService>().SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = CreateAddress(),
            Shipping = CreateAddress(),
            SameAsBilling = true
        });
        var created = await _invoices.CreateOrderFromBasketAsync(
            basket,
            new CheckoutSession { BasketId = basket.Id, BillingAddress = CreateAddress(), ShippingAddress = CreateAddress() },
            suppressNotifications: true);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        created.ResultObject!.StoreCurrencyCode.ShouldBe(storeCurrency);
        return (basket, created.ResultObject);
    }

    private async Task SaveAsync(Basket basket)
    {
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice?> FindReusableInvoiceAsync(Basket basket)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _invoices.GetUnpaidInvoiceForBasketAsync(basket.Id);
    }

    private static decimal SmallestUnit(string currency) => currency switch { "JPY" => 1m, "KWD" => 0.001m, _ => 0.01m };

    private static Address CreateAddress() => new()
    {
        Name = "Test Buyer",
        Email = "fx@example.com",
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        Country = "United Kingdom",
        CountryCode = "GB"
    };
}
