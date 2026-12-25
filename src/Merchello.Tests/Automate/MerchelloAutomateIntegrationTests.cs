using Merchello.Automate.Actions.Customers;
using Merchello.Automate.Actions.Discounts;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Actions.Reporting;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Automate;

[Collection("Integration Tests")]
public class MerchelloAutomateIntegrationTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AddInvoiceNoteAction_PersistsNoteToSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders();
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var invoiceService = fixture.GetService<IInvoiceService>();

        var result = await ActionTestHarness.For<AddInvoiceNoteAction>()
            .WithService(invoiceService)
            .WithSettings(new AddInvoiceNoteActionSettings
            {
                InvoiceId = invoice.Id.ToString(),
                Text = "Automated high-value review passed.",
                VisibleToCustomer = true
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);

        var reloaded = await invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.Notes.ShouldContain(n =>
            n.Description == "Automated high-value review passed." &&
            n.VisibleToCustomer);
    }

    [Fact]
    public async Task UpdateOrderStatusAction_PersistsStatusTransitionToSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders();
        await dataBuilder.SaveChangesAsync();
        var orderId = invoice.Orders!.First().Id;
        fixture.DbContext.ChangeTracker.Clear();

        var invoiceService = fixture.GetService<IInvoiceService>();

        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(invoiceService)
            .WithSettings(new UpdateOrderStatusActionSettings
            {
                OrderId = orderId.ToString(),
                NewStatus = nameof(OrderStatus.ReadyToFulfill),
                Reason = "Approved by Automate workflow"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<UpdateOrderStatusActionOutput>();
        output.PreviousStatus.ShouldBe(nameof(OrderStatus.Pending));
        output.NewStatus.ShouldBe(nameof(OrderStatus.ReadyToFulfill));

        var reloadedOrder = await invoiceService.GetOrderWithDetailsAsync(orderId);
        reloadedOrder.ShouldNotBeNull();
        reloadedOrder.Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task CustomerActions_PersistTagsFlagsAndSegmentMembershipToSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("vip-flow@example.com", "Ada", "Lovelace");
        var segment = dataBuilder.CreateCustomerSegment("VIP Tier");
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var customerService = fixture.GetService<ICustomerService>();
        var segmentService = fixture.GetService<ICustomerSegmentService>();

        // 1. Add tag twice (different casing) to verify deduplication
        var tagResult1 = await ActionTestHarness.For<AddCustomerTagAction>()
            .WithService(customerService)
            .WithSettings(new AddCustomerTagActionSettings
            {
                CustomerId = customer.Id.ToString(),
                Tag = "vip",
                Mode = "Add"
            })
            .ExecuteAsync();
        tagResult1.Status.ShouldBe(ActionResultStatus.Success);

        var tagResult2 = await ActionTestHarness.For<AddCustomerTagAction>()
            .WithService(customerService)
            .WithSettings(new AddCustomerTagActionSettings
            {
                CustomerId = customer.Id.ToString(),
                Tag = "VIP",
                Mode = "Add"
            })
            .ExecuteAsync();
        tagResult2.Status.ShouldBe(ActionResultStatus.Success);

        var tagResult3 = await ActionTestHarness.For<AddCustomerTagAction>()
            .WithService(customerService)
            .WithSettings(new AddCustomerTagActionSettings
            {
                CustomerId = customer.Id.ToString(),
                Tag = "priority",
                Mode = "Add"
            })
            .ExecuteAsync();
        tagResult3.Status.ShouldBe(ActionResultStatus.Success);

        // 2. Update flags & note
        var flagsResult = await ActionTestHarness.For<UpdateCustomerFlagsAction>()
            .WithService(customerService)
            .WithSettings(new UpdateCustomerFlagsActionSettings
            {
                CustomerId = customer.Id.ToString(),
                AcceptsMarketing = "true",
                IsFlagged = "true",
                AppendNote = "Manual review required"
            })
            .ExecuteAsync();
        flagsResult.Status.ShouldBe(ActionResultStatus.Success);

        // 3. Add to segment
        var addMemberResult = await ActionTestHarness.For<ManageCustomerSegmentAction>()
            .WithService(segmentService)
            .WithSettings(new ManageCustomerSegmentActionSettings
            {
                CustomerId = customer.Id.ToString(),
                SegmentId = segment.Id.ToString(),
                Mode = "Add",
                Notes = "Promoted by automation"
            })
            .ExecuteAsync();
        addMemberResult.Status.ShouldBe(ActionResultStatus.Success);

        // 4. Verify CheckCustomerSegment returns InSegment
        var checkMember = await ActionTestHarness.For<CheckCustomerSegmentAction>()
            .WithService(segmentService)
            .WithSettings(new CheckCustomerSegmentActionSettings
            {
                CustomerId = customer.Id.ToString(),
                SegmentId = segment.Id.ToString()
            })
            .ExecuteWithOutcomeAsync();
        checkMember.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.InSegment);

        // 5. Remove from segment and verify NotInSegment
        var removeMemberResult = await ActionTestHarness.For<ManageCustomerSegmentAction>()
            .WithService(segmentService)
            .WithSettings(new ManageCustomerSegmentActionSettings
            {
                CustomerId = customer.Id.ToString(),
                SegmentId = segment.Id.ToString(),
                Mode = "Remove"
            })
            .ExecuteAsync();
        removeMemberResult.Status.ShouldBe(ActionResultStatus.Success);

        var checkAfterRemove = await ActionTestHarness.For<CheckCustomerSegmentAction>()
            .WithService(segmentService)
            .WithSettings(new CheckCustomerSegmentActionSettings
            {
                CustomerId = customer.Id.ToString(),
                SegmentId = segment.Id.ToString()
            })
            .ExecuteWithOutcomeAsync();
        checkAfterRemove.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.NotInSegment);

        // 6. Verify customer persisted state in SQLite
        var reloaded = await customerService.GetByIdAsync(customer.Id);
        reloaded.ShouldNotBeNull();
        reloaded.Tags.ShouldContain("vip");
        reloaded.Tags.ShouldContain("priority");
        reloaded.Tags.Count.ShouldBe(2);
        reloaded.AcceptsMarketing.ShouldBeTrue();
        reloaded.IsFlagged.ShouldBeTrue();
        reloaded.Notes.ShouldNotBeNull().ShouldContain("Manual review required");
    }

    [Fact]
    public async Task CreateUniqueDiscountCodeAction_PersistsSingleUseCodeWithEligibilityToSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("winback@example.com");
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var discountService = fixture.GetService<IDiscountService>();

        var result = await ActionTestHarness.For<CreateUniqueDiscountCodeAction>()
            .WithService(discountService)
            .WithSettings(new CreateUniqueDiscountCodeActionSettings
            {
                Name = "Win-Back 15%",
                CodePrefix = "WIN-",
                ValueType = "Percentage",
                Value = "15",
                ExpiresInHours = 48,
                MinimumPurchaseAmount = 50m,
                CustomerId = customer.Id.ToString(),
                TotalUsageLimit = 1
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<CreateUniqueDiscountCodeActionOutput>();
        output.Code.ShouldStartWith("WIN-");

        var saved = await discountService.GetByCodeAsync(output.Code);
        saved.ShouldNotBeNull();
        saved.ValueType.ShouldBe(DiscountValueType.Percentage);
        saved.Value.ShouldBe(15m);
        saved.TotalUsageLimit.ShouldBe(1);
        saved.PerCustomerUsageLimit.ShouldBe(1);
        saved.EndsAt.ShouldNotBeNull();
        saved.EligibilityRules.ShouldContain(r => r.EligibilityType == DiscountEligibilityType.SpecificCustomers);
    }

    [Fact]
    public async Task AdjustStockAndGetProductStock_PersistAndReadRealSqliteInventory()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Central Hub");
        var productRoot = dataBuilder.CreateProductRoot("Merchello Jacket");
        var product = dataBuilder.CreateProduct("Merchello Jacket - L", productRoot, price: 89m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true, reservedStock: 3, reorderPoint: 10);
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var warehouseService = fixture.GetService<IWarehouseService>();
        var inventoryService = fixture.GetService<IInventoryService>();
        var storeSettingsService = fixture.GetService<IMerchelloStoreSettingsService>();

        var adjustResult = await ActionTestHarness.For<AdjustStockAction>()
            .WithService(warehouseService)
            .WithService(inventoryService)
            .WithSettings(new AdjustStockActionSettings
            {
                ProductId = product.Id.ToString(),
                WarehouseId = warehouse.Id.ToString(),
                Mode = "AdjustDelta",
                Quantity = "-5",
                Reason = "Damaged stock write-off"
            })
            .ExecuteAsync();

        adjustResult.Status.ShouldBe(ActionResultStatus.Success);
        var adjustOutput = adjustResult.OutputData.ShouldBeOfType<AdjustStockActionOutput>();
        adjustOutput.AvailableStock.ShouldBe(12);

        var stockResult = await ActionTestHarness.For<GetProductStockAction>()
            .WithService(warehouseService)
            .WithService(storeSettingsService)
            .WithSettings(new GetProductStockActionSettings
            {
                ProductId = product.Id.ToString(),
                WarehouseId = warehouse.Id.ToString()
            })
            .ExecuteWithOutcomeAsync();

        stockResult.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.InStock);
        var stockOutput = stockResult.Result.OutputData.ShouldBeOfType<GetProductStockActionOutput>();
        stockOutput.TotalStock.ShouldBe(15);
        stockOutput.TotalReserved.ShouldBe(3);
        stockOutput.TotalAvailable.ShouldBe(12);
    }

    [Fact]
    public async Task CancelInvoiceAction_CancelsInvoiceInSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoiceWithOrders();
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var invoiceService = fixture.GetService<IInvoiceService>();

        var result = await ActionTestHarness.For<CancelInvoiceAction>()
            .WithService(invoiceService)
            .WithSettings(new CancelInvoiceActionSettings
            {
                InvoiceId = invoice.Id.ToString(),
                Reason = "Cancelled by fraud workflow"
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<CancelInvoiceActionOutput>();
        output.CancelledOrderCount.ShouldBe(1);

        var reloaded = await invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded.ShouldNotBeNull();
        reloaded.IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task BridgeHandler_EnrichesRealSqliteEntities_DerivesInvoicePaid_AndRespectsSuppression()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("bridge-buyer@example.com", "Grace", "Hopper");
        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 2, itemPrice: 50m, customer: customer);
        var payment = dataBuilder.CreatePayment(invoice, amount: invoice.Total, currencyCode: invoice.CurrencyCode);
        await dataBuilder.SaveChangesAsync();
        var orderId = invoice.Orders!.First().Id;
        fixture.DbContext.ChangeTracker.Clear();

        var invoiceService = fixture.GetService<IInvoiceService>();
        var order = (await invoiceService.GetOrderWithDetailsAsync(orderId))!;
        // Clear navigation to prove the bridge handler enriches Invoice from SQLite when absent.
        order.Invoice = null;

        var published = new List<INotification>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var registry = new Mock<ITriggerSubscriptionRegistry>();
        registry.Setup(r => r.HasSubscribersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            triggerSubscriptionRegistry: registry.Object);

        // 1. OrderCreated enriches from real SQLite invoice & warehouse
        await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);

        var orderBridge = published.OfType<MerchelloAutomateOrderCreatedNotification>().Single();
        orderBridge.OrderId.ShouldBe(order.Id);
        orderBridge.InvoiceId.ShouldBe(invoice.Id);
        orderBridge.InvoiceNumber.ShouldBe(invoice.InvoiceNumber);
        orderBridge.CustomerEmail.ShouldBe("bridge-buyer@example.com");
        orderBridge.ItemCount.ShouldBe(2);

        // 2. PaymentCreated derives InvoicePaid using real IPaymentService.GetInvoicePaymentStatusAsync()
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        var paidBridge = published.OfType<MerchelloAutomateInvoicePaidNotification>().Single();
        paidBridge.InvoiceId.ShouldBe(invoice.Id);
        paidBridge.PaymentId.ShouldBe(payment.Id);
        paidBridge.InvoiceNumber.ShouldBe(invoice.InvoiceNumber);
        paidBridge.AmountPaid.ShouldBe(invoice.Total);

        // 3. Recursion suppression silences publishing
        published.Clear();
        using (MerchelloAutomateRecursionContext.Suppress())
        {
            await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        }

        published.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessRefundAction_EnforcesRealSqliteRefundCapAndAntiSplit_AndPersistsUnderCap()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("refund-cap@example.com");
        var invoice = dataBuilder.CreateInvoice(customer.Email, total: 200m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.TotalInStoreCurrency = 200m;
        var payment = dataBuilder.CreatePayment(invoice, amount: 200m, currencyCode: "USD");
        payment.AmountInStoreCurrency = 200m;
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("automate-capped-support");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund],
            StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>
        {
            new MerchelloRefundCapGranularPermission { Permission = "cap:50|invoice" }
        });

        var workspaceId = Guid.NewGuid();
        var serviceAccountKey = Guid.NewGuid();
        var serviceAccount = new Mock<IUser>();
        serviceAccount.SetupGet(u => u.Key).Returns(serviceAccountKey);
        serviceAccount.SetupGet(u => u.Username).Returns("automate-capped-bot");
        serviceAccount.SetupGet(u => u.IsApproved).Returns(true);
        serviceAccount.SetupGet(u => u.IsLockedOut).Returns(false);
        serviceAccount.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        serviceAccount.SetupGet(u => u.Groups).Returns([group.Object]);

        var resolver = new Mock<IWorkspaceServiceAccountResolver>();
        resolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(serviceAccount.Object);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { AllowFinancialMutations = true });

        var authorizer = new MerchelloAutomateAuthorizer(
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            resolver.Object);

        var paymentService = fixture.GetService<IPaymentService>();

        var execCtx = new AutomationExecutionContext
        {
            ServiceAccountKey = serviceAccountKey,
            WorkspaceId = workspaceId,
            WorkspaceName = "Support Workspace",
            AutomationId = Guid.NewGuid(),
            AutomationName = "Automated Refund",
            RunId = Guid.NewGuid(),
            InitiatorType = TriggerInitiatorType.System,
            AllowedConnections = []
        };

        // 1. Over-cap ($100 > $50 cap) -> blocked
        var overCap = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(paymentService)
            .WithService<IMerchelloAutomateAuthorizer>(authorizer)
            .WithExecutionContext(execCtx)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = payment.Id.ToString(),
                Amount = "100",
                Reason = "Over cap test",
                IsManualRefund = true
            })
            .ExecuteAsync();

        overCap.Status.ShouldBe(ActionResultStatus.Failed);
        overCap.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);

        // 2. Under-cap ($25 <= $50 cap) -> succeeds & persists refund in SQLite
        var underCap = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(paymentService)
            .WithService<IMerchelloAutomateAuthorizer>(authorizer)
            .WithExecutionContext(execCtx)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = payment.Id.ToString(),
                Amount = "25",
                Reason = "Partial courtesy refund",
                IsManualRefund = true
            })
            .ExecuteAsync();

        underCap.Status.ShouldBe(ActionResultStatus.Success);
        underCap.OutputData.ShouldBeOfType<ProcessRefundActionOutput>().RefundAmount.ShouldBe(25m);

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(2);
        payments.ShouldContain(p => p.Amount == -25m && p.ParentPaymentId == payment.Id);

        // 3. Anti-split check ($25 already refunded + $30 requested = $55 > $50 cap) -> blocked
        var splitAttempt = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(paymentService)
            .WithService<IMerchelloAutomateAuthorizer>(authorizer)
            .WithExecutionContext(execCtx)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = payment.Id.ToString(),
                Amount = "30",
                Reason = "Second split refund",
                IsManualRefund = true
            })
            .ExecuteAsync();

        splitAttempt.Status.ShouldBe(ActionResultStatus.Failed);
        splitAttempt.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
    }

    [Fact]
    public async Task SearchInvoices_GetLowStockProducts_AndGetSalesSummary_QueryRealSqliteDatabase()
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("North Hub");
        var root = dataBuilder.CreateProductRoot("Low Stock Widget");
        var product = dataBuilder.CreateProduct("Low Stock Widget - S", root, price: 30m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 2, trackStock: true, reservedStock: 0, reorderPoint: 5);

        var invoice = dataBuilder.CreateInvoiceWithOrders(orderCount: 1, lineItemsPerOrder: 1, itemPrice: 100m);
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { MaxSearchResults = 25 });

        var search = await ActionTestHarness.For<SearchInvoicesAction>()
            .WithService(fixture.GetService<IInvoiceService>())
            .WithService(options.Object)
            .WithSettings(new SearchInvoicesActionSettings
            {
                Search = invoice.InvoiceNumber,
                MaxResults = 10
            })
            .ExecuteAsync();

        search.Status.ShouldBe(ActionResultStatus.Success);
        var searchOut = search.OutputData.ShouldBeOfType<SearchInvoicesActionOutput>();
        searchOut.ReturnedCount.ShouldBe(1);
        searchOut.Invoices[0].InvoiceId.ShouldBe(invoice.Id);

        var lowStock = await ActionTestHarness.For<GetLowStockProductsAction>()
            .WithService(fixture.GetService<IWarehouseService>())
            .WithService(options.Object)
            .WithSettings(new GetLowStockProductsActionSettings { WarehouseId = warehouse.Id.ToString() })
            .ExecuteAsync();

        lowStock.Status.ShouldBe(ActionResultStatus.Success);
        var lowOut = lowStock.OutputData.ShouldBeOfType<GetLowStockProductsActionOutput>();
        lowOut.ReturnedCount.ShouldBe(1);
        lowOut.Products[0].ProductId.ShouldBe(product.Id);

        var summary = await ActionTestHarness.For<GetSalesSummaryAction>()
            .WithService(fixture.GetService<IReportingService>())
            .WithService(fixture.GetService<IMerchelloStoreSettingsService>())
            .WithSettings(new GetSalesSummaryActionSettings { Period = "Today" })
            .ExecuteAsync();

        summary.Status.ShouldBe(ActionResultStatus.Success);
        var summaryOut = summary.OutputData.ShouldBeOfType<GetSalesSummaryActionOutput>();
        summaryOut.OrdersToday.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task BridgeHandler_CustomerErased_EmitsZeroPiiNotification()
    {
        var published = new List<INotification>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var registry = new Mock<ITriggerSubscriptionRegistry>();
        registry.Setup(r => r.HasSubscribersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            triggerSubscriptionRegistry: registry.Object);

        var customerId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await handler.HandleAsync(
            new CustomerErasedNotification(customerId, now, "admin@example.com", linkedMemberDeleted: true, invoicesPreservedAndScrubbed: 3),
            CancellationToken.None);

        var erased = published.OfType<MerchelloAutomateCustomerErasedNotification>().Single();
        erased.CustomerId.ShouldBe(customerId);
        erased.LinkedMemberDeleted.ShouldBeTrue();
        erased.InvoicesPreservedAndScrubbed.ShouldBe(3);
    }
}
