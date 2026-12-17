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
[Collection("Integration")]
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
