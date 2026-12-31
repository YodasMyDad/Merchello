using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// Card forms that load inside the checkout page create the invoice when the form mounts and reuse it when the
/// shopper presses Pay. These tests pin that address corrections made in between reach that invoice.
/// </summary>
[Collection("Integration Tests")]
public class CheckoutInvoiceAddressSyncTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;

    public CheckoutInvoiceAddressSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
    }

    [Fact]
    public async Task SaveAddressesAsync_MirrorsLateCorrectionsOntoTheUnpaidCheckoutInvoice()
    {
        var basket = await CreatePersistedBasketAsync();
        var invoice = await CreateInvoiceAsync(basket.Id, isPaid: false);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        var result = await SaveCorrectedAddressesAsync(basket);

        result.ResultObject.ShouldNotBeNull();
        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.ShippingAddress.AddressOne.ShouldBe("77 Corrected Avenue");
        reloaded.ShippingAddress.Phone.ShouldBe("07999999999");
        reloaded.BillingAddress.Name.ShouldBe("Bill Payer");
        reloaded.BillingAddress.AddressOne.ShouldBe("99 Invoice Road");
        reloaded.BillingAddress.TownCity.ShouldBe("Manchester");
        reloaded.BillingAddress.PostalCode.ShouldBe("M1 1AE");
    }

    [Fact]
    public async Task SaveAddressesAsync_LeavesAPaidInvoiceUntouched()
    {
        var basket = await CreatePersistedBasketAsync();
        var invoice = await CreateInvoiceAsync(basket.Id, isPaid: true);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        await SaveCorrectedAddressesAsync(basket);

        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.ShippingAddress.AddressOne.ShouldBe("123 Test Street");
        reloaded.BillingAddress.AddressOne.ShouldBe("123 Test Street");
    }

    [Fact]
    public async Task SaveAddressesAsync_LeavesAnInvoiceFromAnotherBasketUntouched()
    {
        var basket = await CreatePersistedBasketAsync();
        var invoice = await CreateInvoiceAsync(Guid.NewGuid(), isPaid: false);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        await SaveCorrectedAddressesAsync(basket);

        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.ShippingAddress.AddressOne.ShouldBe("123 Test Street");
        reloaded.BillingAddress.AddressOne.ShouldBe("123 Test Street");
    }

    [Fact]
    public async Task S04_01_SaveAddressesAsync_WhenShippingCountryOrPostalChanges_ClearsSessionInvoiceAndCancelsUnpaidInvoiceWithoutMutatingAddress()
    {
        var basket = await CreatePersistedBasketAsync();
        var invoice = await CreateInvoiceAsync(basket.Id, isPaid: false);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        var result = await _checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "late@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Bill Payer",
                AddressOne = "123 Test Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "late@example.com"
            },
            ShippingAddress = new AddressDto
            {
                Name = "High Tax Buyer",
                AddressOne = "100 Market Street",
                TownCity = "Los Angeles",
                CountyState = "California",
                RegionCode = "CA",
                PostalCode = "90001",
                Country = "United States",
                CountryCode = "US",
                Email = "late@example.com"
            },
            ShippingSameAsBilling = false
        });

        result.ResultObject.ShouldNotBeNull();

        // Session invoice ID must be cleared so checkout mints a freshly priced invoice
        var session = await _checkoutSessionService.GetSessionAsync(basket.Id);
        session.InvoiceId.ShouldBeNull();

        // Original unpaid invoice must NOT be overwritten with US/CA destination and must be cancelled
        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.ShippingAddress.CountryCode.ShouldBe("GB");
        reloaded.ShippingAddress.PostalCode.ShouldBe("SW1A 1AA");
        reloaded.IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task S04_01_SaveAddressesAsync_WhenBillingEmailChanges_ClearsSessionInvoiceAndCancelsUnpaidInvoiceWithoutMutatingEmail()
    {
        var basket = await CreatePersistedBasketAsync();
        var invoice = await CreateInvoiceAsync(basket.Id, isPaid: false);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);

        var result = await _checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "spoofed-vip@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Bill Payer",
                AddressOne = "123 Test Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "spoofed-vip@example.com"
            },
            ShippingAddress = new AddressDto
            {
                Name = "Bill Payer",
                AddressOne = "123 Test Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "spoofed-vip@example.com"
            },
            ShippingSameAsBilling = true
        });

        result.ResultObject.ShouldNotBeNull();

        var session = await _checkoutSessionService.GetSessionAsync(basket.Id);
        session.InvoiceId.ShouldBeNull();

        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.BillingAddress.Email.ShouldBe("late@example.com");
        reloaded.IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task S14_10_SaveAddressesAsync_TaxableProductJurisdictionSwitch_InvalidatesZeroTaxInvoiceAndRecalculatesTax()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 0m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = "OR", TaxPercentage = 0m });

        var warehouse = dataBuilder.CreateWarehouse("Main WH", "GB");
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        shippingOption.ShippingCosts.Add(new Core.Shipping.Models.ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = "US", Cost = 5m });
        shippingOption.ShippingCosts.Add(new Core.Shipping.Models.ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = "GB", Cost = 15m });

        var productRoot = dataBuilder.CreateProductRoot("Taxable Jacket", taxGroup);
        var product = dataBuilder.CreateProduct("Taxable Jacket - M", productRoot, price: 100m);
        product.Sku = "JACKET-M";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 25);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Start in 0% US/OR jurisdiction
        var basket = _checkoutService.CreateBasket();
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US",
            RegionCode = "OR"
        });
        basket.Tax.ShouldBe(0m);
        basket.Total.ShouldBe(100m);

        // Persist the basket in the database and bind a 0%-tax unpaid checkout invoice to the session
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _checkoutSessionService.CacheBasket(basket);

        var invoiceDataBuilder = _fixture.CreateDataBuilder();
        var unpaidInvoice = invoiceDataBuilder.CreateInvoice("tax-buyer@example.com", total: 105m);
        unpaidInvoice.BasketId = basket.Id;
        unpaidInvoice.Tax = 0m;
        unpaidInvoice.ShippingAddress.CountryCode = "US";
        unpaidInvoice.ShippingAddress.CountyState.RegionCode = "OR";
        unpaidInvoice.ShippingAddress.PostalCode = "97201";
        await invoiceDataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, unpaidInvoice.Id);

        // Switch shipping destination to 20% GB VAT jurisdiction
        var saveResult = await _checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "tax-buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Tax Buyer",
                AddressOne = "10 Downing Street",
                TownCity = "London",
                PostalCode = "SW1A 2AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "tax-buyer@example.com"
            },
            ShippingAddress = new AddressDto
            {
                Name = "Tax Buyer",
                AddressOne = "10 Downing Street",
                TownCity = "London",
                PostalCode = "SW1A 2AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "tax-buyer@example.com"
            },
            ShippingSameAsBilling = true
        });
        saveResult.ResultObject.ShouldNotBeNull();

        // Stale 0%-tax unpaid invoice MUST be cancelled and session invoice cleared
        var sessionAfter = await _checkoutSessionService.GetSessionAsync(basket.Id);
        sessionAfter.InvoiceId.ShouldBeNull();
        var reloadedInvoice = await _invoiceService.GetInvoiceAsync(unpaidInvoice.Id);
        reloadedInvoice.ShouldNotBeNull();
        reloadedInvoice.IsCancelled.ShouldBeTrue();
        reloadedInvoice.Tax.ShouldBe(0m);

        // Recalculated basket reflects 20% GB VAT ($20 tax, $120 total before shipping)
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = saveResult.ResultObject,
            CountryCode = "GB"
        });
        saveResult.ResultObject.Tax.ShouldBe(20m);
        saveResult.ResultObject.Total.ShouldBeGreaterThanOrEqualTo(120m);
    }

    private async Task<Basket> CreatePersistedBasketAsync()
    {
        var basket = _checkoutService.CreateBasket();
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            "Item A",
            "ITEM-A",
            10m,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        lineItem.Id = Guid.NewGuid();
        lineItem.LineItemType = LineItemType.Product;
        lineItem.OrderId = null;
        basket.LineItems.Add(lineItem);

        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _checkoutSessionService.CacheBasket(basket);
        return basket;
    }

    private async Task<Invoice> CreateInvoiceAsync(Guid basketId, bool isPaid)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice("late@example.com");
        invoice.BasketId = basketId;
        if (isPaid)
        {
            dataBuilder.CreatePayment(invoice);
        }

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private Task<Merchello.Core.Shared.Models.CrudResult<Basket>> SaveCorrectedAddressesAsync(Basket basket) =>
        _checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "late@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Bill Payer",
                AddressOne = "99 Invoice Road",
                TownCity = "Manchester",
                PostalCode = "M1 1AE",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "late@example.com",
                Phone = "07000000000"
            },
            ShippingAddress = new AddressDto
            {
                Name = "Stella Stripe",
                AddressOne = "77 Corrected Avenue",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "late@example.com",
                Phone = "07999999999"
            },
            ShippingSameAsBilling = false
        });
}
