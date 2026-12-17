using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

[Collection("Integration Tests")]
public class Phase10OrderOpsAndCheckoutTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IOrderOpsService _orderOpsService;
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceEditService _invoiceEditService;
    private readonly IDraftOrderService _draftOrderService;
    private readonly ICustomOrderStatusService _customOrderStatusService;
    private readonly IOrderConfirmationService _orderConfirmationService;
    private readonly IGiftCardService _giftCardService;
    private readonly ICustomerPrivacyService _customerPrivacyService;
    private readonly IOrderDocumentRenderer _orderDocumentRenderer;

    public Phase10OrderOpsAndCheckoutTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _orderOpsService = fixture.GetService<IOrderOpsService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _invoiceEditService = fixture.GetService<IInvoiceEditService>();
        _draftOrderService = fixture.GetService<IDraftOrderService>();
        _customOrderStatusService = fixture.GetService<ICustomOrderStatusService>();
        _orderConfirmationService = fixture.GetService<IOrderConfirmationService>();
        _giftCardService = fixture.GetService<IGiftCardService>();
        _customerPrivacyService = fixture.GetService<ICustomerPrivacyService>();
        _orderDocumentRenderer = fixture.GetService<IOrderDocumentRenderer>();
    }

    [Fact]
    public async Task TagsAndArchiving_UpdateQueryAndAutocomplete_AvoidsTagSubstringCollision()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invVip = dataBuilder.CreateInvoice(total: 100m);
        invVip.InvoiceNumber = "INV-VIP-1";
        var invVipGold = dataBuilder.CreateInvoice(total: 200m);
        invVipGold.InvoiceNumber = "INV-VIP-2";
        var invArchived = dataBuilder.CreateInvoice(total: 300m);
        invArchived.InvoiceNumber = "INV-ARC-1";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var updateVip = await _orderOpsService.UpdateInvoiceTagsAsync(new UpdateInvoiceTagsParameters
        {
            InvoiceId = invVip.Id,
            Tags = ["VIP", " vip ", "Rush"],
            AuthorName = "Admin"
        });
        updateVip.Success.ShouldBeTrue();
        updateVip.ResultObject.ShouldBe(["VIP", "Rush"]);

        var updateVipGold = await _orderOpsService.UpdateInvoiceTagsAsync(new UpdateInvoiceTagsParameters
        {
            InvoiceId = invVipGold.Id,
            Tags = ["vip-gold"],
            AuthorName = "Admin"
        });
        updateVipGold.Success.ShouldBeTrue();

        var archiveRes = await _orderOpsService.SetInvoiceArchivedAsync(new SetInvoiceArchivedParameters
        {
            InvoiceId = invArchived.Id,
            IsArchived = true,
            AuthorName = "Admin"
        });
        archiveRes.Success.ShouldBeTrue();
        archiveRes.ResultObject!.IsArchived.ShouldBeTrue();
        archiveRes.ResultObject.ArchivedAtUtc.ShouldNotBeNull();

        // Exact tag match should NOT match "vip-gold" when filtering by "vip"
        var vipOnly = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            Tag = "vip",
            ArchiveStatusFilter = InvoiceArchiveStatusFilter.All
        });
        vipOnly.Items.Select(i => i.Id).ShouldBe([invVip.Id]);

        // Default active archive filter excludes archived invoices
        var activePage = await _invoiceService.QueryInvoices(new InvoiceQueryParameters());
        activePage.Items.Select(i => i.Id).ShouldNotContain(invArchived.Id);
        activePage.Items.Count().ShouldBe(2);

        // Archived filter returns only archived invoices
        var archivedPage = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            ArchiveStatusFilter = InvoiceArchiveStatusFilter.Archived
        });
        archivedPage.Items.Select(i => i.Id).ShouldBe([invArchived.Id]);

        // Autocomplete returns distinct tags
        var tags = await _orderOpsService.GetAllInvoiceTagsAsync("vip");
        tags.ShouldContain("VIP");
        tags.ShouldContain("vip-gold");
    }

    [Fact]
    public async Task QueryInvoices_SupportsMultiFacetCockpitFiltersAndFilterOptions()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("London Hub", "GB");
        var warehouseB = dataBuilder.CreateWarehouse("Berlin Hub", "DE");
        var shipA = dataBuilder.CreateShippingOption("Standard A", warehouseA, fixedCost: 5m);
        var shipB = dataBuilder.CreateShippingOption("Standard B", warehouseB, fixedCost: 7m);

        var customStatusRes = await _customOrderStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "awaiting-engraving",
            Name = "Awaiting Engraving",
            ColorHex = "#3544B1",
            MappedOrderStatus = OrderStatus.Processing,
            SortOrder = 1,
            IsActive = true
        });
        customStatusRes.Success.ShouldBeTrue();
        var customStatus = customStatusRes.ResultObject!;

        var inv1 = dataBuilder.CreateInvoice(total: 120m);
        inv1.InvoiceNumber = "INV-FLT-1";
        inv1.CurrencyCode = "EUR";
        inv1.Channel = "Wholesale";
        inv1.Source = new InvoiceSource { Type = "pos", DisplayName = "POS" };
        inv1.SetTags(["priority", "b2b"]);
        var ord1 = dataBuilder.CreateOrder(inv1, warehouseA, shipA, OrderStatus.Processing);
        ord1.CustomOrderStatusId = customStatus.Id;
        var pay1 = dataBuilder.CreatePayment(inv1, amount: 120m, currencyCode: "EUR", paymentMethod: "Stripe");
        pay1.PaymentProviderAlias = "stripe";

        var inv2 = dataBuilder.CreateInvoice(total: 80m);
        inv2.InvoiceNumber = "INV-FLT-2";
        inv2.CurrencyCode = "USD";
        inv2.Channel = "Online Store";
        inv2.Source = new InvoiceSource { Type = "web", DisplayName = "Web" };
        dataBuilder.CreateOrder(inv2, warehouseB, shipB, OrderStatus.Pending);
        var pay2 = dataBuilder.CreatePayment(inv2, amount: 80m, currencyCode: "USD", paymentMethod: "Manual");
        pay2.PaymentProviderAlias = "manual";

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var filtered = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            CustomOrderStatusId = customStatus.Id,
            WarehouseId = warehouseA.Id,
            PaymentProviderAlias = "stripe",
            CurrencyCode = "EUR",
            Channel = "Wholesale",
            SourceType = "pos",
            Tag = "priority"
        });

        filtered.Items.Count().ShouldBe(1);
        filtered.Items.Single().Id.ShouldBe(inv1.Id);

        var options = await _orderOpsService.GetOrderFilterOptionsAsync();
        options.Channels.ShouldContain("Wholesale");
        options.SourceTypes.ShouldContain("pos");
        options.Currencies.ShouldContain("EUR");
        options.Tags.ShouldContain("priority");
        options.Warehouses.ShouldContain(w => w.Id == warehouseA.Id);
        options.CustomOrderStatuses.ShouldContain(s => s.Id == customStatus.Id);
    }

    [Fact]
    public async Task BulkOrderActions_TagArchiveCustomStatusFulfillCancelAndBatchGuard_WorkCleanly()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Bulk WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Express", warehouse, fixedCost: 5m);

        var inv1 = dataBuilder.CreateInvoice(total: 50m);
        inv1.InvoiceNumber = "INV-BLK-1";
        var ord1 = dataBuilder.CreateOrder(inv1, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        dataBuilder.CreateLineItem(ord1, name: "Mug", quantity: 2, amount: 25m);

        var inv2 = dataBuilder.CreateInvoice(total: 50m);
        inv2.InvoiceNumber = "INV-BLK-2";
        var ord2 = dataBuilder.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        dataBuilder.CreateLineItem(ord2, name: "Hat", quantity: 1, amount: 50m);

        var customStatusRes = await _customOrderStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "packed-ready",
            Name = "Packed Ready",
            ColorHex = "#10B981",
            MappedOrderStatus = OrderStatus.Processing,
            SortOrder = 2,
            IsActive = true
        });
        var customStatus = customStatusRes.ResultObject!;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Bulk tag
        var tagRes = await _orderOpsService.BulkUpdateTagsAsync(new BulkOrderTagsParameters
        {
            InvoiceIds = [inv1.Id, inv2.Id],
            AddTags = ["batch-1", "urgent"],
            AuthorName = "Ops"
        });
        tagRes.Success.ShouldBeTrue();
        tagRes.ResultObject!.SucceededCount.ShouldBe(2);

        // Bulk custom status
        var statusRes = await _orderOpsService.BulkAssignCustomStatusAsync(new BulkOrderCustomStatusParameters
        {
            InvoiceIds = [inv1.Id],
            CustomOrderStatusId = customStatus.Id,
            SyncMappedOrderStatus = true,
            AuthorName = "Ops"
        });
        statusRes.Success.ShouldBeTrue();
        statusRes.ResultObject!.SucceededCount.ShouldBe(1);

        // Bulk fulfill inv1
        var fulfillRes = await _orderOpsService.BulkFulfillAsync(new BulkOrderFulfillParameters
        {
            InvoiceIds = [inv1.Id],
            MarkAsShipped = true,
            AuthorName = "Ops"
        });
        fulfillRes.Success.ShouldBeTrue();
        fulfillRes.ResultObject!.SucceededCount.ShouldBe(1);

        // Bulk cancel inv2
        var cancelRes = await _orderOpsService.BulkCancelAsync(new BulkOrderCancelParameters
        {
            InvoiceIds = [inv2.Id],
            Reason = "Customer requested cancellation",
            AuthorName = "Ops"
        });
        cancelRes.Success.ShouldBeTrue();
        cancelRes.ResultObject!.SucceededCount.ShouldBe(1);

        // Bulk archive both
        var archiveRes = await _orderOpsService.BulkSetArchivedAsync(new BulkOrderArchiveParameters
        {
            InvoiceIds = [inv1.Id, inv2.Id],
            IsArchived = true,
            AuthorName = "Ops"
        });
        archiveRes.Success.ShouldBeTrue();
        archiveRes.ResultObject!.SucceededCount.ShouldBe(2);

        // Exceeding MaxBulkBatchSize is rejected cleanly
        var oversizedIds = Enumerable.Range(0, OrderOpsService.MaxBulkBatchSize + 1)
            .Select(_ => Guid.NewGuid())
            .ToList();
        var oversizedRes = await _orderOpsService.BulkSetArchivedAsync(new BulkOrderArchiveParameters
        {
            InvoiceIds = oversizedIds,
            IsArchived = true
        });
        oversizedRes.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task DuplicateOrderToDraftAsync_PreservesCustomerAddressesAndConvertsAddonsCleanly()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("dup@example.com", "Alex", "Rivera");
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 6m);
        var invoice = dataBuilder.CreateInvoice(total: 110m, customer: customer);
        invoice.InvoiceNumber = "INV-DUP-1";
        invoice.BillingAddress = new Address
        {
            Name = "Alex Rivera",
            Email = "dup@example.com",
            AddressOne = "10 Downing St",
            TownCity = "London",
            PostalCode = "SW1A 2AA",
            CountryCode = "GB"
        };
        invoice.ShippingAddress = new Address
        {
            Name = "Alex Rivera",
            AddressOne = "22 Baker St",
            TownCity = "London",
            PostalCode = "NW1 6XE",
            CountryCode = "GB"
        };
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var jacket = dataBuilder.CreateLineItem(order, name: "Jacket", quantity: 1, amount: 100m);
        jacket.Sku = "JKT-01";
        var addon = dataBuilder.CreateLineItem(order, name: "Gift Wrap", quantity: 1, amount: 10m, lineItemType: LineItemType.Addon);
        addon.Sku = "WRAP-01";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dupResult = await _orderOpsService.DuplicateOrderToDraftAsync(new DuplicateOrderToDraftParameters
        {
            InvoiceId = invoice.Id,
            AuthorName = "Staff"
        });

        dupResult.Success.ShouldBeTrue();
        dupResult.ResultObject.ShouldNotBeNull();
        dupResult.ResultObject.LineItems.Count.ShouldBe(2);

        var draft = await _draftOrderService.GetByIdAsync(dupResult.ResultObject.Id);
        draft.ShouldNotBeNull();
        draft.CustomerId.ShouldBe(customer.Id);
        draft.BillingAddress?.AddressOne.ShouldBe("10 Downing St");
        draft.ShippingAddress?.AddressOne.ShouldBe("22 Baker St");
        draft.LineItems.Count.ShouldBe(2);
        // Add-on converted to Custom line without ProductId so draft checkout won't strip it
        draft.LineItems.ShouldContain(li => li.Name == "Gift Wrap" && li.ProductId == null);
    }

    [Fact]
    public async Task EmailDeliveryLog_AggregatesAcrossInvoiceOrderShipmentAndPaymentEntities()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Mail WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Courier", warehouse, fixedCost: 5m);
        var invoice = dataBuilder.CreateInvoice(total: 60m);
        invoice.InvoiceNumber = "INV-MAIL-1";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Shipped);
        var shipment = dataBuilder.CreateShipment(order, warehouse);
        shipment.Status = ShipmentStatus.Shipped;
        var payment = dataBuilder.CreatePayment(invoice, amount: 60m);
        await dataBuilder.SaveChangesAsync();

        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.AddRange(
                new OutboundDelivery
                {
                    Id = Guid.NewGuid(),
                    DeliveryType = OutboundDeliveryType.Email,
                    ConfigurationId = Guid.NewGuid(),
                    EntityType = "Invoice",
                    EntityId = invoice.Id,
                    Topic = "invoice.created",
                    EmailSubject = "Order Confirmation",
                    EmailRecipients = "buyer@example.com",
                    Status = OutboundDeliveryStatus.Succeeded,
                    DateCreated = DateTime.UtcNow.AddMinutes(-10),
                    DateCompleted = DateTime.UtcNow.AddMinutes(-9),
                    AttemptNumber = 1
                },
                new OutboundDelivery
                {
                    Id = Guid.NewGuid(),
                    DeliveryType = OutboundDeliveryType.Email,
                    ConfigurationId = Guid.NewGuid(),
                    EntityType = "Shipment",
                    EntityId = shipment.Id,
                    Topic = "shipment.shipped",
                    EmailSubject = "Your order shipped",
                    EmailRecipients = "buyer@example.com",
                    Status = OutboundDeliveryStatus.Failed,
                    ErrorMessage = "SMTP timeout",
                    DateCreated = DateTime.UtcNow.AddMinutes(-2),
                    AttemptNumber = 2
                },
                new OutboundDelivery
                {
                    Id = Guid.NewGuid(),
                    DeliveryType = OutboundDeliveryType.Email,
                    ConfigurationId = Guid.NewGuid(),
                    EntityType = "Payment",
                    EntityId = payment.Id,
                    Topic = "payment.created",
                    EmailSubject = "Payment Receipt",
                    EmailRecipients = "buyer@example.com",
                    Status = OutboundDeliveryStatus.Succeeded,
                    DateCreated = DateTime.UtcNow.AddMinutes(-5),
                    AttemptNumber = 1
                });
            await db.SaveChangesAsync();
        }

        var deliveries = await _orderOpsService.GetInvoiceEmailDeliveriesAsync(invoice.Id);
        deliveries.Count.ShouldBe(3);
        deliveries.ShouldContain(d => d.Topic == "invoice.created" && d.StatusLabel == "Delivered");
        deliveries.ShouldContain(d => d.Topic == "shipment.shipped" && d.StatusLabel == "Failed" && d.ErrorMessage == "SMTP timeout");
        deliveries.ShouldContain(d => d.Topic == "payment.created");
    }

    [Fact]
    public async Task PartialShipmentEditing_AllowsEditingUnfulfilledItemsBlocksShippedReductionAndReconcilesStatus()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Partial WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 10m);
        var invoice = dataBuilder.CreateInvoice(total: 110m);
        invoice.InvoiceNumber = "INV-PART-1";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.PartiallyShipped);
        var shippedItem = dataBuilder.CreateLineItem(order, name: "Shirt", quantity: 3, amount: 20m);
        shippedItem.Sku = "SH-1";
        var unshippedItem = dataBuilder.CreateLineItem(order, name: "Cap", quantity: 2, amount: 25m);
        unshippedItem.Sku = "CP-1";

        var shipment = dataBuilder.CreateShipment(order, warehouse);
        shipment.Status = ShipmentStatus.Shipped;
        shipment.LineItems = [new LineItem { Id = shippedItem.Id, OrderId = order.Id, Quantity = 2, Sku = "SH-1", Name = "Shirt" }];
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. GetInvoiceForEdit exposes accurate per-line lock metadata
        var forEdit = await _invoiceEditService.GetInvoiceForEditAsync(invoice.Id);
        forEdit.ShouldNotBeNull();
        forEdit.CanEdit.ShouldBeTrue();
        var editOrder = forEdit.Orders.Single();
        editOrder.CanEdit.ShouldBeTrue();
        editOrder.HasShipments.ShouldBeTrue();

        var editShipped = editOrder.LineItems.Single(li => li.Id == shippedItem.Id);
        editShipped.ShippedQuantity.ShouldBe(2);
        editShipped.MinQuantity.ShouldBe(2);
        editShipped.CanRemove.ShouldBeFalse();
        editShipped.CanEditDiscount.ShouldBeFalse();

        var editUnshipped = editOrder.LineItems.Single(li => li.Id == unshippedItem.Id);
        editUnshipped.ShippedQuantity.ShouldBe(0);
        editUnshipped.CanRemove.ShouldBeTrue();

        // 2. Rejects reducing shippedItem below ShippedQuantity (2 -> 1)
        var invalidReduce = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                LineItems = [new EditLineItemDto { Id = shippedItem.Id, Quantity = 1, ShouldReturnToStock = true }],
                RemovedLineItems = [],
                RemovedOrderDiscounts = [],
                CustomItems = [],
                OrderShippingUpdates = [],
                EditReason = "Invalid reduction"
            }
        });
        invalidReduce.Success.ShouldBeFalse();

        // 3. Allows reducing shippedItem down to ShippedQuantity (3 -> 2) AND removing unshippedItem,
        //    reconciling order status from PartiallyShipped -> Shipped!
        var validEdit = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto
            {
                LineItems = [new EditLineItemDto { Id = shippedItem.Id, Quantity = 2, ShouldReturnToStock = true }],
                RemovedLineItems = [new RemoveLineItemDto { Id = unshippedItem.Id, ShouldReturnToStock = true }],
                RemovedOrderDiscounts = [],
                CustomItems = [],
                OrderShippingUpdates = [],
                EditReason = "Cancel remaining unshipped items"
            }
        });
        validEdit.Success.ShouldBeTrue();
        validEdit.Data!.IsSuccessful.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var updatedOrder = await db.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == order.Id);
        updatedOrder.Status.ShouldBe(OrderStatus.Shipped);
        updatedOrder.LineItems!.Single(li => li.Id == shippedItem.Id).Quantity.ShouldBe(2);
        updatedOrder.LineItems!.Any(li => li.Id == unshippedItem.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutNotesGiftMode_FlowsThroughOrderPackingSlipCsvAndGdprErasure()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("gift@example.com", "Sam", "Taylor");
        var warehouse = dataBuilder.CreateWarehouse("Gift WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Next Day", warehouse, fixedCost: 5m);
        var invoice = dataBuilder.CreateInvoice(total: 55m, customer: customer);
        invoice.InvoiceNumber = "INV-GIFT-1";
        invoice.CustomerNote = "Please pack discreetly";
        invoice.DeliveryInstructions = "Leave behind blue bin";
        invoice.IsGift = true;
        invoice.GiftMessage = "Happy Anniversary!";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var watch = dataBuilder.CreateLineItem(order, name: "Watch", quantity: 1, amount: 50m);
        watch.Sku = "WTCH-1";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Order confirmation exposes notes & gift
        var confirmation = await _orderConfirmationService.GetOrderConfirmationAsync(invoice.Id);
        confirmation.ShouldNotBeNull();
        confirmation.CustomerNote.ShouldBe("Please pack discreetly");
        confirmation.DeliveryInstructions.ShouldBe("Leave behind blue bin");
        confirmation.IsGift.ShouldBeTrue();
        confirmation.GiftMessage.ShouldBe("Happy Anniversary!");

        // 2. Packing slip renders cleanly for gift order (auto-hides prices when IsGift == true)
        var renderedSlip = await _orderDocumentRenderer.RenderPackingSlipPdfAsync(order.Id, hidePrices: false);
        renderedSlip.ShouldNotBeNull();
        renderedSlip.Content.Length.ShouldBeGreaterThan(200);

        // 3. Supplier Direct CSV includes CustomerNote, DeliveryInstructions, IsGift, GiftMessage
        var csvGen = new SupplierDirectCsvGenerator();
        var mapping = new CsvColumnMapping
        {
            Columns = new Dictionary<string, string>
            {
                ["OrderNumber"] = "OrderNumber",
                ["CustomerNote"] = "CustomerNote",
                ["DeliveryInstructions"] = "DeliveryInstructions",
                ["IsGift"] = "IsGift",
                ["GiftMessage"] = "GiftMessage"
            }
        };
        var csvBytes = csvGen.Generate(new FulfilmentOrderRequest
        {
            OrderId = order.Id,
            OrderNumber = invoice.InvoiceNumber,
            ShippingAddress = new FulfilmentAddress
            {
                Name = "Sam Taylor",
                AddressOne = "123 High St",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB"
            },
            CustomerNote = invoice.CustomerNote,
            DeliveryInstructions = invoice.DeliveryInstructions,
            IsGift = invoice.IsGift,
            GiftMessage = invoice.GiftMessage,
            LineItems = [new FulfilmentLineItem { LineItemId = watch.Id, Sku = "WTCH-1", Name = "Watch", Quantity = 1, UnitPrice = 50m }]
        }, mapping);
        var csvText = Encoding.UTF8.GetString(csvBytes);
        csvText.ShouldContain("Please pack discreetly");
        csvText.ShouldContain("Leave behind blue bin");
        csvText.ShouldContain(",Yes,");
        csvText.ShouldContain("Happy Anniversary!");

        // 4. GDPR DSAR export includes fields, and EraseCustomerAsync scrubs them completely
        var dsar = await _customerPrivacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id
        });
        dsar.Success.ShouldBeTrue();
        var dsarInv = dsar.ResultObject!.InvoicesAndOrders.Single(i => i.Id == invoice.Id);
        dsarInv.CustomerNote.ShouldBe("Please pack discreetly");
        dsarInv.DeliveryInstructions.ShouldBe("Leave behind blue bin");
        dsarInv.IsGift.ShouldBeTrue();
        dsarInv.GiftMessage.ShouldBe("Happy Anniversary!");

        var erase = await _customerPrivacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "Customer request",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "GDPR Test"
        });
        erase.Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var erasedInv = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        erasedInv.CustomerNote.ShouldBeNull();
        erasedInv.DeliveryInstructions.ShouldBeNull();
        erasedInv.IsGift.ShouldBeFalse();
        erasedInv.GiftMessage.ShouldBeNull();
    }

    [Fact]
    public async Task CheckoutPoliciesAndValidators_EnforceCompanyRequiredGuestPolicyAndGiftCardAvailability()
    {
        // 1. CompanyFieldMode.Required enforced in CheckoutValidator
        var validator = new CheckoutValidator(Options.Create(new CheckoutSettings
        {
            CompanyFieldMode = CheckoutFieldRequirement.Required
        }));
        var errors = validator.ValidateAddress(new AddressDto
        {
            Name = "Jane Doe",
            Company = "",
            AddressOne = "1 High St",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        }, "billing");
        errors.ShouldContainKey("billing.company");

        // 2. GuestCheckoutPolicy.RequireAccount blocks unauthenticated guest payment in CheckoutPaymentGuardService
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { GuestCheckoutPolicy = GuestCheckoutPolicy.RequireAccount }
            });
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);

        var guard = new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal() } },
            NullLogger<CheckoutPaymentGuardService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        var basket = new Basket { Id = Guid.NewGuid(), LineItems = [] };
        var policyError = await guard.ValidateSubscriptionAndConsentRequirementsAsync(basket, null, null, null);
        policyError.ShouldNotBeNullOrWhiteSpace();

        // 3. HasActiveGiftCardsAsync returns false when none exist, true when an active funded gift card exists
        (await _giftCardService.HasActiveGiftCardsAsync()).ShouldBeFalse();

        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = "GIFT-ACTIVE-1234",
                InitialBalance = 50m,
                CurrentBalance = 50m,
                CurrencyCode = "USD",
                Status = GiftCardStatus.Active
            });
            await db.SaveChangesAsync();
        }

        (await _giftCardService.HasActiveGiftCardsAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyNullColumnsAndLegacySettingsJson_WorkCleanlyWithSafeDefaults()
    {
        // 1. Legacy MerchelloStore CheckoutJson & PoliciesJson lacking all Phase 10 fields deserialize to backward-compatible defaults
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };
        var legacyCheckoutJson = """{"LogoPosition":"Left","BillingPhoneRequired":false}""";
        var deserializedCheckout = JsonSerializer.Deserialize<MerchelloStoreCheckoutSettings>(legacyCheckoutJson, jsonOptions);
        deserializedCheckout.ShouldNotBeNull();
        deserializedCheckout.GuestCheckoutPolicy.ShouldBe(GuestCheckoutPolicy.AllowGuest);
        deserializedCheckout.CompanyFieldMode.ShouldBe(CheckoutFieldRequirement.Optional);
        deserializedCheckout.ShowAddressTwoField.ShouldBeTrue();
        deserializedCheckout.ShowMarketingOptIn.ShouldBeTrue();
        deserializedCheckout.DefaultMarketingOptIn.ShouldBeFalse();
        deserializedCheckout.HideGiftCardInputWhenUnused.ShouldBeFalse();
        deserializedCheckout.ShowOrderNotes.ShouldBeFalse();
        deserializedCheckout.ShowDeliveryInstructions.ShouldBeFalse();
        deserializedCheckout.ShowGiftOptions.ShouldBeFalse();

        var legacyPoliciesJson = """{"TermsUrl":"/terms","PrivacyUrl":"/privacy"}""";
        var deserializedPolicies = JsonSerializer.Deserialize<MerchelloStorePoliciesSettings>(legacyPoliciesJson);
        deserializedPolicies.ShouldNotBeNull();
        deserializedPolicies.TermsUrl.ShouldBe("/terms");
        deserializedPolicies.RefundPolicyUrl.ShouldBeNull();
        deserializedPolicies.ShippingPolicyUrl.ShouldBeNull();
        deserializedPolicies.RefundPolicyContent.ShouldBeNull();
        deserializedPolicies.ShippingPolicyContent.ShouldBeNull();

        // 2. Legacy Invoice & Basket rows with null TagsJson / null note columns / IsArchived=false / IsGift=false query cleanly
        var dataBuilder = _fixture.CreateDataBuilder();
        var legacyInvoice = dataBuilder.CreateInvoice(total: 42m);
        legacyInvoice.InvoiceNumber = "INV-LEGACY-1";
        legacyInvoice.TagsJson = null;
        legacyInvoice.IsArchived = false;
        legacyInvoice.ArchivedAtUtc = null;
        legacyInvoice.CustomerNote = null;
        legacyInvoice.DeliveryInstructions = null;
        legacyInvoice.IsGift = false;
        legacyInvoice.GiftMessage = null;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var queryRes = await _invoiceService.QueryInvoices(new InvoiceQueryParameters());
        var loaded = queryRes.Items.Single(i => i.Id == legacyInvoice.Id);
        loaded.Tags.ShouldBeEmpty();
        loaded.IsArchived.ShouldBeFalse();
        loaded.IsGift.ShouldBeFalse();
        loaded.CustomerNote.ShouldBeNull();
    }
}
