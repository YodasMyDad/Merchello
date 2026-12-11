using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

[Collection("Integration Tests")]
public class AuditBatchB04StockReversalAndCouponTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB04StockReversalAndCouponTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S03_01_CreateOrderFromBasketAsync_ClearsMismatchedCurrencyPresentmentUnitPriceOverride()
    {
        _fixture.ResetDatabase();
        _fixture.SetExchangeRate("GBP", "USD", 1.25m);

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Jacket", taxGroup);
        var product = builder.CreateProduct("Jacket L", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        await builder.SaveChangesAsync();

        var basket = checkoutService.CreateBasket("GBP", "£");
        basket.BillingAddress = builder.CreateTestAddress(email: "fx@example.com", countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: "fx@example.com", countryCode: "GB");

        var lineItem = checkoutService.CreateLineItem(product, 1);
        lineItem.PriceListId = Guid.NewGuid();
        lineItem.PresentmentUnitPriceOverride = 80m;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = "EUR"; // Mismatched with GBP!
        basket.LineItems.Add(lineItem);
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 0m
        });
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var init = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = "fx@example.com"
        });
        init.Success.ShouldBeTrue();
        var group = init.ResultObject!.GroupingResult.Groups.First();
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey }
        };

        var created = await invoiceService.CreateOrderFromBasketAsync(init.ResultObject.Basket, session);
        created.Success.ShouldBeTrue();

        var orderItem = created.ResultObject!.Orders!
            .SelectMany(o => o.LineItems ?? [])
            .Single(li => li.LineItemType == LineItemType.Product);

        orderItem.PriceListId.ShouldBeNull();
        orderItem.PresentmentUnitPriceOverride.ShouldBeNull();
    }

    [Fact]
    public async Task S07_01_CancelOrderAsync_And_UpdateOrderStatusCancelled_CancelPreparingShipmentsAndReverseAllocatedStock()
    {
        _fixture.ResetDatabase();

        var invoiceService = _fixture.GetService<IInvoiceService>();
        var shipmentService = _fixture.GetService<IShipmentService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        // Case 1: CancelOrderAsync
        var (order1, product1, warehouse1, shipment1) = await SeedOrderWithPreparingShipmentAsync(
            initialStock: 10, orderQty: 3, shipmentService, inventoryService);

        var cancelResult = await invoiceService.CancelOrderAsync(order1.Id, "Customer cancelled before dispatch");
        cancelResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var pw1 = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product1.Id && x.WarehouseId == warehouse1.Id);
        var reloadedShipment1 = await _fixture.DbContext.Shipments.SingleAsync(x => x.Id == shipment1.Id);
        reloadedShipment1.Status.ShouldBe(ShipmentStatus.Cancelled);
        pw1.Stock.ShouldBe(10);
        pw1.ReservedStock.ShouldBe(0);

        // Case 2: UpdateOrderStatusAsync(..., OrderStatus.Cancelled)
        var (order2, product2, warehouse2, shipment2) = await SeedOrderWithPreparingShipmentAsync(
            initialStock: 10, orderQty: 4, shipmentService, inventoryService);

        var statusResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = order2.Id,
            NewStatus = OrderStatus.Cancelled,
            Reason = "3PL cancelled before handover"
        });
        statusResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var pw2 = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product2.Id && x.WarehouseId == warehouse2.Id);
        var reloadedShipment2 = await _fixture.DbContext.Shipments.SingleAsync(x => x.Id == shipment2.Id);
        reloadedShipment2.Status.ShouldBe(ShipmentStatus.Cancelled);
        pw2.Stock.ShouldBe(10);
        pw2.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task XB_08_SoftDeleteInvoicesAsync_CancelsPreparingShipmentsAndReversesAllocatedStock()
    {
        _fixture.ResetDatabase();

        var invoiceService = _fixture.GetService<IInvoiceService>();
        var shipmentService = _fixture.GetService<IShipmentService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var (order, product, warehouse, shipment) = await SeedOrderWithPreparingShipmentAsync(
            initialStock: 10, orderQty: 5, shipmentService, inventoryService);

        var deleted = await invoiceService.SoftDeleteInvoicesAsync([order.InvoiceId]);
        deleted.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var pw = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        var reloadedShipment = await _fixture.DbContext.Shipments.SingleAsync(x => x.Id == shipment.Id);
        reloadedShipment.Status.ShouldBe(ShipmentStatus.Cancelled);
        pw.Stock.ShouldBe(10);
        pw.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task S04_05_MultiUseBulkCouponCode_SupersedingFirstInvoice_RollsBackRedemptionCountEvenAfterSecondRedemption()
    {
        _fixture.ResetDatabase();

        var discountService = _fixture.GetService<IDiscountService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Sneaker", taxGroup);
        var product = builder.CreateProduct("Sneaker 10", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();

        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Multi-Use Bulk Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "POOLROOT",
            IsBulkCodePool = true,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountRes.Success.ShouldBeTrue();
        var discount = discountRes.ResultObject!;
        await discountService.ActivateAsync(discount.Id);

        var poolCode = new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            Code = "MULTI2USE",
            BatchName = "Batch1",
            MaxRedemptions = 2,
            RedemptionCount = 0,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.DiscountCouponCodes.Add(poolCode);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Customer A redeems MULTI2USE -> Invoice 1 (RedemptionCount = 1, RedeemedInvoiceId = inv1)
        var (basketA, sessionA) = await CreateBasketWithBulkCouponAsync(
            "cust-a@example.com", product, "MULTI2USE", checkoutService, checkoutDiscountService, builder);
        var inv1Res = await invoiceService.CreateOrderFromBasketAsync(basketA, sessionA);
        inv1Res.Success.ShouldBeTrue(string.Join("; ", inv1Res.Messages.Select(m => m.Message)));
        var inv1 = inv1Res.ResultObject!;

        // Customer B redeems SAME MULTI2USE -> Invoice 2 (RedemptionCount = 2, RedeemedInvoiceId overwritten to inv2!)
        var (basketB, sessionB) = await CreateBasketWithBulkCouponAsync(
            "cust-b@example.com", product, "MULTI2USE", checkoutService, checkoutDiscountService, builder);
        var inv2Res = await invoiceService.CreateOrderFromBasketAsync(basketB, sessionB);
        inv2Res.Success.ShouldBeTrue(string.Join("; ", inv2Res.Messages.Select(m => m.Message)));
        var inv2 = inv2Res.ResultObject!;

        _fixture.DbContext.ChangeTracker.Clear();
        var afterBoth = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == poolCode.Id);
        afterBoth.RedemptionCount.ShouldBe(2);
        afterBoth.RedeemedInvoiceId.ShouldBe(inv2.Id);

        // Customer A removes coupon & creates replacement invoice (supersedes inv1 even though RedeemedInvoiceId == inv2!)
        basketA.LineItems.RemoveAll(li => li.LineItemType == LineItemType.Discount);
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basketA, CountryCode = "GB", ShippingAmountOverride = 0m });
        basketA.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basketA });

        var inv1Replacement = await invoiceService.CreateOrderFromBasketAsync(basketA, sessionA);
        inv1Replacement.Success.ShouldBeTrue(string.Join("; ", inv1Replacement.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        var afterSupersede = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == poolCode.Id);
        afterSupersede.RedemptionCount.ShouldBe(1);
        afterSupersede.RedeemedInvoiceId.ShouldBe(inv2.Id);

        // Cancelling inv2 decrements the remaining redemption down to 0 and clears RedeemedInvoiceId
        var cancelInv2 = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = inv2.Id,
            Reason = "Customer cancelled"
        });
        cancelInv2.Success.ShouldBeTrue(string.Join("; ", cancelInv2.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        var afterCancel = await _fixture.DbContext.DiscountCouponCodes.AsNoTracking().SingleAsync(c => c.Id == poolCode.Id);
        afterCancel.RedemptionCount.ShouldBe(0);
        afterCancel.RedeemedInvoiceId.ShouldBeNull();
    }

    [Fact]
    public async Task S04_06_GenerateUniqueCode_IsDeprecatedAndGenerateUniqueCodeAsync_ChecksBothTables()
    {
        _fixture.ResetDatabase();

        var interfaceMethod = typeof(IDiscountService).GetMethod(nameof(IDiscountService.GenerateUniqueCode));
        interfaceMethod.ShouldNotBeNull();
        interfaceMethod!.GetCustomAttribute<ObsoleteAttribute>().ShouldNotBeNull();

        var discountService = _fixture.GetService<IDiscountService>();
        var discountRes = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "EXISTING1",
            IsBulkCodePool = true,
            ValueType = DiscountValueType.FixedAmount,
            Value = 5m
        });
        discountRes.Success.ShouldBeTrue();

        _fixture.DbContext.DiscountCouponCodes.Add(new DiscountCouponCode
        {
            Id = Guid.NewGuid(),
            DiscountId = discountRes.ResultObject!.Id,
            Code = "POOLCODE",
            MaxRedemptions = 1,
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();

        var generated = await discountService.GenerateUniqueCodeAsync(8);
        generated.Length.ShouldBeGreaterThanOrEqualTo(8);
        generated.ShouldNotBe("EXISTING1");
        generated.ShouldNotBe("POOLCODE");
    }

    private async Task<(Order Order, Core.Products.Models.Product Product, Core.Warehouses.Models.Warehouse Warehouse, Shipment Shipment)>
        SeedOrderWithPreparingShipmentAsync(
            int initialStock,
            int orderQty,
            IShipmentService shipmentService,
            IInventoryService inventoryService)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse($"WH-{Guid.NewGuid():N}", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot($"Prod-{Guid.NewGuid():N}", taxGroup);
        var product = builder.CreateProduct($"Var-{Guid.NewGuid():N}", root, 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: initialStock, trackStock: true);
        var customer = builder.CreateCustomer($"buyer-{Guid.NewGuid():N}@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 25m * orderQty, customer: customer);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: orderQty, amount: 25m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, orderQty)).ResultObject.ShouldBeTrue();

        var shipRes = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = orderQty }
        });
        shipRes.Success.ShouldBeTrue(string.Join("; ", shipRes.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        var pwBefore = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pwBefore.Stock.ShouldBe(initialStock - orderQty);
        pwBefore.ReservedStock.ShouldBe(0);

        return (order, product, warehouse, shipRes.ResultObject!);
    }

    private async Task<(Basket Basket, CheckoutSession Session)> CreateBasketWithBulkCouponAsync(
        string email,
        Core.Products.Models.Product product,
        string couponCode,
        ICheckoutService checkoutService,
        ICheckoutDiscountService checkoutDiscountService,
        TestDataBuilder builder)
    {
        var basket = checkoutService.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(product, 1), "GB");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var applyRes = await checkoutDiscountService.ApplyDiscountCodeAsync(basket, couponCode, "GB");
        applyRes.Success.ShouldBeTrue(string.Join("; ", applyRes.Messages.Select(m => m.Message)));
        basket = applyRes.ResultObject!;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var init = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = email
        });
        init.Success.ShouldBeTrue(string.Join("; ", init.Messages.Select(m => m.Message)));
        var group = init.ResultObject!.GroupingResult.Groups.First();
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey }
        };

        return (init.ResultObject.Basket, session);
    }
}
