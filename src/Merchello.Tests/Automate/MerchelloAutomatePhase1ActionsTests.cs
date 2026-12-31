using Merchello.Automate.Actions.Customers;
using Merchello.Automate.Actions.Discounts;
using Merchello.Automate.Actions.Extensibility;
using Merchello.Automate.Actions.Fulfilment;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Testing;
using Xunit;
using CoreActionContext = Merchello.Core.Actions.Models.ActionContext;
using CoreActionResult = Merchello.Core.Actions.Models.ActionResult;

namespace Merchello.Tests.Automate;

public class MerchelloAutomatePhase1ActionsTests
{
    [Fact]
    public async Task GetInvoiceAction_ReturnsFound_WithPaymentStatusAndRiskLevel()
    {
        var invoiceId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-2026-001",
            CurrencyCode = "EUR",
            StoreCurrencyCode = "GBP",
            Total = 120m,
            TotalInStoreCurrency = 100m,
            PricingExchangeRate = 1.2m,
            Payments = [],
            Orders = [new Order { Id = Guid.NewGuid(), WarehouseId = Guid.NewGuid(), Status = OrderStatus.Pending }]
        };

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);

        var paymentService = new Mock<IPaymentService>();
        paymentService.Setup(s => s.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Paid,
                TotalPaid = 120m,
                BalanceDue = 0m,
                BalanceDueInStoreCurrency = 0m,
                MaxRiskScore = 82m,
                RiskLevel = "high"
            });

        var routed = await ActionTestHarness.For<GetInvoiceAction>()
            .WithService(invoiceService.Object)
            .WithService(paymentService.Object)
            .WithSettings(new GetInvoiceActionSettings { InvoiceId = invoiceId.ToString() })
            .ExecuteWithOutcomeAsync();

        routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Found);
        var output = routed.Result.OutputData.ShouldBeOfType<GetInvoiceActionOutput>();
        output.InvoiceNumber.ShouldBe("INV-2026-001");
        output.TotalInStoreCurrency.ShouldBe(100m);
        output.RiskLevel.ShouldBe("high");
        output.OrderCount.ShouldBe(1);
    }

    [Fact]
    public async Task GetCustomerAction_SupportsMemberKeyLookup_AndFiltersAnonymizedCustomers()
    {
        var memberKey = Guid.NewGuid();
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "anonymized-123@deleted.invalid",
            IsAnonymized = true,
            MemberKey = memberKey
        };

        var customerService = new Mock<ICustomerService>();
        customerService.Setup(s => s.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(customer);

        var routed = await ActionTestHarness.For<GetCustomerAction>()
            .WithService(customerService.Object)
            .WithSettings(new GetCustomerActionSettings
            {
                LookupBy = "MemberKey",
                MemberKey = memberKey.ToString()
            })
            .ExecuteWithOutcomeAsync();

        routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.NotFound);
        routed.Result.OutputData.ShouldBeOfType<GetCustomerActionOutput>().Found.ShouldBeFalse();
    }

    [Fact]
    public async Task CheckCustomerSegmentAction_RoutesInSegment_AndNotInSegment()
    {
        var customerId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();

        var segmentService = new Mock<ICustomerSegmentService>();
        segmentService.Setup(s => s.GetByIdAsync(segmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerSegment { Id = segmentId, Name = "VIP", SegmentType = CustomerSegmentType.Automated });
        segmentService.Setup(s => s.IsCustomerInSegmentAsync(segmentId, customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var inSeg = await ActionTestHarness.For<CheckCustomerSegmentAction>()
            .WithService(segmentService.Object)
            .WithSettings(new CheckCustomerSegmentActionSettings
            {
                CustomerId = customerId.ToString(),
                SegmentId = segmentId.ToString()
            })
            .ExecuteWithOutcomeAsync();

        inSeg.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.InSegment);
        inSeg.Result.OutputData.ShouldBeOfType<CheckCustomerSegmentActionOutput>().IsMember.ShouldBeTrue();

        segmentService.Setup(s => s.IsCustomerInSegmentAsync(segmentId, customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var notInSeg = await ActionTestHarness.For<CheckCustomerSegmentAction>()
            .WithService(segmentService.Object)
            .WithSettings(new CheckCustomerSegmentActionSettings
            {
                CustomerId = customerId.ToString(),
                SegmentId = segmentId.ToString()
            })
            .ExecuteWithOutcomeAsync();

        notInSeg.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.NotInSegment);
    }

    [Theory]
    [InlineData(20, 2, 5, MerchelloAutomateConstants.Outcomes.InStock)]
    [InlineData(5, 2, 5, MerchelloAutomateConstants.Outcomes.LowStock)]
    [InlineData(2, 2, 5, MerchelloAutomateConstants.Outcomes.OutOfStock)]
    public async Task GetProductStockAction_RoutesExpectedStockOutcome(
        int stock, int reserved, int reorderPoint, string expectedOutcome)
    {
        var productId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        var warehouseService = new Mock<IWarehouseService>();
        warehouseService.Setup(s => s.GetProductStockLevels(productId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProductStockLevel
                {
                    WarehouseId = warehouseId,
                    WarehouseName = "UK Main",
                    Stock = stock,
                    ReservedStock = reserved,
                    TrackStock = true,
                    ReorderPoint = reorderPoint
                }
            ]);

        var routed = await ActionTestHarness.For<GetProductStockAction>()
            .WithService(warehouseService.Object)
            .WithSettings(new GetProductStockActionSettings { ProductId = productId.ToString() })
            .ExecuteWithOutcomeAsync();

        routed.BranchOutcome.ShouldBe(expectedOutcome);
        routed.Result.OutputData.ShouldBeOfType<GetProductStockActionOutput>().StockState.ShouldBe(expectedOutcome);
    }

    [Fact]
    public async Task UpdateOrderStatusAction_SkipsSaveWhenAlreadyInTargetStatus()
    {
        var orderId = Guid.NewGuid();
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Order { Id = orderId, Status = OrderStatus.OnHold });

        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(invoiceService.Object)
            .WithSettings(new UpdateOrderStatusActionSettings
            {
                OrderId = orderId.ToString(),
                NewStatus = nameof(OrderStatus.OnHold)
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.OutputData.ShouldBeOfType<UpdateOrderStatusActionOutput>().Changed.ShouldBeFalse();
        invoiceService.Verify(
            s => s.UpdateOrderStatusAsync(It.IsAny<UpdateOrderStatusParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateOrderStatusAction_OnHoldDuringATemporaryHold_PlacesTheHold(bool heldByPostPurchaseWindow)
    {
        var order = new Order { Id = Guid.NewGuid(), Status = OrderStatus.OnHold, Invoice = new Invoice() };
        if (heldByPostPurchaseWindow)
        {
            order.Invoice.ExtendedData["PostPurchaseOriginalOrderStatus"] = $"{{\"{order.Id}\":20}}";
        }
        else
        {
            order.SetProtectedExtendedData(new Dictionary<string, string> { ["HoldPlacedBy"] = "FulfilmentProvider" });
        }

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetOrderWithDetailsAsync(order.Id, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        var holdService = new Mock<IOrderHoldService>();
        holdService.Setup(s => s.PlaceAsync(It.IsAny<PlaceOrderHoldParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<OrderStatus?> { ResultObject = OrderStatus.OnHold });

        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(invoiceService.Object)
            .WithService(holdService.Object)
            .WithSettings(new UpdateOrderStatusActionSettings
            {
                OrderId = order.Id.ToString(),
                NewStatus = nameof(OrderStatus.OnHold),
                Reason = "Fraud check"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.OutputData.ShouldBeOfType<UpdateOrderStatusActionOutput>().Changed.ShouldBeTrue();
        holdService.Verify(
            s => s.PlaceAsync(
                It.Is<PlaceOrderHoldParameters>(p => p.OrderId == order.Id && p.Reason == "Fraud check"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AddCustomerTagAction_IsIdempotent_AndDeduplicatesCaseInsensitively()
    {
        var customerId = Guid.NewGuid();
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(s => s.GetByIdAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, Email = "vip@example.com" });
        customerService.Setup(s => s.GetCustomerTagsAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["VIP"]);

        var result = await ActionTestHarness.For<AddCustomerTagAction>()
            .WithService(customerService.Object)
            .WithSettings(new AddCustomerTagActionSettings
            {
                CustomerId = customerId.ToString(),
                Tag = "vip",
                Mode = "Add"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.OutputData.ShouldBeOfType<AddCustomerTagActionOutput>().Changed.ShouldBeFalse();
        customerService.Verify(
            s => s.SetCustomerTagsAsync(It.IsAny<Guid>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ManageCustomerSegmentAction_RejectsAutomatedSegments()
    {
        var segmentId = Guid.NewGuid();
        var segmentService = new Mock<ICustomerSegmentService>();
        segmentService.Setup(s => s.GetByIdAsync(segmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerSegment { Id = segmentId, Name = "Auto VIP", SegmentType = CustomerSegmentType.Automated });

        var result = await ActionTestHarness.For<ManageCustomerSegmentAction>()
            .WithService(segmentService.Object)
            .WithSettings(new ManageCustomerSegmentActionSettings
            {
                CustomerId = Guid.NewGuid().ToString(),
                SegmentId = segmentId.ToString(),
                Mode = "Add"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    [Fact]
    public async Task CreateUniqueDiscountCodeAction_CreatesSingleUsePrefixedCode()
    {
        var discountService = new Mock<IDiscountService>();
        discountService.Setup(s => s.GenerateUniqueCodeAsync(8, It.IsAny<CancellationToken>()))
            .ReturnsAsync("ABCD1234");
        discountService.Setup(s => s.IsCodeAvailableAsync("WINBACK-ABCD1234", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        discountService.Setup(s => s.CreateAsync(It.IsAny<CreateDiscountParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateDiscountParameters p, CancellationToken _) => new CrudResult<Discount>
            {
                ResultObject = new Discount
                {
                    Id = Guid.NewGuid(),
                    Name = p.Name,
                    Code = p.Code,
                    ValueType = p.ValueType,
                    Value = p.Value,
                    StartsAt = p.StartsAt ?? DateTime.UtcNow,
                    EndsAt = p.EndsAt
                }
            });

        var result = await ActionTestHarness.For<CreateUniqueDiscountCodeAction>()
            .WithService(discountService.Object)
            .WithSettings(new CreateUniqueDiscountCodeActionSettings
            {
                Name = "Abandoned Cart Win-Back",
                CodePrefix = "winback-",
                ValueType = "Percentage",
                Value = "15",
                ExpiresInHours = 48
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<CreateUniqueDiscountCodeActionOutput>();
        output.Code.ShouldBe("WINBACK-ABCD1234");
        output.Value.ShouldBe(15m);
        output.EndsAtUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task SubmitOrderToFulfilmentAction_RoutesFailedOutcome_WhenServiceFails()
    {
        var orderId = Guid.NewGuid();
        var submissionService = new Mock<IFulfilmentSubmissionService>();
        submissionService
            .Setup(s => s.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Order>
            {
                Messages = [new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Invoice is not paid." }]
            });

        var routed = await ActionTestHarness.For<SubmitOrderToFulfilmentAction>()
            .WithService(submissionService.Object)
            .WithSettings(new SubmitOrderToFulfilmentActionSettings
            {
                OrderId = orderId.ToString(),
                Mode = "Submit",
                RequirePaidInvoice = true
            })
            .ExecuteWithOutcomeAsync();

        routed.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Failed);
        var output = routed.Result.OutputData.ShouldBeOfType<SubmitOrderToFulfilmentActionOutput>();
        output.Submitted.ShouldBeFalse();
        output.ErrorMessage.ShouldNotBeNull().ShouldContain("Invoice is not paid");
        submissionService.Verify(s => s.SubmitOrderAsync(
            It.Is<SubmitFulfilmentOrderParameters>(p => p.IsAutomatic), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AdjustStockAction_AdjustsDelta_AndReturnsAvailableStock()
    {
        var productId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        var warehouseService = new Mock<IWarehouseService>();
        warehouseService.Setup(s => s.AdjustStock(It.IsAny<StockAdjustmentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var inventoryService = new Mock<IInventoryService>();
        inventoryService.Setup(s => s.GetAvailableStockAsync(productId, warehouseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(25);

        var result = await ActionTestHarness.For<AdjustStockAction>()
            .WithService(warehouseService.Object)
            .WithService(inventoryService.Object)
            .WithSettings(new AdjustStockActionSettings
            {
                ProductId = productId.ToString(),
                WarehouseId = warehouseId.ToString(),
                Mode = "AdjustDelta",
                Quantity = "10",
                Reason = "Restock received"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.OutputData.ShouldBeOfType<AdjustStockActionOutput>().AvailableStock.ShouldBe(25);
    }

    [Fact]
    public async Task InvokeMerchelloAction_RejectsNonServerSide_AndEnforcesTargetPermission()
    {
        var sidebarAction = new Mock<IMerchelloAction>();
        sidebarAction.SetupGet(a => a.Metadata).Returns(new ActionMetadata
        {
            Key = "demo.sidebar",
            DisplayName = "Demo Sidebar",
            Category = ActionCategory.Order,
            Behavior = ActionBehavior.Sidebar
        });

        var serverAction = new Mock<IMerchelloAction>();
        serverAction.SetupGet(a => a.Metadata).Returns(new ActionMetadata
        {
            Key = "demo.erp-sync",
            DisplayName = "Sync to ERP",
            Category = ActionCategory.Order,
            Behavior = ActionBehavior.ServerSide,
            RequiredPermission = MerchelloPermissions.Orders.Fulfil
        });
        serverAction.Setup(a => a.ExecuteAsync(It.IsAny<CoreActionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CoreActionResult.Ok("Synced"));

        var resolver = new Mock<IActionResolver>();
        resolver.Setup(r => r.GetAction("demo.sidebar")).Returns(sidebarAction.Object);
        resolver.Setup(r => r.GetAction("demo.erp-sync")).Returns(serverAction.Object);

        var deniedAuth = new Mock<IMerchelloAutomateAuthorizer>();
        deniedAuth.Setup(a => a.AuthorizeActionAsync(
                It.IsAny<Umbraco.Automate.Core.Actions.ActionContext>(),
                It.Is<IReadOnlyList<string>>(p => p.Contains(MerchelloPermissions.Orders.Fulfil)),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Missing Fulfil permission"));

        // 1. Sidebar action rejected as Validation error
        var sidebarResult = await ActionTestHarness.For<InvokeMerchelloActionAction>()
            .WithService(resolver.Object)
            .WithService(deniedAuth.Object)
            .WithSettings(new InvokeMerchelloActionActionSettings { ActionKey = "demo.sidebar" })
            .ExecuteAsync();

        sidebarResult.Status.ShouldBe(ActionResultStatus.Failed);
        sidebarResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);

        // 2. ServerSide action denied when lacking target permission
        var deniedResult = await ActionTestHarness.For<InvokeMerchelloActionAction>()
            .WithService(resolver.Object)
            .WithService(deniedAuth.Object)
            .WithSettings(new InvokeMerchelloActionActionSettings
            {
                ActionKey = "demo.erp-sync",
                OrderId = Guid.NewGuid().ToString()
            })
            .ExecuteAsync();

        deniedResult.Status.ShouldBe(ActionResultStatus.Failed);
        deniedResult.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);

        // 3. ServerSide action succeeds when authorized
        var allowedAuth = new Mock<IMerchelloAutomateAuthorizer>();
        allowedAuth.Setup(a => a.AuthorizeActionAsync(
                It.IsAny<Umbraco.Automate.Core.Actions.ActionContext>(),
                It.IsAny<IReadOnlyList<string>>(),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);

        var allowedResult = await ActionTestHarness.For<InvokeMerchelloActionAction>()
            .WithService(resolver.Object)
            .WithService(allowedAuth.Object)
            .WithSettings(new InvokeMerchelloActionActionSettings
            {
                ActionKey = "demo.erp-sync",
                OrderId = Guid.NewGuid().ToString()
            })
            .ExecuteAsync();

        allowedResult.Status.ShouldBe(ActionResultStatus.Success);
        allowedResult.OutputData.ShouldBeOfType<InvokeMerchelloActionActionOutput>().Message.ShouldBe("Synced");
    }

    [Fact]
    public async Task UpdateShipmentStatusAction_UpdatesTrackingAndStatus()
    {
        var shipmentId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var shipmentService = new Mock<IShipmentService>();
        shipmentService.Setup(s => s.UpdateShipmentStatusAsync(It.IsAny<UpdateShipmentStatusParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Shipment>
            {
                ResultObject = new Shipment
                {
                    Id = shipmentId,
                    OrderId = orderId,
                    Status = ShipmentStatus.Shipped,
                    Carrier = "UPS",
                    TrackingNumber = "1Z999"
                }
            });

        var result = await ActionTestHarness.For<UpdateShipmentStatusAction>()
            .WithService(shipmentService.Object)
            .WithSettings(new UpdateShipmentStatusActionSettings
            {
                ShipmentId = shipmentId.ToString(),
                NewStatus = nameof(ShipmentStatus.Shipped),
                Carrier = "UPS",
                TrackingNumber = "1Z999"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<UpdateShipmentStatusActionOutput>();
        output.Status.ShouldBe("Shipped");
        output.TrackingNumber.ShouldBe("1Z999");
    }
}
