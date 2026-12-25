using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// An offer with an order is priced by the display context of the storefront, for the address of the order. Only the
/// currency, the exchange rate and the exemption are the order's own.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceOfferDisplayContextTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    /// <summary>The tax flags can come from the market of the country, so they can differ from the settings.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Order_ChangesOnlyWhatIsItsOwn(bool isExempt, bool isGrossMarket)
    {
        var invoice = CreateInvoice(isExempt);
        var shared = new StorefrontDisplayContext(
            "USD", "$", 2, 1.3m, "GBP", isGrossMarket, "NO", null, IsShippingTaxable: true, ShippingTaxRate: 25m, ShippingTaxMode.FixedRate)
        {
            CatalogPricesIncludeTax = isGrossMarket,
            CrossBorderHomeTaxCountryCode = "GB"
        };
        var storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(s => s.GetDisplayContextForLocationAsync("NO", null, It.IsAny<CancellationToken>())).ReturnsAsync(shared);

        var context = await CreateAsync(invoice, storefront.Object, isGrossShop: !isGrossMarket, showsTax: !isGrossMarket);

        context.ShouldBe(shared with
        {
            CurrencyCode = "EUR",
            CurrencySymbol = "€",
            ExchangeRate = 2m,
            DisplayPricesIncTax = isGrossMarket && !isExempt,
            HomeTaxCountryCode = isExempt ? "GB" : null
        });
    }

    /// <summary>
    /// For example in a background job of a shop with its own services. The rule is that of the product page: prices that
    /// include tax are shown with tax.
    /// </summary>
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    public async Task WithoutAStorefrontContext_TheOrderIsEnough(bool hasService, bool isGrossShop, bool showsTax, bool expected)
    {
        var context = await CreateAsync(
            CreateInvoice(isExempt: false), hasService ? Mock.Of<IStorefrontContextService>() : null, isGrossShop, showsTax);

        (context.CurrencyCode, context.ExchangeRate, context.TaxCountryCode).ShouldBe(("EUR", 2m, "NO"));
        (context.DisplayPricesIncTax, context.CatalogPricesIncludeTax).ShouldBe((expected, isGrossShop));
    }

    private Task<StorefrontDisplayContext> CreateAsync(
        Invoice invoice, IStorefrontContextService? storefront, bool isGrossShop, bool showsTax) =>
        InvoiceOfferDisplayContext.CreateAsync(
            invoice,
            new MerchelloSettings { StoreCurrencyCode = "GBP", PricesIncludeTax = isGrossShop, DisplayPricesIncTax = showsTax, HomeTaxCountryCode = "GB" },
            fixture.GetService<ICurrencyService>(),
            storefront,
            CancellationToken.None);

    private Invoice CreateInvoice(bool isExempt)
    {
        var invoice = fixture.CreateDataBuilder().CreateInvoice();
        invoice.CurrencyCode = "EUR";
        invoice.CurrencySymbol = "€";
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricingExchangeRate = 0.5m;
        invoice.ShippingAddress.CountryCode = "NO";
        invoice.ShippingAddress.CountyState = new();
        if (isExempt)
        {
            invoice.ExtendedData["IsTaxExempt"] = true;
        }

        return invoice;
    }
}
