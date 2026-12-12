using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Testing.Host;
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
public class AuditBatchB17InvoiceEditManualAndCancellationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB17InvoiceEditManualAndCancellationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S07_04_EditInvoiceAsync_DuplicateRemovedLineItems_ReleasesStockOnlyOnce()
    {
        _fixture.ResetDatabase();

        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Widget", taxGroup);
        var product = builder.CreateProduct("Widget A", root, price: 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 20, reservedStock: 0, trackStock: true);
        var invoice = builder.CreateInvoice(total: 125m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var lineItem = builder.CreateLineItem(order, product, quantity: 5, amount: 25m);
        await builder.SaveChangesAsync();

        // Reserve 5 for this invoice + 4 held by another active order (total ReservedStock = 9)
        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 9)).ResultObject.ShouldBeTrue();

        var editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                RemovedLineItems =
                [
                    new RemoveLineItemDto { Id = lineItem.Id, ShouldReturnToStock = true },
                    new RemoveLineItemDto { Id = lineItem.Id, ShouldReturnToStock = true }
                ],
                EditReason = "Duplicate removal entry test"
            }
        });

        editResult.Success.ShouldBeTrue(editResult.ErrorMessage);

        _fixture.DbContext.ChangeTracker.Clear();
        var pw = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        // Exactly 5 released (9 -> 4), NOT 10 (which would wipe out the other order's 4 reserved units)
        pw.ReservedStock.ShouldBe(4);
    }

    [Fact]
    public async Task S07_04_EditInvoiceAsync_ConcurrentRemovalAndConcurrentQtyIncrease_ReconcileStockWithoutDoubleReleaseOrLeak()
    {
        _fixture.ResetDatabase();

        var invoiceEditService = _fixture.GetService<IInvoiceEditService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Gadget", taxGroup);
        var productA = builder.CreateProduct("Gadget A", root, price: 20m);
        var productB = builder.CreateProduct("Gadget B", root, price: 30m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: 30, reservedStock: 0, trackStock: true);
        builder.CreateProductWarehouse(productB, warehouse, stock: 30, reservedStock: 0, trackStock: true);

        var invoice1 = builder.CreateInvoice(total: 100m);
        var order1 = builder.CreateOrder(invoice1, warehouse, shippingOption, OrderStatus.Pending);
        var lineItemA = builder.CreateLineItem(order1, productA, quantity: 5, amount: 20m);

        var invoice2 = builder.CreateInvoice(total: 30m);
        var order2 = builder.CreateOrder(invoice2, warehouse, shippingOption, OrderStatus.Pending);
        var lineItemB = builder.CreateLineItem(order2, productB, quantity: 1, amount: 30m);
        await builder.SaveChangesAsync();

        // ProductA: 5 reserved for invoice1 + 3 for another order = 8
        (await inventoryService.ReserveStockAsync(productA.Id, warehouse.Id, 8)).ResultObject.ShouldBeTrue();
        // ProductB: 1 reserved for invoice2
        (await inventoryService.ReserveStockAsync(productB.Id, warehouse.Id, 1)).ResultObject.ShouldBeTrue();

        // Two edits started back-to-back never interleave on SQLite (call 1 finishes before call 2 starts), so place
        // the competing edit in the real race window instead: after this edit has planned its stock deltas from a
        // committed read and is consulting inventory OUTSIDE any scope, a competing edit of the same line commits.
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        InvoiceEditService? racingEditService = null;
        EditInvoiceParameters? pendingCompetingEdit = null;
        Guid? competingEditProductId = null;
        var competingEditsCommitted = 0;
        var realInventory = inventoryService;
        var inventoryMock = new Mock<IInventoryService>();
        inventoryMock
            .Setup(i => i.IsStockTrackedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid productId, Guid warehouseId, CancellationToken ct) =>
            {
                if (pendingCompetingEdit != null &&
                    productId == competingEditProductId &&
                    !TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider))
                {
                    var competingEdit = pendingCompetingEdit;
                    pendingCompetingEdit = null;
                    (await racingEditService!.EditInvoiceAsync(competingEdit, ct)).Success.ShouldBeTrue();
                    competingEditsCommitted++;
                }

                return await realInventory.IsStockTrackedAsync(productId, warehouseId, ct);
            });
        inventoryMock
            .Setup(i => i.GetAvailableStockAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid productId, Guid warehouseId, CancellationToken ct) => realInventory.GetAvailableStockAsync(productId, warehouseId, ct));
        inventoryMock
            .Setup(i => i.ReserveStockAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((Guid productId, Guid warehouseId, int quantity, CancellationToken ct) => realInventory.ReserveStockAsync(productId, warehouseId, quantity, ct));
        inventoryMock
            .Setup(i => i.ReleaseReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((Guid productId, Guid warehouseId, int quantity, CancellationToken ct) => realInventory.ReleaseReservationAsync(productId, warehouseId, quantity, ct));
        racingEditService = CreateInvoiceEditServiceWithInventory(inventoryMock.Object);

        EditInvoiceParameters RemoveLineA(string reason) => new()
        {
            InvoiceId = invoice1.Id,
            Request = new EditInvoiceDto
            {
                RemovedLineItems = [new RemoveLineItemDto { Id = lineItemA.Id, ShouldReturnToStock = true }],
                EditReason = reason
            }
        };

        EditInvoiceParameters RaiseLineB(string reason) => new()
        {
            InvoiceId = invoice2.Id,
            Request = new EditInvoiceDto
            {
                LineItems = [new EditLineItemDto { Id = lineItemB.Id, Quantity = 4 }],
                EditReason = reason
            }
        };

        // Act 1: a competing removal of lineItemA (qty 5) commits inside this removal's race window
        pendingCompetingEdit = RemoveLineA("Competing removal");
        competingEditProductId = productA.Id;
        var removeResult = await racingEditService.EditInvoiceAsync(RemoveLineA("Racing removal"));

        // Act 2: a competing quantity raise (1 -> 4) on lineItemB commits inside this raise's race window, after
        // which the racing raise pre-reserves its own planned +3 before reaching its write scope
        pendingCompetingEdit = RaiseLineB("Competing raise");
        competingEditProductId = productB.Id;
        var raiseResult = await racingEditService.EditInvoiceAsync(RaiseLineB("Racing raise"));

        competingEditsCommitted.ShouldBe(2, "Each competing edit must run inside the racing edit's window.");

        // The loser may reject the stale plan (optimistic concurrency) but must never fail for any other reason
        foreach (var racingResult in new[] { removeResult, raiseResult }.Where(r => !r.Success))
        {
            racingResult.ErrorMessage.ShouldNotBeNull();
            racingResult.ErrorMessage.ShouldContain("modified concurrently");
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var pwA = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == productA.Id && x.WarehouseId == warehouse.Id);
        var pwB = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == productB.Id && x.WarehouseId == warehouse.Id);

        // ProductA released 5 exactly once (8 -> 3, never 0)
        pwA.ReservedStock.ShouldBe(3);
        // ProductB increased reserved by +3 exactly once (1 -> 4, never 7)
        pwB.ReservedStock.ShouldBe(4);
    }

    [Fact]
    public async Task S07_13_CreateManualOrderAsync_SetsPricesIncludeTax_AndAvoidsDoubleTaxOnSubsequentGrossEdit()
    {
        _fixture.ResetDatabase();

        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevShipInc = runtime.Merchello.ShippingPricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.ShippingPricesIncludeTax = true;
            runtime.Merchello.HomeTaxCountryCode = "GB";
            runtime.Merchello.DefaultShippingCountry = "GB";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var invoiceService = _fixture.GetService<IInvoiceService>();
            var invoiceEditService = _fixture.GetService<IInvoiceEditService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK Standard 20%", 20m);
            var warehouse = builder.CreateWarehouse("UK WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            builder.CreateShippingOption("UK Free", warehouse, fixedCost: 0m);
            var root = builder.CreateProductRoot("Gross Coat", taxGroup);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("Gross Coat M", root, price: 120m);
            builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
            await builder.SaveChangesAsync();

            var address = new AddressDto
            {
                Name = "Alex Buyer",
                Email = "gross-manual@example.com",
                AddressOne = "1 High St",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB"
            };

            // Case 1: Manual order with NO custom items, then edited to add a £120 gross product
            var emptyManual = await invoiceService.CreateManualOrderAsync(new CreateManualOrderDto
            {
                BillingAddress = address,
                ShippingAddress = address
            }, authorId: null, authorName: "Admin");

            emptyManual.Success.ShouldBeTrue(emptyManual.ErrorMessage);
            var emptyInvoiceId = emptyManual.Data!.InvoiceId!.Value;

            _fixture.DbContext.ChangeTracker.Clear();
            var savedEmpty = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == emptyInvoiceId);
            savedEmpty.PricesIncludeTax.ShouldBeTrue();

            var editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = emptyInvoiceId,
                Request = new EditInvoiceDto
                {
                    ProductsToAdd =
                    [
                        new AddProductToOrderDto
                        {
                            ProductId = product.Id,
                            WarehouseId = warehouse.Id,
                            Quantity = 1
                        }
                    ],
                    EditReason = "Add £120 gross item"
                }
            });
            editResult.Success.ShouldBeTrue(editResult.ErrorMessage);

            _fixture.DbContext.ChangeTracker.Clear();
            var editedInvoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == emptyInvoiceId);
            editedInvoice.PricesIncludeTax.ShouldBeTrue();
            editedInvoice.Total.ShouldBe(120m);
            editedInvoice.Tax.ShouldBe(20m);

            // Case 2: Manual order created directly with a £120 gross custom item
            var customManual = await invoiceService.CreateManualOrderAsync(new CreateManualOrderDto
            {
                BillingAddress = address,
                ShippingAddress = address,
                CustomItems =
                [
                    new AddCustomItemDto
                    {
                        Name = "Bespoke Gross Item",
                        Sku = "BESPOKE-120",
                        Price = 120m,
                        Cost = 50m,
                        Quantity = 1,
                        TaxGroupId = taxGroup.Id,
                        IsPhysicalProduct = true
                    }
                ]
            }, authorId: null, authorName: "Admin");

            customManual.Success.ShouldBeTrue(customManual.ErrorMessage);
            _fixture.DbContext.ChangeTracker.Clear();
            var savedCustom = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == customManual.Data!.InvoiceId!.Value);
            savedCustom.PricesIncludeTax.ShouldBeTrue();
            savedCustom.Total.ShouldBe(120m);
            savedCustom.Tax.ShouldBe(20m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.ShippingPricesIncludeTax = prevShipInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Fact]
    public async Task S07_13_CreateManualOrderAsync_ExecutesExternalTaxOrchestrationOutsideWriteEFCoreScope()
    {
        _fixture.ResetDatabase();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard 10%", 10m);
        var warehouse = builder.CreateWarehouse("US WH", "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        await builder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        bool? scopeHeldDuringTaxCall = null;

        var taxOrchestrationMock = new Mock<ITaxOrchestrationService>();
        taxOrchestrationMock
            .Setup(x => x.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((TaxOrchestrationRequest _, CancellationToken _) =>
            {
                // A scope opened here would NEST into any scope CreateManualOrderAsync still held (same DbContext
                // and transaction) and succeed either way, so probe the ambient scope of the calling flow instead.
                scopeHeldDuringTaxCall = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                return Task.FromResult(TaxOrchestrationResult.Centralized());
            });

        var invoiceService = CreateInvoiceServiceWithOverrides(taxOrchestrationService: taxOrchestrationMock.Object);

        var result = await invoiceService.CreateManualOrderAsync(new CreateManualOrderDto
        {
            BillingAddress = new AddressDto
            {
                Name = "Test User",
                Email = "manual-no-lock@example.com",
                AddressOne = "10 Main St",
                TownCity = "Austin",
                PostalCode = "78701",
                CountryCode = "US"
            },
            CustomItems =
            [
                new AddCustomItemDto
                {
                    Name = "Custom Desk",
                    Sku = "DESK-1",
                    Price = 100m,
                    Quantity = 1,
                    TaxGroupId = taxGroup.Id,
                    IsPhysicalProduct = true
                }
            ]
        }, authorId: null, authorName: "Admin");

        result.Success.ShouldBeTrue(result.ErrorMessage);
        scopeHeldDuringTaxCall.ShouldBe(false, "External tax orchestration ran while an EFCoreScope was still open.");
        taxOrchestrationMock.Verify(x => x.CalculateAsync(It.IsAny<TaxOrchestrationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task XB_04_ConcurrentCancelOrderAndCancelInvoice_ReversesPreparingShipmentStockOnlyOnce()
    {
        _fixture.ResetDatabase();

        var shipmentService = _fixture.GetService<IShipmentService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Camera", taxGroup);
        var product = builder.CreateProduct("Camera Pro", root, price: 200m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 0, trackStock: true);
        var invoice = builder.CreateInvoice(total: 400m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: 2, amount: 200m);
        await builder.SaveChangesAsync();

        // Reserve 2, then create Preparing shipment (allocates 2 -> Stock = 8, Reserved = 0)
        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 2)).ResultObject.ShouldBeTrue();
        var shipmentResult = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 2 }
        });
        shipmentResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var pwBefore = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pwBefore.Stock.ShouldBe(8);
        pwBefore.ReservedStock.ShouldBe(0);

        // Three tasks started back-to-back never interleave on SQLite, so place the competing cancellations in the
        // order cancel's real race window instead: after its read, inside the cancelable OrderStatusChangingNotification
        // (published outside any scope), a full invoice cancellation and a second order cancellation commit first.
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        InvoiceService? racingInvoiceService = null;
        var competitorsCommitted = false;
        bool? scopeHeldWhenCompetitorsRan = null;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderStatusChangingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (OrderStatusChangingNotification _, CancellationToken ct) =>
            {
                if (!competitorsCommitted)
                {
                    competitorsCommitted = true;
                    scopeHeldWhenCompetitorsRan = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                    (await racingInvoiceService!.CancelInvoiceAsync(new CancelInvoiceParameters
                    {
                        InvoiceId = invoice.Id,
                        Reason = "Competing invoice cancel"
                    }, ct)).Success.ShouldBeTrue();
                    await racingInvoiceService.CancelOrderAsync(order.Id, "Competing order cancel", ct);
                }

                return false;
            });
        racingInvoiceService = CreateInvoiceServiceWithOverrides(notificationPublisher: publisherMock.Object);

        await racingInvoiceService.CancelOrderAsync(order.Id, "Racing order cancel");

        competitorsCommitted.ShouldBeTrue("The competing cancellations never ran, so the race window was not exercised.");
        scopeHeldWhenCompetitorsRan.ShouldBe(false, "The competing cancellations must commit independently, not nest into the racing scope.");

        _fixture.DbContext.ChangeTracker.Clear();
        var pwAfter = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        // Stock must be restored to 10 (NEVER 12 or 14)
        pwAfter.Stock.ShouldBe(10);
        pwAfter.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task XB_04_CancelInvoiceAsync_PartialExplodedBundlePreparingShipment_RestoresComponentStockAndUnallocatedReservations()
    {
        _fixture.ResetDatabase();

        var invoiceService = _fixture.GetService<IInvoiceService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);

        var compARoot = builder.CreateProductRoot("Comp A", taxGroup);
        var compA = builder.CreateProduct("Comp A Variant", compARoot, price: 10m);
        builder.AddWarehouseToProductRoot(compARoot, warehouse);
        builder.CreateProductWarehouse(compA, warehouse, stock: 10, reservedStock: 0, trackStock: true);

        var compBRoot = builder.CreateProductRoot("Comp B", taxGroup);
        var compB = builder.CreateProduct("Comp B Variant", compBRoot, price: 15m);
        builder.AddWarehouseToProductRoot(compBRoot, warehouse);
        builder.CreateProductWarehouse(compB, warehouse, stock: 10, reservedStock: 0, trackStock: true);

        var bundleRoot = builder.CreateProductRoot("Starter Kit", taxGroup);
        var bundle = builder.CreateProduct("Starter Kit Bundle", bundleRoot, price: 40m);
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        builder.CreateProductWarehouse(bundle, warehouse, stock: 0, reservedStock: 0, trackStock: false);

        _fixture.DbContext.ProductBundleComponents.AddRange(
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compA.Id, Quantity = 1, IsOptional = false },
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compB.Id, Quantity = 2, IsOptional = false });

        var invoice = builder.CreateInvoice(total: 40m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        var bundleLine = builder.CreateLineItem(order, bundle, quantity: 1, amount: 40m);
        await builder.SaveChangesAsync();

        // Reserve bundle (reserves 1x CompA and 2x CompB) + 3 extra reserved on CompA by another order
        (await inventoryService.ReserveStockAsync(bundle.Id, warehouse.Id, 1)).ResultObject.ShouldBeTrue();
        (await inventoryService.ReserveStockAsync(compA.Id, warehouse.Id, 3)).ResultObject.ShouldBeTrue();

        // Simulate 3PL Preparing shipment that allocated ONLY 1x CompA (partial exploded bundle -> empty shipment.LineItems,
        // tracked via shipment.ExtendedData["Fulfilment:ExplodedBundleComponents"])
        (await inventoryService.AllocateStockAsync(compA.Id, warehouse.Id, 1)).ResultObject.ShouldBeTrue();

        var preparingShipment = new Shipment
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            WarehouseId = warehouse.Id,
            Status = ShipmentStatus.Preparing,
            LineItems = [],
            ExtendedData = new Dictionary<string, object>
            {
                ["Fulfilment:ExplodedBundleComponents"] = JsonSerializer.Serialize(
                    new Dictionary<Guid, Dictionary<Guid, int>>
                    {
                        [bundleLine.Id] = new Dictionary<Guid, int> { [compA.Id] = 1 }
                    })
            },
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Shipments.Add(preparingShipment);
        await _fixture.DbContext.SaveChangesAsync();

        // Verify pre-cancel stock: CompA (Stock=9, Reserved=3), CompB (Stock=10, Reserved=2)
        _fixture.DbContext.ChangeTracker.Clear();
        var compABefore = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == compA.Id && x.WarehouseId == warehouse.Id);
        var compBBefore = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == compB.Id && x.WarehouseId == warehouse.Id);
        compABefore.Stock.ShouldBe(9);
        compABefore.ReservedStock.ShouldBe(3);
        compBBefore.Stock.ShouldBe(10);
        compBBefore.ReservedStock.ShouldBe(2);

        // Act: Cancel invoice
        var cancelResult = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Cancel exploded bundle order"
        });
        cancelResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var compAAfter = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == compA.Id && x.WarehouseId == warehouse.Id);
        var compBAfter = await _fixture.DbContext.ProductWarehouses.SingleAsync(x => x.ProductId == compB.Id && x.WarehouseId == warehouse.Id);
        var reloadedShipment = await _fixture.DbContext.Shipments.SingleAsync(x => x.Id == preparingShipment.Id);

        reloadedShipment.Status.ShouldBe(ShipmentStatus.Cancelled);
        // CompA allocated unit restored (9 -> 10) AND other order's 3 reserved units untouched (still 3, NOT 2!)
        compAAfter.Stock.ShouldBe(10);
        compAAfter.ReservedStock.ShouldBe(3);
        // CompB unallocated reservation released (2 -> 0) and Stock untouched (10)
        compBAfter.Stock.ShouldBe(10);
        compBAfter.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task XB_04_CancelableOrderAndInvoiceNotifications_RunOutsideWriteEFCoreScope()
    {
        _fixture.ResetDatabase();

        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoiceWithOrders(orderCount: 1);
        var order = invoice.Orders!.First();
        order.Status = OrderStatus.Pending;
        await builder.SaveChangesAsync();

        // A scope opened inside a handler would NEST into any scope the service still held (same DbContext and
        // transaction) and its write would succeed either way, so probe the ambient scope of the publishing flow.
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        bool? scopeHeldDuringOrderNotification = null;
        bool? scopeHeldDuringInvoiceNotification = null;

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderStatusChangingNotification>(), It.IsAny<CancellationToken>()))
            .Returns((OrderStatusChangingNotification n, CancellationToken _) =>
            {
                scopeHeldDuringOrderNotification = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                n.CancelOperation("Blocked by order handler");
                return Task.FromResult(true);
            });

        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<InvoiceCancellingNotification>(), It.IsAny<CancellationToken>()))
            .Returns((InvoiceCancellingNotification n, CancellationToken _) =>
            {
                scopeHeldDuringInvoiceNotification = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                n.CancelOperation("Blocked by invoice handler");
                return Task.FromResult(true);
            });

        var invoiceService = CreateInvoiceServiceWithOverrides(notificationPublisher: publisherMock.Object);

        var orderCancelResult = await invoiceService.CancelOrderAsync(order.Id, "Should be blocked");
        orderCancelResult.Success.ShouldBeFalse();
        scopeHeldDuringOrderNotification.ShouldBe(false, "OrderStatusChangingNotification was published inside an open EFCoreScope.");

        var invoiceCancelResult = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Should be blocked"
        });
        invoiceCancelResult.Success.ShouldBeFalse();
        scopeHeldDuringInvoiceNotification.ShouldBe(false, "InvoiceCancellingNotification was published inside an open EFCoreScope.");

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedInvoice = await _fixture.DbContext.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        reloadedInvoice.IsCancelled.ShouldBeFalse();
        reloadedInvoice.Orders!.Single().Status.ShouldBe(OrderStatus.Pending);
    }

    [Fact]
    public async Task S07_17_CancelInvoiceAsync_WithShippedAndPendingOrders_PreservesIsCancelledFalse()
    {
        _fixture.ResetDatabase();

        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoiceWithOrders(orderCount: 2);
        var orders = invoice.Orders!.ToList();
        orders[0].Status = OrderStatus.Shipped;
        orders[0].ShippedDate = DateTime.UtcNow;
        orders[1].Status = OrderStatus.Pending;
        await builder.SaveChangesAsync();

        var result = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Stop unshipped second order"
        });

        result.Messages.ShouldBeEmpty();
        result.ResultObject.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _fixture.DbContext.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        reloaded.IsCancelled.ShouldBeFalse();
        reloaded.DateCancelled.ShouldBeNull();
        reloaded.Orders!.Single(o => o.Id == orders[0].Id).Status.ShouldBe(OrderStatus.Shipped);
        reloaded.Orders!.Single(o => o.Id == orders[1].Id).Status.ShouldBe(OrderStatus.Cancelled);

        // Calling CancelInvoiceAsync again when ONLY Shipped/Cancelled orders remain must reject and keep IsCancelled == false
        var secondResult = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Try to force-cancel shipped invoice"
        });
        secondResult.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedAfterSecond = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloadedAfterSecond.IsCancelled.ShouldBeFalse();
    }

    private InvoiceEditService CreateInvoiceEditServiceWithInventory(IInventoryService inventoryService)
    {
        return new InvoiceEditService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingProviderManager>(),
            inventoryService,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<ITaxService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceEditService>.Instance,
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            discountService: _fixture.GetService<IDiscountService>(),
            taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            productService: _fixture.GetService<IProductService>(),
            paymentService: _fixture.GetService<IPaymentService>(),
            notificationPublisher: _fixture.GetService<IMerchelloNotificationPublisher>(),
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>(),
            warehouseService: _fixture.GetService<IWarehouseService>(),
            priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
            storeContext: _fixture.GetService<IStoreContext>());
    }

    private InvoiceService CreateInvoiceServiceWithOverrides(
        ITaxOrchestrationService? taxOrchestrationService = null,
        IMerchelloNotificationPublisher? notificationPublisher = null)
    {
        return new InvoiceService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOrderStatusHandler>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceService>.Instance,
            taxOrchestrationService: taxOrchestrationService ?? _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            taxService: _fixture.GetService<ITaxService>());
    }
}
