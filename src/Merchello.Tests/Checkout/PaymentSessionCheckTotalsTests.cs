using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The check before a charge must accept an unchanged order whatever its currency or tax setup, and a draft order
/// opened from its payment link. A false alarm would block the payment for good.
/// </summary>
[Collection("Integration Tests")]
public class PaymentSessionCheckTotalsTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Theory]
    [InlineData("JPY", 1255, 10, false, 1381)]
    [InlineData("JPY", 1255, 10, true, 1255)]
    [InlineData("GBP", 19.99, 20, true, 19.99)]
    [InlineData("GBP", 19.99, 20, false, 23.99)]
    public async Task AnUnchangedTotal_PassesInEveryCurrencyAndTaxSetup(
        string currency,
        decimal price,
        decimal taxRate,
        bool pricesIncludeTax,
        decimal expectedTotal)
    {
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode);
        try
        {
            settings.StoreCurrencyCode = currency;
            settings.PricesIncludeTax = settings.ShippingPricesIncludeTax = pricesIncludeTax;
            settings.HomeTaxCountryCode = "GB";
            await _shopper.StartCheckoutAsync(currency, price, taxRate);

            var session = await _shopper.OpenPaymentFormAsync();
            session.Success.ShouldBeTrue(session.ErrorMessage);
            var invoice = await _shopper.LoadAsync(session.InvoiceId!.Value);
            (invoice.CurrencyCode, invoice.Total, invoice.PricesIncludeTax).ShouldBe((currency, expectedTotal, pricesIncludeTax));

            await _shopper.SaveAddressAsync();
            (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
            await _shopper.ChangeQuantityAsync(2);
            (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeFalse();
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode) = previous;
        }
    }

    [Fact]
    public async Task AForeignCurrencyOrder_PassesUntilItReallyChanges()
    {
        fixture.SetExchangeRate("USD", "EUR", 0.8612m);
        fixture.SetExchangeRate("EUR", "USD", 1m / 0.8612m);
        await _shopper.StartCheckoutAsync("EUR", price: 10.05m);
        await _shopper.ChangeQuantityAsync(5);

        var session = await _shopper.OpenPaymentFormAsync();
        session.Success.ShouldBeTrue(session.ErrorMessage);
        var invoice = await _shopper.LoadAsync(session.InvoiceId!.Value);
        // Rounding each unit to EUR moves the invoice almost 3 cents away from the basket's 50.25 USD.
        (invoice.CurrencyCode, invoice.Total, invoice.TotalInStoreCurrency).ShouldBe(("EUR", 43.30m, 50.28m));

        var reopened = await _shopper.OpenPaymentFormAsync();
        reopened.InvoiceId.ShouldBe(session.InvoiceId);
        await _shopper.SaveAddressAsync();
        (await _shopper.CheckAsync(reopened)).IsCurrent.ShouldBeTrue();

        await _shopper.ChangeQuantityAsync(4);
        (await _shopper.CheckAsync(reopened)).IsCurrent.ShouldBeFalse();
    }

    [Fact]
    public async Task ADraftOrderPaymentLink_PassesTheCheck_AndIsProtectedWhileItsPaymentIsInFlight()
    {
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var delivery = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var customer = builder.CreateCustomer(CheckoutPaymentTestDriver.Email);
        var root = builder.CreateProductRoot("Machine", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Machine", root, 1000m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();

        var drafts = fixture.GetService<IDraftOrderService>();
        var draft = (await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "Test Shopper",
                AddressOne = "1 High Street",
                TownCity = "London",
                PostalCode = CheckoutPaymentTestDriver.Postcode,
                CountryCode = "GB",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = delivery.Id,
            ShippingAmount = 5m,
            LineItems = [new CreateDraftOrderLineItemDto { ProductId = product.Id, WarehouseId = warehouse.Id, Sku = product.Sku, Name = "Machine", Quantity = 1, UnitPrice = 640m }]
        })).ResultObject!;
        var token = (await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters { DraftOrderId = draft.Id, BaseOriginUrl = "https://shop.test" })).ResultObject!.Token;
        var link = new DraftOrderCheckoutController(
            drafts,
            fixture.GetService<ICheckoutService>(),
            _shopper.Sessions,
            fixture.GetService<LineItemFactory>(),
            fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: _shopper.Invoices)
        {
            ControllerContext = new ControllerContext { HttpContext = fixture.MockHttpContext.HttpContext! }
        };
        (await link.StartDraftCheckout(token)).ShouldBeOfType<OkObjectResult>();
        await _shopper.SaveAddressAsync();
        var basket = await fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters());
        await _shopper.Sessions.SaveQuoteTotalShownAsync(basket!.Id, 645m); // The page

        var session = await _shopper.OpenPaymentFormAsync();
        session.Success.ShouldBeTrue(session.ErrorMessage);
        (await _shopper.LoadAsync(session.InvoiceId!.Value)).Total.ShouldBe(645m);
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeTrue();
        await _shopper.SaveAddressAsync(postcode: "E1 6AN");
        (await _shopper.CheckAsync(session)).IsCurrent.ShouldBeFalse();

        var renewed = await _shopper.OpenPaymentFormAsync();
        renewed.Success.ShouldBeTrue(renewed.ErrorMessage);
        await _shopper.Payments.MarkInvoicePendingPaymentAsync(renewed.InvoiceId!.Value, "stripe", "pi_bank");
        (await _shopper.CheckAsync(renewed)).ErrorMessage.ShouldNotBeNull().ShouldContain("still being processed");
        (await link.StartDraftCheckout(token)).ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(410);
    }
}
