using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

[Collection("Integration Tests")]
public class AuditBatchB05InvoiceEditAndCustomStatusTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB05InvoiceEditAndCustomStatusTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S03_02_InvoiceEdit_PreviewAndEdit_WithExternalTaxAndCrossBorderDynamicVat_StripsHomeVatAndMatchesInvoiceTotal()
    {
        var settings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var origCurrency = settings.StoreCurrencyCode;
        var origPricesInc = settings.PricesIncludeTax;
        var origShipInc = settings.ShippingPricesIncludeTax;
        var origDynamic = settings.EnableCrossBorderDynamicVat;
        var origHome = settings.HomeTaxCountryCode;
        var origDefaultShip = settings.DefaultShippingCountry;

        try
        {
            settings.StoreCurrencyCode = "GBP";
            settings.PricesIncludeTax = true;
            settings.ShippingPricesIncludeTax = true;
            settings.EnableCrossBorderDynamicVat = true;
            settings.HomeTaxCountryCode = "GB";
            settings.DefaultShippingCountry = "GB";

            _fixture.TaxProviderManagerMock
                .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));
            _fixture.TaxProviderManagerMock
                .Setup(m => m.GetShippingTaxConfigurationAsync("DE", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(19m));

            var dataBuilder = _fixture.CreateDataBuilder();
            var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
            _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
            _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
            var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
            var shippingOption = dataBuilder.CreateShippingOption("EU Express", warehouse, fixedCost: 12m);
            var productRoot = dataBuilder.CreateProductRoot("Cross-Border Vase", taxGroup);
            var product = dataBuilder.CreateProduct("Cross-Border Vase", productRoot, price: 120m);
            dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
            dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 1);

            var customer = dataBuilder.CreateCustomer("de-edit@example.com");
            var invoice = dataBuilder.CreateInvoice(customer.Email, 130.90m, customer);
            invoice.CurrencyCode = "GBP";
            invoice.StoreCurrencyCode = "GBP";
            invoice.PricesIncludeTax = true;
            invoice.ShippingAddress = new Address
            {
                Name = "Max Mustermann",
                AddressOne = "Strasse 1",
                TownCity = "Berlin",
                PostalCode = "10115",
                CountryCode = "DE",
                Email = customer.Email
            };
            var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
            order.ShippingCost = 12m;
            var lineItem = dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 120m);
            lineItem.IsTaxable = true;
            lineItem.TaxRate = 19m;
            lineItem.TaxGroupId = taxGroup.Id;
            await dataBuilder.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var capturedRequests = new List<TaxOrchestrationRequest>();
            var taxOrchMock = new Mock<ITaxOrchestrationService>();
            taxOrchMock
                .Setup(x => x.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
                .Callback<TaxOrchestrationRequest, CancellationToken>((req, _) => capturedRequests.Add(req))
                .ReturnsAsync((TaxOrchestrationRequest req, CancellationToken _) =>
                {
                    var lineNet = req.LineItems.Sum(li => li.Amount * li.Quantity);
                    var lineTax = Math.Round(lineNet * 0.19m, 2, MidpointRounding.AwayFromZero);
                    var shipTax = Math.Round(req.ShippingAmount * 0.19m, 2, MidpointRounding.AwayFromZero);
                    return TaxOrchestrationResult.Provider(
                        "avalara",
                        TaxCalculationResult.Successful(
                            totalTax: lineTax + shipTax,
                            lineResults: req.LineItems.Select(li => new LineTaxResult
                            {
                                Sku = li.Sku,
                                TaxRate = 19m,
                                TaxAmount = Math.Round(li.Amount * li.Quantity * 0.19m, 2, MidpointRounding.AwayFromZero),
                                IsTaxable = li.IsTaxable
                            }).ToList(),
                            shippingTax: shipTax,
                            isEstimated: false));
                });

            var editService = CreateInvoiceEditService(taxOrchestrationService: taxOrchMock.Object);

            // 1. PreviewInvoiceEditAsync
            var preview = await editService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
            {
                EditReason = "Cross-border VAT preview check"
            });
            preview.ShouldNotBeNull();
            preview!.Tax.ShouldBe(20.90m);
            preview.Total.ShouldBe(130.90m);

            // 2. EditInvoiceAsync (persist)
            var editResult = await editService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                Request = new EditInvoiceDto { EditReason = "Cross-border VAT edit check" },
                AuthorId = Guid.NewGuid(),
                AuthorName = "Admin"
            });
            editResult.Success.ShouldBeTrue(editResult.ErrorMessage);

            capturedRequests.Count.ShouldBe(2);
            foreach (var req in capturedRequests)
            {
                req.PricesIncludeTax.ShouldBeFalse();
                req.ShippingPricesIncludeTax.ShouldBeFalse();
                req.LineItems.ShouldHaveSingleItem().Amount.ShouldBe(100.00m);
                req.ShippingAmount.ShouldBe(10.00m);
            }

            await using var db = _fixture.CreateDbContext();
            var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            savedInvoice.Tax.ShouldBe(20.90m);
            savedInvoice.Total.ShouldBe(130.90m);
        }
        finally
        {
            settings.StoreCurrencyCode = origCurrency;
            settings.PricesIncludeTax = origPricesInc;
            settings.ShippingPricesIncludeTax = origShipInc;
            settings.EnableCrossBorderDynamicVat = origDynamic;
            settings.HomeTaxCountryCode = origHome;
            settings.DefaultShippingCountry = origDefaultShip;
        }
    }

    [Fact]
    public async Task S04_04_InvoiceEdit_WhenBulkPoolCouponConcurrentlyExhausted_FailsAndRollsBackEdit()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var productRoot = dataBuilder.CreateProductRoot("Jacket");
        var product = dataBuilder.CreateProduct("Jacket", productRoot, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 1);

        var customer = dataBuilder.CreateCustomer("bulk-edit@example.com");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 100m, customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        order.ShippingCost = 0m;
        var lineItem = dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m);
        lineItem.IsTaxable = false;
        lineItem.TaxRate = 0m;

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "VIP Bulk Pool",
            Method = DiscountMethod.Code,
            Category = DiscountCategory.AmountOffOrder,
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            Status = DiscountStatus.Active,
            IsBulkCodePool = true,
            ShowInFeed = false
        };
        _fixture.DbContext.Discounts.Add(discount);
        _fixture.DbContext.DiscountCouponCodes.Add(new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            Code = "VIP-USED-01",
            MaxRedemptions = 1,
            RedemptionCount = 1, // Already exhausted!
            IsRevoked = false
        });
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate a TOCTOU where ValidateCodeAsync passed just before the final redemption committed
        var engineMock = new Mock<IDiscountEngine>();
        engineMock
            .Setup(e => e.ValidateCodeAsync("VIP-USED-01", It.IsAny<DiscountContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DiscountValidationResult.Valid(discount));
        engineMock
            .Setup(e => e.CalculateAsync(discount, It.IsAny<DiscountContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiscountCalculationResult { Success = true, TotalDiscountAmount = 15m });

        var editService = CreateInvoiceEditService(discountEngine: engineMock.Object);

        var editResult = await editService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                OrderDiscountCodes = ["VIP-USED-01"],
                EditReason = "Apply bulk coupon"
            },
            AuthorId = Guid.NewGuid(),
            AuthorName = "Admin"
        });

        editResult.Success.ShouldBeFalse();
        editResult.ErrorMessage.ShouldNotBeNull();
        editResult.ErrorMessage!.ShouldContain("VIP-USED-01");

        await using var db = _fixture.CreateDbContext();
        var discountLines = await db.LineItems.AsNoTracking()
            .Where(li => li.OrderId == order.Id && li.LineItemType == LineItemType.Discount)
            .ToListAsync();
        discountLines.ShouldBeEmpty();

        var usages = await db.DiscountUsages.AsNoTracking()
            .Where(u => u.InvoiceId == invoice.Id)
            .ToListAsync();
        usages.ShouldBeEmpty();
    }

    [Fact]
    public async Task S07_06_CustomOrderStatus_SyncMappedOrderStatus_EnforcesLifecycleTransitionsTimestampsAndStockRelease()
    {
        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var productRoot = dataBuilder.CreateProductRoot("Chair");
        var product = dataBuilder.CreateProduct("Chair", productRoot, price: 80m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 2);

        var customer = dataBuilder.CreateCustomer("custom-status@example.com");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 160m, customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(order, product, quantity: 2, amount: 80m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var cancelCustomRes = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "fraud-cancelled",
            Name = "Fraud Cancelled",
            ColorHex = "#dc2626",
            MappedOrderStatus = OrderStatus.Cancelled,
            IsActive = true
        });
        cancelCustomRes.Success.ShouldBeTrue();

        var pendingCustomRes = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "awaiting-review",
            Name = "Awaiting Review",
            ColorHex = "#2563eb",
            MappedOrderStatus = OrderStatus.Pending,
            IsActive = true
        });
        pendingCustomRes.Success.ShouldBeTrue();

        // 1. Transition Pending -> Cancelled via custom status must populate CancelledDate, release ReservedStock, and cancel invoice
        var assignCancel = await customStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = order.Id,
            CustomOrderStatusId = cancelCustomRes.ResultObject!.Id,
            SyncMappedOrderStatus = true,
            Reason = "Suspected fraud"
        });
        assignCancel.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var savedOrder = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            savedOrder.Status.ShouldBe(OrderStatus.Cancelled);
            savedOrder.CancelledDate.ShouldNotBeNull();
            savedOrder.CustomOrderStatusId.ShouldBe(cancelCustomRes.ResultObject.Id);

            var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            savedInvoice.IsCancelled.ShouldBeTrue();

            var pw = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
            pw.ReservedStock.ShouldBe(0);
        }

        // 2. Illegal transition Cancelled -> Pending via SyncMappedOrderStatus must be rejected
        var illegalAssign = await customStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = order.Id,
            CustomOrderStatusId = pendingCustomRes.ResultObject!.Id,
            SyncMappedOrderStatus = true
        });
        illegalAssign.Success.ShouldBeFalse();

        await using (var db = _fixture.CreateDbContext())
        {
            var savedOrder = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
            savedOrder.Status.ShouldBe(OrderStatus.Cancelled);
            savedOrder.CustomOrderStatusId.ShouldBe(cancelCustomRes.ResultObject.Id);
        }
    }

    [Fact]
    public async Task S07_07_InvoiceEdit_AddingDigitalProduct_DoesNotReservePhysicalWarehouseStock()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Physical Warehouse", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var physRoot = dataBuilder.CreateProductRoot("Physical Mug");
        var physProduct = dataBuilder.CreateProduct("Physical Mug", physRoot, price: 20m);
        dataBuilder.AddWarehouseToProductRoot(physRoot, warehouse);
        dataBuilder.CreateProductWarehouse(physProduct, warehouse, stock: 10, reservedStock: 1);

        var digitalRoot = dataBuilder.CreateProductRoot("Digital E-Book");
        digitalRoot.IsDigitalProduct = true;
        var digitalProduct = dataBuilder.CreateProduct("Digital E-Book", digitalRoot, price: 15m);
        // Simulate a tracked zero-stock row on the physical warehouse
        dataBuilder.AddWarehouseToProductRoot(digitalRoot, warehouse);
        dataBuilder.CreateProductWarehouse(digitalProduct, warehouse, stock: 0, reservedStock: 0, trackStock: true);

        var customer = dataBuilder.CreateCustomer("digital-edit@example.com");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 25m, customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        order.ShippingCost = 5m;
        dataBuilder.CreateLineItem(order, physProduct, quantity: 1, amount: 20m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var editService = _fixture.GetService<IInvoiceEditService>();
        var result = await editService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                ProductsToAdd =
                [
                    new AddProductToOrderDto
                    {
                        ProductId = digitalProduct.Id,
                        Quantity = 2
                    }
                ],
                EditReason = "Add digital product"
            },
            AuthorId = Guid.NewGuid(),
            AuthorName = "Admin"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);

        await using var db = _fixture.CreateDbContext();
        var digitalPw = await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == digitalProduct.Id && x.WarehouseId == warehouse.Id);
        digitalPw.ReservedStock.ShouldBe(0);
    }

    private InvoiceEditService CreateInvoiceEditService(
        ITaxOrchestrationService? taxOrchestrationService = null,
        IDiscountEngine? discountEngine = null)
    {
        return new InvoiceEditService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<ITaxService>(),
            _fixture.TaxProviderManagerMock.Object,
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceEditService>.Instance,
            discountEngine: discountEngine ?? _fixture.GetService<IDiscountEngine>(),
            discountService: _fixture.GetService<IDiscountService>(),
            taxOrchestrationService: taxOrchestrationService ?? _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            productService: _fixture.GetService<IProductService>());
    }
}
