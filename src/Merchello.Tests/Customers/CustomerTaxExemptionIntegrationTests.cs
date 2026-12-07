using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class CustomerTaxExemptionIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerService _customerService;
    private readonly ICheckoutService _checkoutService;
    private readonly IShippingService _shippingService;
    private readonly IInvoiceService _invoiceService;

    public CustomerTaxExemptionIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _customerService = fixture.GetService<ICustomerService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _shippingService = fixture.GetService<IShippingService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
    }

    [Fact]
    public async Task UpdateAsync_PersistsAndClearsTaxExemptionNumber()
    {
        var createResult = await _customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "b2b-exempt@example.com",
            FirstName = "Acme",
            LastName = "Corp",
            TaxExempt = true,
            TaxExemptionNumber = "  VAT-EX-9988  "
        });

        createResult.Success.ShouldBeTrue();
        createResult.ResultObject!.TaxExempt.ShouldBeTrue();
        createResult.ResultObject.TaxExemptionNumber.ShouldBe("VAT-EX-9988");

        var clearResult = await _customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = createResult.ResultObject.Id,
            TaxExempt = false,
            ClearTaxExemptionNumber = true
        });

        clearResult.Success.ShouldBeTrue();
        clearResult.ResultObject!.TaxExempt.ShouldBeFalse();
        clearResult.ResultObject.TaxExemptionNumber.ShouldBeNull();
    }

    [Fact]
    public async Task CalculateBasketAndCreateOrder_ForAuthenticatedTaxExemptCustomer_ZeroesTaxAndSnapshotsCertificate()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Warehouse", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 10m);
        shippingOption.SetShippingCosts(
        [
            new Core.Shipping.Models.ShippingCost
            {
                ShippingOptionId = shippingOption.Id,
                CountryCode = "GB",
                Cost = 10m
            }
        ]);
        var regions = warehouse.ServiceRegions;
        regions.Add(new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false });
        warehouse.SetServiceRegions(regions);
        warehouse.ShippingOptions.Add(shippingOption);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Taxable Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Taxable Widget Standard", productRoot, price: 100m);
        product.Sku = "TAX-WDG-1";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);

        var customer = dataBuilder.CreateCustomer(email: "exempt-buyer@example.com", firstName: "Jane", lastName: "Exempt");
        customer.TaxExempt = true;
        customer.TaxExemptionNumber = "RESALE-2026-GB";
        customer.MemberKey = Guid.NewGuid();

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD");
        basket.CustomerId = customer.Id;
        basket.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "GB", email: customer.Email);
        basket.BillingAddress = dataBuilder.CreateTestAddress(countryCode: "GB", email: customer.Email);
        var lineItem = _checkoutService.CreateLineItem(product, 2);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        // Assert basket calculation zeroed tax
        basket.SubTotal.ShouldBe(200m);
        basket.Tax.ShouldBe(0m);
        basket.Total.ShouldBe(200m);

        var shippingResult = await _shippingService.GetShippingOptionsForBasket(
            new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = basket.ShippingAddress
            });
        var group = shippingResult.WarehouseGroups.ShouldHaveSingleItem();
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = SelectionKeyExtensions.ForShippingOption(shippingOption.Id)
            }
        };

        // Act
        var orderResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);

        // Assert
        orderResult.Success.ShouldBeTrue();
        var invoice = orderResult.ResultObject!;
        invoice.Tax.ShouldBe(0m);
        invoice.Total.ShouldBe(210m); // 200 subtotal + 10 shipping + 0 tax
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt].UnwrapJsonElement().ShouldBe(true);
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber].UnwrapJsonElement()?.ToString().ShouldBe("RESALE-2026-GB");
    }

    [Fact]
    public async Task CreateOrderFromBasket_AnonymousGuestUsingMemberLinkedExemptEmail_DoesNotReceiveTaxExemption()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Warehouse", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 0m);
        shippingOption.SetShippingCosts(
        [
            new Core.Shipping.Models.ShippingCost
            {
                ShippingOptionId = shippingOption.Id,
                CountryCode = "GB",
                Cost = 0m
            }
        ]);
        var regions = warehouse.ServiceRegions;
        regions.Add(new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false });
        warehouse.SetServiceRegions(regions);
        warehouse.ShippingOptions.Add(shippingOption);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Taxable Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Taxable Widget Standard", productRoot, price: 100m);
        product.Sku = "TAX-WDG-SPOOF";
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);

        // Member-linked B2B tax-exempt customer
        var customer = dataBuilder.CreateCustomer(email: "vip-b2b@example.com");
        customer.TaxExempt = true;
        customer.TaxExemptionNumber = "B2B-SECRET";
        customer.MemberKey = Guid.NewGuid();

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Anonymous guest basket (CustomerId is null) typing the B2B customer's email
        var basket = _checkoutService.CreateBasket("USD");
        basket.CustomerId.ShouldBeNull();
        basket.ShippingAddress = dataBuilder.CreateTestAddress(countryCode: "GB", email: "vip-b2b@example.com");
        basket.BillingAddress = dataBuilder.CreateTestAddress(countryCode: "GB", email: "vip-b2b@example.com");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        // Guest basket must STILL charge 20% VAT
        basket.Tax.ShouldBe(20m);

        var shippingResult = await _shippingService.GetShippingOptionsForBasket(
            new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = basket.ShippingAddress
            });
        var group = shippingResult.WarehouseGroups.ShouldHaveSingleItem();
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = SelectionKeyExtensions.ForShippingOption(shippingOption.Id)
            }
        };

        // Act
        var orderResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);

        // Assert - spoofing email does NOT bypass tax for a member-linked customer
        orderResult.Success.ShouldBeTrue();
        var invoice = orderResult.ResultObject!;
        invoice.Tax.ShouldBe(20m);
        invoice.Total.ShouldBe(120m);
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsTaxExempt).ShouldBeFalse();
    }
}
