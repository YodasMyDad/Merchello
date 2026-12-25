using System.Text.Json;
using Merchello.Automate.Actions.Orders;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Testing;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// The post-purchase window may only release the hold it placed itself. Any other hold (staff, fraud review,
/// dispute, 3PL exception) must survive every shopper and timer path that ends the window.
/// </summary>
[Collection("Integration Tests")]
public class PostPurchaseHoldReleaseTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPostPurchaseUpsellService _postPurchaseService;
    private readonly IInvoiceService _invoiceService;

    public PostPurchaseHoldReleaseTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _postPurchaseService = fixture.GetService<IPostPurchaseUpsellService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
    }

    /// <summary>Every shopper-reachable or automatic path that ends a post-purchase window.</summary>
    public enum ReleaseTrigger
    {
        Skip,
        ExpiryJob,
        LoadOffersAfterExpiry,
        LoadOffersWithNoneEligible,
        VaultingFailed
    }

    public static TheoryData<ReleaseTrigger> AllTriggers => new(Enum.GetValues<ReleaseTrigger>());

    [Fact]
    public async Task Skip_OrderHeldByStaffWithoutPostPurchaseWindow_StaysOnHold()
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);

        await _postPurchaseService.SkipUpsellsAsync(invoice.Id);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_PostPurchaseHoldOnly_RestoresOriginalStatus(ReleaseTrigger trigger)
    {
        // The metadata is written exactly as earlier Merchello versions stored it, so this also covers
        // orders that are on a post-purchase hold while the store upgrades.
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await GetInvoiceAsync(invoice.Id)).ExtendedData.Keys
            .ShouldNotContain(k => k.StartsWith("PostPurchase", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_InvoiceWithManualAndPostPurchaseHolds_ReleasesOnlyThePostPurchaseHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold, OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.Processing));

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.Processing);
        (await GetStatusAsync(orders[1].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_StaffPlacedHoldDuringWindow_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));
        await SetStatusAsync(orders[0].Id, OrderStatus.OnHold);

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_StaffReleasedThenHeldAgainDuringWindow_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));
        await SetStatusAsync(orders[0].Id, OrderStatus.ReadyToFulfill);
        await SetStatusAsync(orders[0].Id, OrderStatus.OnHold);

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_StaffAssignedCustomHoldStatusDuringWindow_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));

        // The backoffice places holds by assigning a custom status that maps to OnHold.
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var fraudReview = await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "fraud-review",
            Name = "Fraud review",
            MappedOrderStatus = OrderStatus.OnHold
        });
        fraudReview.Success.ShouldBeTrue();
        var assigned = await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = orders[0].Id,
            CustomOrderStatusId = fraudReview.ResultObject!.Id,
            SyncMappedOrderStatus = true
        });
        assigned.Success.ShouldBeTrue();

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task Release_StaffAssignedCustomHoldStatusAsLabelOnly_StaysOnHold()
    {
        // The order page assigns the status without asking for the core status to follow.
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, ReleaseTrigger.ExpiryJob, (orders[0].Id, OrderStatus.ReadyToFulfill));
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var fraudReview = await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "fraud-review",
            Name = "Fraud review",
            MappedOrderStatus = OrderStatus.OnHold
        });
        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = orders[0].Id,
            CustomOrderStatusId = fraudReview.ResultObject!.Id
        })).Success.ShouldBeTrue();
        // Taking the label off again must not hand the hold back.
        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters { OrderId = orders[0].Id }))
            .Success.ShouldBeTrue();

        await EndWindowAsync(invoice.Id, ReleaseTrigger.ExpiryJob);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task Release_DisputeOpenedAndWonDuringWindow_StaysOnHoldForStaff()
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, ReleaseTrigger.ExpiryJob, (orders[0].Id, OrderStatus.ReadyToFulfill));
        await new PaymentDisputeOrderHoldHandler(_invoiceService, NullLogger<PaymentDisputeOrderHoldHandler>.Instance)
            .HandleAsync(new PaymentDisputeOpenedNotification(new Payment { InvoiceId = invoice.Id }, "dp_1", "fraudulent"), CancellationToken.None);

        await EndWindowAsync(invoice.Id, ReleaseTrigger.ExpiryJob);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_PaymentDisputedDuringWindow_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));

        var paymentService = _fixture.GetService<IPaymentService>();
        var recorded = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = "txn_disputed",
            Amount = invoice.Total
        });
        recorded.Success.ShouldBeTrue();
        var disputed = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "manual",
            DisputeId = "dp_1",
            OriginalTransactionId = "txn_disputed",
            InvoiceId = invoice.Id
        });
        disputed.Success.ShouldBeTrue();

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_OrderHeldByFulfilmentProvider_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));
        await _fixture.DbContext.Orders
            .Where(o => o.Id == orders[0].Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FulfilmentProviderReference, "SB-1"));
        (await _fixture.GetService<IFulfilmentService>().ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "SB-1",
            ProviderStatus = "on-hold",
            MappedStatus = OrderStatus.OnHold,
            StatusDate = DateTime.UtcNow
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task ReleaseExpiredHoldsAsync_WindowKeysLostButHoldRecorded_ReleasesTheOrder()
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await UpdateExtendedDataAsync(invoice.Id, data =>
            data["PostPurchaseOriginalOrderStatus"] = SerializeStatuses((orders[0].Id, OrderStatus.ReadyToFulfill)));

        (await _postPurchaseService.ReleaseExpiredHoldsAsync()).ShouldBe(1);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Theory]
    [MemberData(nameof(AllTriggers))]
    public async Task Release_AutomationPlacedHoldDuringWindow_StaysOnHold(ReleaseTrigger trigger)
    {
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, trigger, (orders[0].Id, OrderStatus.ReadyToFulfill));

        // First run takes the hold over; a repeat finds a lasting hold and does nothing.
        (await PlaceHoldByAutomationAsync(orders[0].Id)).ShouldBeTrue();
        (await PlaceHoldByAutomationAsync(orders[0].Id)).ShouldBeFalse();

        await EndWindowAsync(invoice.Id, trigger);

        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task Release_StaffHoldPlacedAfterTheReleaseWasDecided_IsRejected()
    {
        // The window already chose to release the order when staff take the hold over.
        var (invoice, orders) = await CreateInvoiceAsync(OrderStatus.OnHold);
        await OpenWindowAsync(invoice.Id, ReleaseTrigger.Skip, (orders[0].Id, OrderStatus.ReadyToFulfill));
        await SetStatusAsync(orders[0].Id, OrderStatus.OnHold);

        var result = await _invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orders[0].Id,
            NewStatus = OrderStatus.ReadyToFulfill,
            ExpectedCurrentStatus = OrderStatus.OnHold,
            RequestedBy = OrderHoldOwner.PostPurchase
        });

        result.ResultObject.ShouldBeFalse();
        (await GetStatusAsync(orders[0].Id)).ShouldBe(OrderStatus.OnHold);
    }

    private async Task EndWindowAsync(Guid invoiceId, ReleaseTrigger trigger)
    {
        switch (trigger)
        {
            case ReleaseTrigger.Skip:
                (await _postPurchaseService.SkipUpsellsAsync(invoiceId)).Success.ShouldBeTrue();
                break;
            case ReleaseTrigger.ExpiryJob:
                await _postPurchaseService.ReleaseExpiredHoldsAsync();
                break;
            case ReleaseTrigger.VaultingFailed:
                await _postPurchaseService.ClearPendingVaultAsync(invoiceId);
                break;
            default:
                await _postPurchaseService.GetAvailableUpsellsAsync(invoiceId);
                break;
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task OpenWindowAsync(
        Guid invoiceId,
        ReleaseTrigger trigger,
        params (Guid OrderId, OrderStatus OriginalStatus)[] heldOrders)
    {
        var expired = trigger is ReleaseTrigger.ExpiryJob or ReleaseTrigger.LoadOffersAfterExpiry;
        var windowEnd = DateTime.UtcNow.AddMinutes(expired ? -1 : 10);
        var savedMethodId = _fixture.DbContext.SavedPaymentMethods.AsNoTracking().Single().Id;

        return UpdateExtendedDataAsync(invoiceId, data =>
        {
            if (trigger == ReleaseTrigger.VaultingFailed)
            {
                data["PostPurchasePendingVaultProvider"] = "stripe";
            }
            else
            {
                data["PostPurchaseEligible"] = true;
                data["PostPurchaseSavedMethodId"] = savedMethodId.ToString();
            }

            data["PostPurchaseWindowStartUtc"] = windowEnd.AddMinutes(-5).ToString("O");
            data["PostPurchaseWindowEndsUtc"] = windowEnd.ToString("O");
            data["PostPurchaseProviderAlias"] = "stripe";
            data["PostPurchaseOriginalOrderStatus"] = SerializeStatuses(heldOrders);
        });
    }

    private static string SerializeStatuses(params (Guid OrderId, OrderStatus OriginalStatus)[] heldOrders) =>
        JsonSerializer.Serialize(heldOrders.ToDictionary(o => o.OrderId, o => o.OriginalStatus));

    private async Task UpdateExtendedDataAsync(Guid invoiceId, Action<Dictionary<string, object>> mutate)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoiceId);
        mutate(invoice.ExtendedData);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<(Invoice Invoice, List<Order> Orders)> CreateInvoiceAsync(params OrderStatus[] orderStatuses)
    {
        var builder = _fixture.CreateDataBuilder();
        Warehouse warehouse = builder.CreateWarehouse("Hold Warehouse", "GB");
        var customer = builder.CreateCustomer("holds@example.com");
        builder.CreateSavedPaymentMethod(customer, expiryYear: DateTime.UtcNow.Year + 2, isDefault: true);
        var invoice = builder.CreateInvoice(total: 100m, customer: customer);
        var orders = orderStatuses.Select(status => builder.CreateOrder(invoice, warehouse, status: status)).ToList();
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, orders);
    }

    private async Task<bool> PlaceHoldByAutomationAsync(Guid orderId)
    {
        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(_invoiceService)
            .WithService(_fixture.GetService<IOrderHoldService>())
            .WithSettings(new UpdateOrderStatusActionSettings
            {
                OrderId = orderId.ToString(),
                NewStatus = nameof(OrderStatus.OnHold)
            })
            .ExecuteAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        result.Status.ShouldBe(ActionResultStatus.Success);
        return result.OutputData.ShouldBeOfType<UpdateOrderStatusActionOutput>().Changed;
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        // No reason is given, so nothing in the order's notes records who placed the hold.
        var result = await _invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orderId,
            NewStatus = status
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<OrderStatus> GetStatusAsync(Guid orderId) =>
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status;

    private async Task<Invoice> GetInvoiceAsync(Guid invoiceId) =>
        await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
}
