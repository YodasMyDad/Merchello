using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

[Collection("Integration Tests")]
public class DraftOrderConversionAndCheckoutRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DraftOrderConversionAndCheckoutRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ConvertToInvoiceAsync_MultiCurrencyWithoutExchangeRate_FailsWithoutConvertingOrCorruptingStoreAmounts()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("jpy-buyer@example.com");
        var root = dataBuilder.CreateProductRoot("Precision Gear");
        var product = dataBuilder.CreateProduct("Precision Gear", root, price: 1000m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 0);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "JPY",
            BillingAddress = new AddressDto
            {
                Name = "Tokyo Buyer",
                AddressOne = "1-1 Chiyoda",
                TownCity = "Tokyo",
                PostalCode = "100-0001",
                CountryCode = "JP",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 2000m,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Precision Gear",
                    Quantity = 1,
                    UnitPrice = 150000m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.CurrencyCode.ShouldBe("JPY");
        draft.StoreCurrencyCode.ShouldBe("USD");

        _fixture.SetExchangeRateUnavailable("JPY", "USD");

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            PerformedBy = "Admin"
        });

        convertRes.Success.ShouldBeFalse();
        convertRes.ResultObject.ShouldBeNull();
        convertRes.Messages.ErrorMessages().Select(m => m.Message!)
            .ShouldContain(m => m.Contains("no exchange rate is available", StringComparison.OrdinalIgnoreCase));

        await using var db = _fixture.CreateDbContext();
        var storedDraft = await db.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draft.Id);
        storedDraft.Status.ShouldBe(DraftOrderStatus.Open);
        storedDraft.ConvertedInvoiceId.ShouldBeNull();

        (await db.Invoices.CountAsync()).ShouldBe(0);

        var pw = await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task ConvertToInvoiceAsync_SameCurrencyWithoutExchangeRate_Succeeds()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("usd-buyer@example.com");
        var root = dataBuilder.CreateProductRoot("Standard Bolt");
        var product = dataBuilder.CreateProduct("Standard Bolt", root, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 0);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "US Buyer",
                AddressOne = "100 Main St",
                TownCity = "Austin",
                PostalCode = "78701",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 0m,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Standard Bolt",
                    Quantity = 1,
                    UnitPrice = 100m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;

        // Even when FX cache returns unavailable, same-currency conversion must succeed
        _fixture.SetExchangeRateUnavailable("USD", "USD");

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            PerformedBy = "Admin"
        });

        convertRes.Success.ShouldBeTrue();
        var invoice = convertRes.ResultObject.ShouldNotBeNull();
        invoice.Total.ShouldBe(100m);
        invoice.TotalInStoreCurrency.ShouldBe(100m);
        invoice.PricingExchangeRate.ShouldBeNull();
    }

    [Fact]
    public async Task ConvertToInvoiceAsync_MultiCurrencyWithValidExchangeRate_ConvertsStoreCurrencyFields()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("EU Hub", "DE");
        var shippingOption = dataBuilder.CreateShippingOption("EU Express", warehouse, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("eur-buyer@example.com");
        var root = dataBuilder.CreateProductRoot("Euro Widget");
        var product = dataBuilder.CreateProduct("Euro Widget", root, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 0);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "EUR",
            BillingAddress = new AddressDto
            {
                Name = "Berlin Buyer",
                AddressOne = "Unter den Linden 1",
                TownCity = "Berlin",
                PostalCode = "10117",
                CountryCode = "DE",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 10m,
            DiscountAmount = 20m,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Euro Widget",
                    Quantity = 1,
                    UnitPrice = 100m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;

        // 1 EUR = 1.20 USD
        _fixture.SetExchangeRate("EUR", "USD", 1.20m);

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            PerformedBy = "Admin"
        });

        convertRes.Success.ShouldBeTrue();
        var invoice = convertRes.ResultObject.ShouldNotBeNull();
        invoice.PricingExchangeRate.ShouldBe(1.20m);
        invoice.SubTotal.ShouldBe(100m);
        invoice.SubTotalInStoreCurrency.ShouldBe(120m);
        invoice.DiscountInStoreCurrency.ShouldBe(24m);
        invoice.Total.ShouldBe(90m);
        invoice.TotalInStoreCurrency.ShouldBe(108m);
    }

    [Fact]
    public async Task StartDraftCheckout_MultiCurrencyWithoutExchangeRate_ReturnsServiceUnavailableWithoutCreatingBasket()
    {
        var draft = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-00099",
            Status = DraftOrderStatus.LinkSent,
            CurrencyCode = "JPY",
            CurrencySymbol = "¥",
            StoreCurrencyCode = "USD",
            PaymentLinkToken = "fx-missing-token",
            PaymentLinkExpiresAtUtc = DateTime.UtcNow.AddHours(2),
            BillingAddress = new Address { Name = "Buyer", CountryCode = "JP" },
            ShippingAddress = new Address { Name = "Buyer", CountryCode = "JP" },
            LineItems =
            [
                new DraftOrderLineItem
                {
                    Name = "Precision Gear",
                    Quantity = 1,
                    UnitPrice = 150000m,
                    SortOrder = 0
                }
            ]
        };

        var draftServiceMock = new Mock<IDraftOrderService>();
        draftServiceMock
            .Setup(x => x.GetByTokenAsync("fx-missing-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(draft);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(x => x.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var settingsOptions = Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" });
        var currencyService = new CurrencyService(settingsOptions);
        var controller = new DraftOrderCheckoutController(
            draftServiceMock.Object,
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            new LineItemFactory(currencyService),
            currencyService,
            settingsOptions,
            rateLimiter: null,
            exchangeRateCache: exchangeRateCacheMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var actionResult = await controller.StartDraftCheckout("fx-missing-token");

        var objectResult = actionResult.ShouldBeOfType<ObjectResult>();
        objectResult.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        checkoutServiceMock.Verify(
            x => x.CreateBasket(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()),
            Times.Never);
        checkoutServiceMock.Verify(
            x => x.SaveBasketAsync(It.IsAny<SaveBasketParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConvertToInvoiceAsync_WhenSecondLineReservationFails_RollsBackFirstLineAndLeavesDraftOpen()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A", "US");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B", "US");
        var shippingA = dataBuilder.CreateShippingOption("Standard A", warehouseA, fixedCost: 10m);
        dataBuilder.CreateShippingOption("Standard B", warehouseB, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("rollback@example.com");

        var rootA = dataBuilder.CreateProductRoot("Item A");
        var productA = dataBuilder.CreateProduct("Item A", rootA, price: 40m);
        dataBuilder.AddWarehouseToProductRoot(rootA, warehouseA);
        dataBuilder.CreateProductWarehouse(productA, warehouseA, stock: 10, reservedStock: 2);

        var rootB = dataBuilder.CreateProductRoot("Item B");
        var productB = dataBuilder.CreateProduct("Item B", rootB, price: 60m);
        dataBuilder.AddWarehouseToProductRoot(rootB, warehouseB);
        // All 5 units are already reserved by other customers (0 available)
        dataBuilder.CreateProductWarehouse(productB, warehouseB, stock: 5, reservedStock: 5);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            BillingAddress = new AddressDto
            {
                Name = "Rollback Buyer",
                AddressOne = "100 Commerce St",
                TownCity = "Dallas",
                PostalCode = "75201",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingA.Id,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = productA.Id,
                    WarehouseId = warehouseA.Id,
                    Sku = productA.Sku,
                    Name = "Item A",
                    Quantity = 3,
                    UnitPrice = 40m,
                    IsTaxable = false
                },
                new CreateDraftOrderLineItemDto
                {
                    ProductId = productB.Id,
                    WarehouseId = warehouseB.Id,
                    Sku = productB.Sku,
                    Name = "Item B",
                    Quantity = 2,
                    UnitPrice = 60m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            PerformedBy = "Admin"
        });

        convertRes.Success.ShouldBeFalse();
        convertRes.ResultObject.ShouldBeNull();
        convertRes.Messages.ErrorMessages().Select(m => m.Message!)
            .ShouldContain(m => m.Contains("Unable to reserve stock", StringComparison.OrdinalIgnoreCase));

        await using var db = _fixture.CreateDbContext();
        var storedDraft = await db.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draft.Id);
        storedDraft.Status.ShouldBe(DraftOrderStatus.Open);
        storedDraft.ConvertedInvoiceId.ShouldBeNull();
        (await db.Invoices.CountAsync()).ShouldBe(0);

        // First line's reservation must be rolled back cleanly; existing reservations by other customers stay intact
        var pwA = await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == productA.Id && x.WarehouseId == warehouseA.Id);
        pwA.ReservedStock.ShouldBe(2);

        var pwB = await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == productB.Id && x.WarehouseId == warehouseB.Id);
        pwB.ReservedStock.ShouldBe(5);
    }

    [Fact]
    public async Task ConvertToInvoiceAsync_MultiWarehouseDraft_CreatesOneOrderPerWarehouseAndCancelReleasesExactStock()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("East Warehouse", "US");
        var warehouseB = dataBuilder.CreateWarehouse("West Warehouse", "US");
        var shippingA = dataBuilder.CreateShippingOption("East Ground", warehouseA, fixedCost: 12m);
        var shippingB = dataBuilder.CreateShippingOption("West Ground", warehouseB, fixedCost: 8m);
        var customer = dataBuilder.CreateCustomer("multi-wh@example.com");

        var rootA = dataBuilder.CreateProductRoot("East Part");
        var productA = dataBuilder.CreateProduct("East Part", rootA, price: 50m);
        dataBuilder.AddWarehouseToProductRoot(rootA, warehouseA);
        dataBuilder.CreateProductWarehouse(productA, warehouseA, stock: 10, reservedStock: 1);

        var rootB = dataBuilder.CreateProductRoot("West Part");
        var productB = dataBuilder.CreateProduct("West Part", rootB, price: 30m);
        dataBuilder.AddWarehouseToProductRoot(rootB, warehouseB);
        dataBuilder.CreateProductWarehouse(productB, warehouseB, stock: 10, reservedStock: 2);
        await dataBuilder.SaveChangesAsync();

        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            BillingAddress = new AddressDto
            {
                Name = "Multi Warehouse Buyer",
                AddressOne = "200 Logistics Way",
                TownCity = "Denver",
                PostalCode = "80202",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingA.Id,
            ShippingAmount = 12m,
            DiscountAmount = 5m,
            DiscountDescription = "Multi-warehouse rebate",
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = productA.Id,
                    WarehouseId = warehouseA.Id,
                    Sku = productA.Sku,
                    Name = "East Part",
                    Quantity = 2,
                    UnitPrice = 50m,
                    IsTaxable = false
                },
                new CreateDraftOrderLineItemDto
                {
                    ProductId = productB.Id,
                    WarehouseId = warehouseB.Id,
                    Sku = productB.Sku,
                    Name = "West Part",
                    Quantity = 3,
                    UnitPrice = 30m,
                    IsTaxable = false
                }
            ]
        });

        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;

        var convertRes = await draftService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = draft.Id,
            PerformedBy = "Admin"
        });

        convertRes.Success.ShouldBeTrue();
        var invoice = convertRes.ResultObject.ShouldNotBeNull();

        await using (var db = _fixture.CreateDbContext())
        {
            var orders = await db.Orders
                .AsNoTracking()
                .Include(o => o.LineItems)
                .Where(o => o.InvoiceId == invoice.Id)
                .ToListAsync();

            orders.Count.ShouldBe(2);

            var orderA = orders.Single(o => o.WarehouseId == warehouseA.Id);
            orderA.ShippingOptionId.ShouldBe(shippingA.Id);
            orderA.ShippingCost.ShouldBe(12m);
            orderA.LineItems!.ShouldContain(li => li.ProductId == productA.Id && li.Quantity == 2);
            orderA.LineItems!.ShouldContain(li => li.LineItemType == LineItemType.Discount && li.Amount == -5m);
            orderA.LineItems!.ShouldNotContain(li => li.ProductId == productB.Id);

            var orderB = orders.Single(o => o.WarehouseId == warehouseB.Id);
            orderB.ShippingOptionId.ShouldBe(shippingB.Id);
            orderB.ShippingCost.ShouldBe(0m);
            orderB.LineItems!.ShouldContain(li => li.ProductId == productB.Id && li.Quantity == 3);
            orderB.LineItems!.ShouldNotContain(li => li.ProductId == productA.Id);

            var pwA = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == productA.Id && x.WarehouseId == warehouseA.Id);
            pwA.ReservedStock.ShouldBe(3); // 1 existing + 2 reserved

            var pwB = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == productB.Id && x.WarehouseId == warehouseB.Id);
            pwB.ReservedStock.ShouldBe(5); // 2 existing + 3 reserved
        }

        // Cancelling the converted invoice must release each order's lines from that order's exact warehouse
        var cancelRes = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Customer cancelled multi-warehouse draft order"
        });
        cancelRes.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var pwA = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == productA.Id && x.WarehouseId == warehouseA.Id);
            pwA.ReservedStock.ShouldBe(1);

            var pwB = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == productB.Id && x.WarehouseId == warehouseB.Id);
            pwB.ReservedStock.ShouldBe(2);
        }
    }

    [Fact]
    public async Task S07_03_GrossPricingTaxExempt_StripsHomeVatFromShippingAndCustomItems_AndMatchesDraftCheckoutBasket()
    {
        var settingsOptions = _fixture.GetService<IOptions<MerchelloSettings>>();
        var settings = settingsOptions.Value;
        var origPricesIncludeTax = settings.PricesIncludeTax;
        var origShippingPricesIncludeTax = settings.ShippingPricesIncludeTax;
        var origHomeTaxCountry = settings.HomeTaxCountryCode;
        var origDefaultShippingCountry = settings.DefaultShippingCountry;
        var origCurrency = settings.StoreCurrencyCode;

        try
        {
            settings.StoreCurrencyCode = "GBP";
            settings.PricesIncludeTax = true;
            settings.ShippingPricesIncludeTax = true;
            settings.HomeTaxCountryCode = "GB";
            settings.DefaultShippingCountry = "GB";

            _fixture.TaxProviderManagerMock
                .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Core.Tax.Providers.Models.ShippingTaxConfigurationResult.FixedRate(20m));
            _fixture.TaxProviderManagerMock
                .Setup(m => m.GetShippingTaxConfigurationAsync("US", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Core.Tax.Providers.Models.ShippingTaxConfigurationResult.NotTaxed());

            var storeSettingsService = _fixture.GetService<Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService>();
            var draftService = _fixture.GetService<IDraftOrderService>();
            var checkoutService = _fixture.GetService<ICheckoutService>();
            var dataBuilder = _fixture.CreateDataBuilder();
            var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
            dataBuilder.AddServiceRegion(warehouse, "US");
            var shippingOption = dataBuilder.CreateShippingOption("UK Gross Freight", warehouse, fixedCost: 12m);
            var customer = dataBuilder.CreateCustomer("b2b-draft-exempt@example.com");
            customer.TaxExempt = true;
            var productRoot = dataBuilder.CreateProductRoot("Zero-Rated Manual");
            var product = dataBuilder.CreateProduct("Zero-Rated Manual", productRoot, price: 50m);
            dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
            dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
            await dataBuilder.SaveChangesAsync();

            var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerId = customer.Id,
                CustomerEmail = customer.Email,
                CurrencyCode = "GBP",
                TaxExempt = true,
                BillingAddress = new AddressDto
                {
                    Name = "US B2B Buyer",
                    AddressOne = "100 Main St",
                    TownCity = "New York",
                    PostalCode = "10001",
                    CountryCode = "US",
                    Email = customer.Email
                },
                ShippingSameAsBilling = true,
                SelectedShippingOptionId = shippingOption.Id,
                ShippingAmount = 12m,
                ReserveInventory = false,
                LineItems =
                [
                    new CreateDraftOrderLineItemDto
                    {
                        ProductId = product.Id,
                        WarehouseId = warehouse.Id,
                        Sku = product.Sku,
                        Name = "Zero-Rated Manual",
                        Quantity = 1,
                        UnitPrice = 50m,
                        IsTaxable = false
                    },
                    new CreateDraftOrderLineItemDto
                    {
                        ProductId = null,
                        Sku = "CUSTOM-VAT-20",
                        Name = "Custom Bespoke Fitting",
                        Quantity = 1,
                        UnitPrice = 120m,
                        IsTaxable = true,
                        TaxGroupId = null,
                        TaxRate = 20m,
                        LineItemType = LineItemType.Custom
                    }
                ]
            });

            createRes.Success.ShouldBeTrue();
            var draft = createRes.ResultObject!;

            // Non-taxable £50 + Custom £120 stripped 20% -> £100 + Shipping £12 stripped 20% -> £10 = £160.00, Tax £0.00
            draft.Tax.ShouldBe(0m);
            draft.Total.ShouldBe(160.00m);

            // Now generate payment link -> StartDraftCheckout and verify checkout basket total matches £160.00!
            var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
            {
                DraftOrderId = draft.Id,
                BaseOriginUrl = "https://store.example.test"
            });
            linkRes.Success.ShouldBeTrue();
            var token = linkRes.ResultObject!.Token;
            token.ShouldNotBeNullOrWhiteSpace();

            var controller = new DraftOrderCheckoutController(
                draftService,
                checkoutService,
                _fixture.GetService<ICheckoutSessionService>(),
                _fixture.GetService<LineItemFactory>(),
                _fixture.GetService<Core.Shared.Services.Interfaces.ICurrencyService>(),
                settingsOptions,
                storeSettingsService: storeSettingsService)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            var actionResult = await controller.StartDraftCheckout(token);
            actionResult.ShouldBeOfType<OkObjectResult>();

            await using var db = _fixture.CreateDbContext();
            var baskets = await db.Baskets.AsNoTracking().ToListAsync();
            var basket = baskets.Last();
            basket.Tax.ShouldBe(0m);
            basket.Total.ShouldBe(160.00m);
        }
        finally
        {
            settings.StoreCurrencyCode = origCurrency;
            settings.PricesIncludeTax = origPricesIncludeTax;
            settings.ShippingPricesIncludeTax = origShippingPricesIncludeTax;
            settings.HomeTaxCountryCode = origHomeTaxCountry;
            settings.DefaultShippingCountry = origDefaultShippingCountry;
        }
    }
}
