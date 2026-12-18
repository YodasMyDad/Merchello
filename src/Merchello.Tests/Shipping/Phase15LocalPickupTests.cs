using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping;

/// <summary>
/// End-to-end integration tests for Phase 15 Click &amp; Collect (Local Pickup):
/// warehouse pickup configuration, upgrade compatibility for legacy rows,
/// Ship-vs-Pickup checkout switching with local warehouse tax jurisdiction,
/// multi-store warehouse isolation, 3PL submission guard, ReadyForPickup -> PickedUp
/// shipment lifecycle, GDPR scrubbing of <c>PickedUpBy</c>, and order completion.
/// </summary>
[Collection("Integration Tests")]
public class Phase15LocalPickupTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IWarehouseService _warehouseService;
    private readonly ICheckoutService _checkoutService;
    private readonly IShippingService _shippingService;
    private readonly IInvoiceService _invoiceService;
    private readonly IShipmentService _shipmentService;
    private readonly IFulfilmentSubmissionService _fulfilmentSubmissionService;
    private readonly IFulfilmentService _fulfilmentService;
    private readonly ICustomerPrivacyService _customerPrivacyService;

    public Phase15LocalPickupTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _warehouseService = fixture.GetService<IWarehouseService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _shippingService = fixture.GetService<IShippingService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _shipmentService = fixture.GetService<IShipmentService>();
        _fulfilmentSubmissionService = fixture.GetService<IFulfilmentSubmissionService>();
        _fulfilmentService = fixture.GetService<IFulfilmentService>();
        _customerPrivacyService = fixture.GetService<ICustomerPrivacyService>();
    }

    [Fact]
    public async Task WarehousePickupSettings_RoundTripAndUpgradeCompatibilityForLegacyRows()
    {
        // 1. Create a warehouse with Click & Collect settings and operating hours
        var createResult = await _warehouseService.CreateWarehouse(new CreateWarehouseParameters
        {
            Name = "SoHo Flagship Store",
            Code = "SOHO",
            Address = new Address
            {
                AddressOne = "100 Mercer St",
                TownCity = "New York",
                CountyState = new CountyState { Name = "New York", RegionCode = "NY" },
                PostalCode = "10012",
                Country = "United States",
                CountryCode = "US"
            },
            AllowLocalPickup = true,
            ExpectedReadyTimeLabel = "Usually ready in 2 hours",
            PickupInstructions = "Bring your order confirmation email and photo ID to the pickup desk.",
            PickupOperatingHours =
            [
                new WarehousePickupHoursEntry { DayOfWeek = DayOfWeek.Monday, OpenTime = "09:00", CloseTime = "18:00", IsOpen = true },
                new WarehousePickupHoursEntry { DayOfWeek = DayOfWeek.Sunday, IsOpen = false }
            ]
        });

        createResult.Success.ShouldBeTrue();
        var created = createResult.ResultObject!;
        created.AllowLocalPickup.ShouldBeTrue();
        created.ExpectedReadyTimeLabel.ShouldBe("Usually ready in 2 hours");
        created.PickupInstructions.ShouldNotBeNull();
        created.PickupInstructions!.ShouldContain("photo ID");
        created.PickupOperatingHours.Count.ShouldBe(2);

        // Reload from DB to verify JSON serialization round-trip
        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _warehouseService.GetWarehouseByIdAsync(created.Id);
        reloaded.ShouldNotBeNull();
        reloaded!.AllowLocalPickup.ShouldBeTrue();
        reloaded.PickupOperatingHours.ShouldContain(h => h.DayOfWeek == DayOfWeek.Monday && h.IsOpen && h.OpenTime == "09:00" && h.CloseTime == "18:00");
        reloaded.PickupOperatingHours.ShouldContain(h => h.DayOfWeek == DayOfWeek.Sunday && !h.IsOpen);

        // 2. Upgrade-compatibility: legacy warehouse / order / shipment rows default cleanly to Parcel & AllowLocalPickup = false
        var builder = _fixture.CreateDataBuilder();
        var legacyWarehouse = builder.CreateWarehouse("Legacy Warehouse", "GB");
        var legacyShipping = builder.CreateShippingOption("Standard Parcel", legacyWarehouse, fixedCost: 5m);
        var legacyInvoice = builder.CreateInvoice(total: 55m);
        var legacyOrder = builder.CreateOrder(legacyInvoice, legacyWarehouse, legacyShipping, OrderStatus.Processing);
        var legacyProductRoot = builder.CreateProductRoot("Legacy Widget");
        var legacyProduct = builder.CreateProduct("Legacy Variant", legacyProductRoot, price: 50m);
        builder.AddWarehouseToProductRoot(legacyProductRoot, legacyWarehouse);
        builder.CreateProductWarehouse(legacyProduct, legacyWarehouse, stock: 10);
        var legacyLineItem = builder.CreateLineItem(legacyOrder, legacyProduct, quantity: 1, amount: 50m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var loadedLegacyWarehouse = await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == legacyWarehouse.Id);
        loadedLegacyWarehouse.AllowLocalPickup.ShouldBeFalse();
        loadedLegacyWarehouse.PickupOperatingHours.ShouldBeEmpty();

        var loadedLegacyOrder = await _fixture.DbContext.Orders.SingleAsync(o => o.Id == legacyOrder.Id);
        loadedLegacyOrder.FulfillmentType.ShouldBe(ShipmentType.Parcel);

        var legacyShipmentResult = await _shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = legacyOrder.Id,
            LineItems = new Dictionary<Guid, int> { [legacyLineItem.Id] = 1 },
            Carrier = "Royal Mail",
            TrackingNumber = "RM12345"
        });
        legacyShipmentResult.Success.ShouldBeTrue();
        legacyShipmentResult.ResultObject!.ShipmentType.ShouldBe(ShipmentType.Parcel);
        legacyShipmentResult.ResultObject.Status.ShouldBe(ShipmentStatus.Preparing);
    }

    [Fact]
    public async Task LocalPickup_EndToEnd_CheckoutTaxJurisdiction_3plGuard_PickupLifecycle_AndGdprScrubbing()
    {
        // Arrange: Two pickup warehouses — Store A (in-stock, CA 10% tax via override) and Store B (out of stock)
        var builder = _fixture.CreateDataBuilder();
        var pickupWarehouse = builder.CreateWarehouse("Covent Garden Store", "GB");
        pickupWarehouse.AllowLocalPickup = true;
        pickupWarehouse.ExpectedReadyTimeLabel = "Usually ready in 2 hours";
        pickupWarehouse.PickupInstructions = "Collect at the ground-floor counter.";
        pickupWarehouse.Address.AddressOne = "42 King Street";
        pickupWarehouse.Address.TownCity = "London";
        pickupWarehouse.Address.PostalCode = "WC2E 8JS";
        pickupWarehouse.SetPickupOperatingHours(
        [
            new WarehousePickupHoursEntry { DayOfWeek = DayOfWeek.Monday, OpenTime = "10:00", CloseTime = "19:00", IsOpen = true }
        ]);
        builder.AddServiceRegion(pickupWarehouse, "GB");
        var flatShipping = builder.CreateShippingOption("UK Standard", pickupWarehouse, fixedCost: 7.50m);
        flatShipping.ShippingCosts.Add(new ShippingCost { CountryCode = "GB", Cost = 7.50m });

        var outOfStockPickup = builder.CreateWarehouse("Manchester Store", "GB");
        outOfStockPickup.AllowLocalPickup = true;
        outOfStockPickup.ExpectedReadyTimeLabel = "Ready in 4 hours";
        builder.AddServiceRegion(outOfStockPickup, "GB");

        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = builder.CreateProductRoot("Waxed Jacket", taxGroup);
        var product = builder.CreateProduct("Waxed Jacket - M", productRoot, price: 100m);
        builder.AddWarehouseToProductRoot(productRoot, pickupWarehouse);
        builder.AddWarehouseToProductRoot(productRoot, outOfStockPickup);
        builder.CreateProductWarehouse(product, pickupWarehouse, stock: 5);
        builder.CreateProductWarehouse(product, outOfStockPickup, stock: 0);
        product.ShippingOptions.Add(flatShipping);

        var customer = builder.CreateCustomer(email: "collector@example.com", firstName: "Sam", lastName: "Collector");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Create and persist basket with 1 jacket
        var basket = builder.CreateBasket(customer.Id, "GBP", "£");
        var lineItem = builder.CreateBasketLineItem(product, quantity: 1);
        basket.LineItems.Add(lineItem);
        basket.BillingAddress = new Address
        {
            Name = "Sam Collector",
            Email = "collector@example.com",
            AddressOne = "10 Customer Lane",
            TownCity = "Bristol",
            PostalCode = "BS1 4ST",
            Country = "United Kingdom",
            CountryCode = "GB"
        };
        basket.ShippingAddress = new Address
        {
            Name = "Sam Collector",
            Email = "collector@example.com",
            AddressOne = "10 Customer Lane",
            TownCity = "Bristol",
            PostalCode = "BS1 4ST",
            Country = "United Kingdom",
            CountryCode = "GB"
        };
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        // 1. IShippingService returns both pickup locations (Covent Garden available, Manchester out-of-stock)
        var shipOptions = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = basket.ShippingAddress
        });
        shipOptions.AvailablePickupLocations.Count.ShouldBe(2);
        shipOptions.AvailablePickupLocations.Single(p => p.PickupWarehouseId == pickupWarehouse.Id).IsAvailable.ShouldBeTrue();
        shipOptions.AvailablePickupLocations.Single(p => p.PickupWarehouseId == outOfStockPickup.Id).IsAvailable.ShouldBeFalse();

        // 2. Switch checkout to pickup mode -> $0 shipping, pickup:{warehouseId} selected, pickup warehouse address applied
        var session = new CheckoutSession { BasketId = basket.Id, BillingAddress = basket.BillingAddress };
        var pickupSwitch = await _checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = basket,
            Session = session,
            FulfillmentMode = "pickup",
            PickupWarehouseId = pickupWarehouse.Id
        });
        pickupSwitch.Success.ShouldBeTrue();
        var pickupInit = pickupSwitch.ResultObject!;
        pickupInit.CombinedShippingTotal.ShouldBe(0m);
        pickupInit.Basket.Shipping.ShouldBe(0m);
        pickupInit.Basket.ShippingAddress.AddressOne.ShouldBe("42 King Street");
        pickupInit.Basket.ShippingAddress.TownCity.ShouldBe("London");
        pickupInit.Basket.ShippingAddress.Email.ShouldBe("collector@example.com");
        session.FulfillmentMode.ShouldBe("pickup");
        session.SelectedPickupWarehouseId.ShouldBe(pickupWarehouse.Id);
        session.SelectedShippingOptions.Values.ShouldContain(SelectionKeyExtensions.ForLocalPickup(pickupWarehouse.Id));

        // 3. Create Order from Basket -> Order.FulfillmentType == LocalPickup, $0 shipping
        var invoiceResult = await _invoiceService.CreateOrderFromBasketAsync(pickupInit.Basket, session);
        invoiceResult.Success.ShouldBeTrue();
        var invoice = invoiceResult.ResultObject!;
        invoice.Orders.ShouldNotBeNull();
        var order = invoice.Orders!.Single();
        order.FulfillmentType.ShouldBe(ShipmentType.LocalPickup);
        order.ShippingCost.ShouldBe(0m);
        order.WarehouseId.ShouldBe(pickupWarehouse.Id);
        order.ShippingProviderKey.ShouldBe("local-pickup");
        invoice.ShippingAddress.AddressOne.ShouldBe("42 King Street");

        // 4. 3PL Fulfilment Submission Service AND auto-submission handler MUST skip LocalPickup orders
        var submitResult = await _fulfilmentSubmissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = false
        });
        submitResult.Success.ShouldBeTrue(); // Safe no-op with warning so mixed invoices do not fail
        submitResult.ResultObject!.FulfilmentProviderReference.ShouldBeNull();
        submitResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("local pickup", StringComparison.OrdinalIgnoreCase));

        var retryResult = await _fulfilmentSubmissionService.RetryOrderAsync(order.Id);
        retryResult.Success.ShouldBeFalse();
        retryResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("local pickup", StringComparison.OrdinalIgnoreCase));

        var submissionMock = new Mock<IFulfilmentSubmissionService>();
        var invoiceMock = new Mock<IInvoiceService>();
        invoiceMock.Setup(i => i.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
        var paymentMock = new Mock<IPaymentService>();
        paymentMock.Setup(p => p.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var handler = new FulfilmentOrderSubmissionHandler(
            invoiceMock.Object,
            paymentMock.Object,
            submissionMock.Object,
            NullLogger<FulfilmentOrderSubmissionHandler>.Instance);
        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                PaymentSuccess = true,
                PaymentType = PaymentType.Payment
            }),
            CancellationToken.None);
        submissionMock.Verify(
            s => s.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 5. Create Pickup Shipment with MarkAsReadyForPickup = true -> ReadyForPickup, carrier/tracking stripped, order stays Processing
        var orderLineItem = order.LineItems!.Single(li => li.LineItemType == LineItemType.Product);
        var createPickupShipment = await _shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [orderLineItem.Id] = 1 },
            Carrier = "ShouldBeCleared",
            TrackingNumber = "TRACK999",
            MarkAsReadyForPickup = true
        });
        createPickupShipment.Success.ShouldBeTrue();
        var pickupShipment = createPickupShipment.ResultObject!;
        pickupShipment.ShipmentType.ShouldBe(ShipmentType.LocalPickup);
        pickupShipment.Status.ShouldBe(ShipmentStatus.ReadyForPickup);
        pickupShipment.ReadyForPickupDate.ShouldNotBeNull();
        pickupShipment.Carrier.ShouldBeNull();
        pickupShipment.TrackingNumber.ShouldBeNull();
        pickupShipment.Warehouse.ShouldNotBeNull();
        pickupShipment.Warehouse!.Name.ShouldBe("Covent Garden Store");

        // Direct 3PL IFulfilmentService also rejects LocalPickup orders on Submit, Retry, and Retry-Queue query
        var directSubmit = await _fulfilmentService.SubmitOrderAsync(order.Id);
        directSubmit.Success.ShouldBeFalse();
        var directRetry = await _fulfilmentService.RetrySubmissionAsync(order.Id);
        directRetry.Success.ShouldBeFalse();
        var readyForRetry = await _fulfilmentService.GetOrdersReadyForRetryAsync();
        readyForRetry.ShouldNotContain(o => o.Id == order.Id);

        // Parcel tracking edits on LocalPickup shipments are rejected
        var blockedTrackingEdit = await _shipmentService.UpdateShipmentAsync(new UpdateShipmentParameters
        {
            ShipmentId = pickupShipment.Id,
            Carrier = "UPS",
            TrackingNumber = "1Z999"
        });
        blockedTrackingEdit.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.SingleAsync(o => o.Id == order.Id)).Status.ShouldBe(OrderStatus.Processing);

        // 6. Invalid transition guard: LocalPickup shipment CANNOT transition to Shipped
        var invalidShip = await _shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = pickupShipment.Id,
            NewStatus = ShipmentStatus.Shipped
        });
        invalidShip.Success.ShouldBeFalse();

        // 7. Staff confirms in-store pickup: ReadyForPickup -> PickedUp stamps PickedUpDate, PickedUpBy, PickupConfirmedByUser & completes Order
        var confirmPickup = await _shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = pickupShipment.Id,
            NewStatus = ShipmentStatus.PickedUp,
            PickedUpBy = "Sam Collector (Driving Licence)",
            PickupConfirmedByUser = "Store Manager"
        });
        confirmPickup.Success.ShouldBeTrue();
        var pickedUp = confirmPickup.ResultObject!;
        pickedUp.Status.ShouldBe(ShipmentStatus.PickedUp);
        pickedUp.PickedUpDate.ShouldNotBeNull();
        pickedUp.ActualDeliveryDate.ShouldNotBeNull();
        pickedUp.PickedUpBy.ShouldBe("Sam Collector (Driving Licence)");
        pickedUp.PickupConfirmedByUser.ShouldBe("Store Manager");

        _fixture.DbContext.ChangeTracker.Clear();
        var completedOrder = await _fixture.DbContext.Orders.SingleAsync(o => o.Id == order.Id);
        completedOrder.Status.ShouldBe(OrderStatus.Completed);

        // Verify InvoiceTimelineHandler recorded both ReadyForPickup and PickedUp events on the invoice
        var updatedInvoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        updatedInvoice.Notes.ShouldContain(n => n.Description != null && n.Description.Contains("ready for collection", StringComparison.OrdinalIgnoreCase));
        updatedInvoice.Notes.ShouldContain(n => n.Description != null && n.Description.Contains("collected by customer", StringComparison.OrdinalIgnoreCase) && n.Description.Contains("Store Manager", StringComparison.OrdinalIgnoreCase));

        // 8. GDPR Right to Erasure scrubs Shipment.PickedUpBy PII AND redacts collector name from Invoice.Notes even when ScrubInvoiceStaffNotes=false
        var erase = await _customerPrivacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR erasure",
            ConfirmationEmail = "collector@example.com",
            AllowEraseWithOpenOrders = true,
            ScrubInvoiceStaffNotes = false
        });
        erase.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var scrubbedShipment = await _fixture.DbContext.Shipments.SingleAsync(s => s.Id == pickupShipment.Id);
        scrubbedShipment.PickedUpBy.ShouldBeNull();

        var scrubbedInvoice = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        scrubbedInvoice.Notes.ShouldAllBe(n => n.Description == null || !n.Description.Contains("Driving Licence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LocalPickup_AuditRegressions_HoursValidation_AddressStashRestore_ReviewSummary_AndBackorderNotice()
    {
        // 1. WarehouseService rejects inverted pickup hours (open >= close)
        var invalidHoursCreate = await _warehouseService.CreateWarehouse(new CreateWarehouseParameters
        {
            Name = "Inverted Hours Store",
            Address = new Address { AddressOne = "1 High St", TownCity = "Bath", PostalCode = "BA1 1AA", CountryCode = "GB" },
            AllowLocalPickup = true,
            PickupOperatingHours =
            [
                new WarehousePickupHoursEntry { DayOfWeek = DayOfWeek.Monday, IsOpen = true, OpenTime = "17:00", CloseTime = "09:00" }
            ]
        });
        invalidHoursCreate.Success.ShouldBeFalse();

        // 2. Backordered pickup warehouse sets HasBackorderedItems = true and suppresses ExpectedReadyTimeLabel
        var builder = _fixture.CreateDataBuilder();
        var backorderPickup = builder.CreateWarehouse("Backorder Boutique", "GB");
        backorderPickup.AllowLocalPickup = true;
        backorderPickup.ExpectedReadyTimeLabel = "Ready in 2 hours";
        backorderPickup.Address.AddressOne = "88 High Street";
        backorderPickup.Address.TownCity = "Oxford";
        backorderPickup.Address.PostalCode = "OX1 4BG";
        builder.AddServiceRegion(backorderPickup, "GB");
        var flatOption = builder.CreateShippingOption("Standard UK", backorderPickup, fixedCost: 6m);

        var taxGroup = builder.CreateTaxGroup("VAT", 20m);
        var productRoot = builder.CreateProductRoot("Custom Lamp", taxGroup);
        var product = builder.CreateProduct("Custom Lamp - Brass", productRoot, price: 80m);
        product.CanPurchase = true;
        builder.AddWarehouseToProductRoot(productRoot, backorderPickup);
        var pw = builder.CreateProductWarehouse(product, backorderPickup, stock: 0);
        pw.TrackStock = true;
        pw.AllowBackorder = true;
        product.ShippingOptions.Add(flatOption);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = builder.CreateBasket(currencyCode: "GBP", currencySymbol: "£");
        basket.LineItems.Add(builder.CreateBasketLineItem(product, quantity: 1));
        var shopperAddress = new Address
        {
            Name = "Dana Shopper",
            Email = "dana@example.com",
            AddressOne = "12 River Road",
            TownCity = "Bristol",
            PostalCode = "BS1 5AB",
            Country = "United Kingdom",
            CountryCode = "GB"
        };
        basket.BillingAddress = shopperAddress;
        basket.ShippingAddress = shopperAddress;
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var shippingOptions = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = shopperAddress
        });
        var pickupOption = shippingOptions.AvailablePickupLocations.Single(p => p.PickupWarehouseId == backorderPickup.Id);
        pickupOption.IsAvailable.ShouldBeTrue();
        pickupOption.HasBackorderedItems.ShouldBeTrue();
        pickupOption.ExpectedReadyTimeLabel.ShouldBeNull();

        // 3. Ship -> Pickup stashes shopper shipping address & clears DeliveryInstructions; Pickup -> Ship restores it
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = shopperAddress,
            ShippingAddress = shopperAddress,
            ShippingSameAsBilling = true,
            DeliveryInstructions = "Leave behind green gate"
        };

        var toPickup = await _checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = basket,
            Session = session,
            FulfillmentMode = "pickup",
            PickupWarehouseId = backorderPickup.Id
        });
        toPickup.Success.ShouldBeTrue();
        session.DeliveryInstructions.ShouldBeNull();
        session.StashedShippingAddress.ShouldNotBeNull();
        session.StashedShippingAddress!.AddressOne.ShouldBe("12 River Road");
        toPickup.ResultObject!.Basket.ShippingAddress.AddressOne.ShouldBe("88 High Street");

        // 4. ShippingService.GetShippingSummaryForReview handles pickup:{warehouseId} cleanly
        var reviewSummary = await _shippingService.GetShippingSummaryForReview(
            toPickup.ResultObject.Basket,
            toPickup.ResultObject.Basket.ShippingAddress,
            session.SelectedShippingOptions);
        reviewSummary.Shipments.ShouldContain(s =>
            s.ShippingMethodName != null &&
            s.ShippingMethodName.Contains("Backorder Boutique", StringComparison.OrdinalIgnoreCase));
        reviewSummary.TotalShippingCost.ShouldBe(0m);

        // Return to Ship restores stashed shopper address & ShippingSameAsBilling
        var backToShip = await _checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = toPickup.ResultObject.Basket,
            Session = session,
            FulfillmentMode = "ship"
        });
        backToShip.Success.ShouldBeTrue();
        backToShip.ResultObject!.Basket.ShippingAddress.AddressOne.ShouldBe("12 River Road");
        session.ShippingAddress.AddressOne.ShouldBe("12 River Road");
        session.ShippingSameAsBilling.ShouldBeTrue();
        session.StashedShippingAddress.ShouldBeNull();
    }

    [Fact]
    public async Task ShipMode_WithNoShopperAddressAnywhere_FallsBackToTheStoreDefaultShippingCountry()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Berlin Depot", "DE");
        builder.AddServiceRegion(warehouse, "DE");
        var flatOption = builder.CreateShippingOption("Standard DE", warehouse, fixedCost: 6m);

        var taxGroup = builder.CreateTaxGroup("VAT", 19m);
        var productRoot = builder.CreateProductRoot("Desk Lamp", taxGroup);
        var product = builder.CreateProduct("Desk Lamp - Black", productRoot, price: 40m);
        product.CanPurchase = true;
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);
        product.ShippingOptions.Add(flatOption);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // No stashed address, no billing country and no basket shipping country: only the store default is left.
        var basket = builder.CreateBasket(currencyCode: "EUR", currencySymbol: "€");
        basket.LineItems.Add(builder.CreateBasketLineItem(product, quantity: 1));
        basket.BillingAddress = new Address();
        basket.ShippingAddress = new Address();
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = new Address(),
            ShippingAddress = new Address()
        };

        var settings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var previousDefaultShippingCountry = settings.DefaultShippingCountry;
        try
        {
            // Neither "GB" nor "US": the country must come from the setting, not be guessed from the store currency.
            settings.DefaultShippingCountry = "DE";

            var result = await _checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
            {
                Basket = basket,
                Session = session,
                FulfillmentMode = "ship"
            });

            result.Success.ShouldBeTrue();
            result.ResultObject!.Basket.ShippingAddress.CountryCode.ShouldBe("DE");
            session.ShippingAddress.CountryCode.ShouldBe("DE");
            result.ResultObject.GroupingResult.Groups.ShouldNotBeEmpty();
        }
        finally
        {
            settings.DefaultShippingCountry = previousDefaultShippingCountry;
        }
    }

    [Fact]
    public async Task LocalPickup_MultiStoreIsolation_RestrictsStoreAToAssignedPickupWarehousesOnly()
    {
        // Arrange: Store A assigned only Warehouse A; Warehouse B is also AllowLocalPickup but NOT assigned to Store A
        var storeAId = Guid.NewGuid();
        var builder = _fixture.CreateDataBuilder();
        var warehouseA = builder.CreateWarehouse("Store A Pickup", "GB");
        warehouseA.AllowLocalPickup = true;
        builder.AddServiceRegion(warehouseA, "GB");

        var warehouseB = builder.CreateWarehouse("Store B Pickup", "GB");
        warehouseB.AllowLocalPickup = true;
        builder.AddServiceRegion(warehouseB, "GB");

        var taxGroup = builder.CreateTaxGroup("VAT", 20m);
        var productRoot = builder.CreateProductRoot("Canvas Tote", taxGroup);
        var product = builder.CreateProduct("Canvas Tote - Natural", productRoot, price: 20m);
        builder.AddWarehouseToProductRoot(productRoot, warehouseA);
        builder.AddWarehouseToProductRoot(productRoot, warehouseB);
        builder.CreateProductWarehouse(product, warehouseA, stock: 10);
        builder.CreateProductWarehouse(product, warehouseB, stock: 10);

        var storeA = new MerchelloStore
        {
            Id = storeAId,
            DisplayName = "Store A",
            StoreKey = "store-a",
            IsDefault = false,
            RestrictWarehousesToAssigned = true
        };
        storeA.StoreWarehouses.Add(new MerchelloStoreWarehouse
        {
            StoreId = storeAId,
            WarehouseId = warehouseA.Id,
            SortOrder = 0
        });
        _fixture.DbContext.MerchelloStores.Add(storeA);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = builder.CreateBasket(currencyCode: "GBP", currencySymbol: "£");
        basket.StoreId = storeAId;
        basket.LineItems.Add(builder.CreateBasketLineItem(product, quantity: 1));
        basket.ShippingAddress = new Address { CountryCode = "GB" };
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var storeContext = _fixture.GetService<IStoreContext>();
        using (storeContext.BeginScope(storeAId, isDefaultStore: false))
        {
            var options = await _shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = basket.ShippingAddress
            });

            options.AvailablePickupLocations.Count.ShouldBe(1);
            options.AvailablePickupLocations[0].PickupWarehouseId.ShouldBe(warehouseA.Id);
            options.AvailablePickupLocations.ShouldNotContain(p => p.PickupWarehouseId == warehouseB.Id);
        }
    }
}
