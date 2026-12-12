using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax;

/// <summary>
/// Post-audit L-05: a home shipping tax configuration of FixedRate(0) (zero-rated shipping tax group) is an
/// explicit 0% home rate, not "no fixed rate". A tax-exempt buyer's gross shipping therefore has no embedded
/// VAT to strip, instead of falling through to the proportional item rate.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditZeroRatedShippingExemptTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditZeroRatedShippingExemptTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task L05_HomeShippingFixedRateZero_ExemptBuyer_KeepsGrossShippingUnstripped()
    {
        // £120 gross item at 20% -> £100 net; £4.99 zero-rated gross shipping has nothing to strip.
        var totals = await CalculateExemptGrossOrderAsync(ShippingTaxConfigurationResult.FixedRate(0m));

        totals.BasketShipping.ShouldBe(4.99m);
        totals.BasketTotal.ShouldBe(104.99m);
        totals.InvoiceShipping.ShouldBe(4.99m);
        totals.InvoiceTotal.ShouldBe(104.99m);
        totals.EditedInvoiceShipping.ShouldBe(4.99m);
        totals.EditedInvoiceTotal.ShouldBe(104.99m);
    }

    [Fact]
    public async Task L05_HomeShippingFixedRateTwenty_ExemptBuyer_StillStripsEmbeddedShippingVat()
    {
        // £4.99 / 1.2 = 4.1583 -> £4.16
        var totals = await CalculateExemptGrossOrderAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        totals.BasketShipping.ShouldBe(4.16m);
        totals.BasketTotal.ShouldBe(104.16m);
        totals.InvoiceShipping.ShouldBe(4.16m);
        totals.InvoiceTotal.ShouldBe(104.16m);
        totals.EditedInvoiceShipping.ShouldBe(4.16m);
        totals.EditedInvoiceTotal.ShouldBe(104.16m);
    }

    [Fact]
    public async Task L05_HomeShippingProportional_ExemptBuyer_StripsAtTheItemWeightedRateAsBefore()
    {
        // Proportional mode: the only item is at 20%, so shipping strips at 20% -> £4.16
        var totals = await CalculateExemptGrossOrderAsync(ShippingTaxConfigurationResult.Proportional());

        totals.BasketShipping.ShouldBe(4.16m);
        totals.BasketTotal.ShouldBe(104.16m);
        totals.InvoiceShipping.ShouldBe(4.16m);
        totals.InvoiceTotal.ShouldBe(104.16m);
        totals.EditedInvoiceShipping.ShouldBe(4.16m);
        totals.EditedInvoiceTotal.ShouldBe(104.16m);
    }

    private async Task<ExemptOrderTotals> CalculateExemptGrossOrderAsync(ShippingTaxConfigurationResult homeShippingTaxConfiguration)
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevShipInc = runtime.Merchello.ShippingPricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.ShippingPricesIncludeTax = true;
            runtime.Merchello.HomeTaxCountryCode = "GB";
            runtime.Merchello.DefaultShippingCountry = "GB";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            _fixture.TaxProviderManagerMock
                .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(homeShippingTaxConfiguration);

            var checkoutService = _fixture.GetService<ICheckoutService>();
            var invoiceService = _fixture.GetService<IInvoiceService>();
            var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK VAT 20%", 20m);
            var warehouse = builder.CreateWarehouse("UK WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("B2B Drill", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("B2B Drill Pro", root, price: 120m);
            builder.CreateProductWarehouse(product, warehouse, stock: 50);
            builder.CreateShippingOption("UK Courier", warehouse, fixedCost: 4.99m);

            var customer = builder.CreateCustomer("b2b@exempt.co.uk", "B2B", "Buyer");
            customer.TaxExempt = true;
            customer.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();

            var basket = checkoutService.CreateBasket("GBP", "£");
            basket.CustomerId = customer.Id;
            basket.PricesIncludeTax = true;
            var lineItem = checkoutService.CreateLineItem(product, 1);
            await checkoutService.AddToBasketAsync(basket, lineItem, "GB");
            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = "GB",
                ShippingAmountOverride = 4.99m
            });

            basket.Tax.ShouldBe(0m);
            var basketShipping = basket.Shipping;
            var basketTotal = basket.Total;

            Address CreateGbAddress() => new()
            {
                Name = "B2B Buyer",
                Email = "b2b@exempt.co.uk",
                AddressOne = "1 Commerce Way",
                TownCity = "Manchester",
                PostalCode = "M1 1AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            };

            var session = new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateGbAddress(),
                ShippingAddress = CreateGbAddress(),
                ShippingSameAsBilling = true
            };

            var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);
            invoiceResult.Success.ShouldBeTrue(string.Join("; ", invoiceResult.Messages.Select(m => m.Message)));
            var invoice = invoiceResult.ResultObject!;
            invoice.Tax.ShouldBe(0m);
            invoice.AdjustedSubTotal.ShouldBe(100.00m);
            var invoiceShipping = invoice.Orders!.Sum(o => o.ShippingCost);
            var invoiceTotal = invoice.Total;

            // Re-running the invoice-side tax calculation (edit) must reach the same shipping amount.
            var editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                Request = new EditInvoiceDto { ShouldRemoveTax = true },
                AuthorId = Guid.NewGuid(),
                AuthorName = "Admin"
            });
            editResult.Success.ShouldBeTrue(editResult.ErrorMessage);

            _fixture.DbContext.ChangeTracker.Clear();
            var reloaded = await _fixture.DbContext.Invoices
                .Include(i => i.Orders)
                .FirstAsync(i => i.Id == invoice.Id);

            return new ExemptOrderTotals(
                basketShipping,
                basketTotal,
                invoiceShipping,
                invoiceTotal,
                reloaded.Orders!.Sum(o => o.ShippingCost),
                reloaded.Total);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.ShippingPricesIncludeTax = prevShipInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
            _fixture.ResetMocks();
        }
    }

    private sealed record ExemptOrderTotals(
        decimal BasketShipping,
        decimal BasketTotal,
        decimal InvoiceShipping,
        decimal InvoiceTotal,
        decimal EditedInvoiceShipping,
        decimal EditedInvoiceTotal);
}
