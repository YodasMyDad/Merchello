using Merchello.Automate.Actions.Fulfilment;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Actions.Orders;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Testing;
using Xunit;

namespace Merchello.Tests.Automate;

public class ActionArgumentTests
{
    /// <summary>
    /// An automation that loops over the invoices it found must not act on all invoices because of a typing mistake.
    /// </summary>
    [Theory]
    [InlineData("Payed", null, null)]
    [InlineData("99", null, null)]
    [InlineData(null, "Shipped", null)]
    [InlineData(null, null, "Canceled")]
    public async Task SearchInvoices_WithAnUnknownFilter_FailsInsteadOfFindingEverything(string? payment, string? fulfilment, string? cancellation)
    {
        var invoices = new Mock<IInvoiceService>(MockBehavior.Strict);

        var result = await ActionTestHarness.For<SearchInvoicesAction>()
            .WithService(invoices.Object)
            .WithSettings(new SearchInvoicesActionSettings
            {
                PaymentStatus = payment,
                FulfillmentStatus = fulfilment,
                CancellationStatus = cancellation
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.Exception!.Message.ShouldContain((payment ?? fulfilment ?? cancellation)!);
        result.Exception.Message.ShouldContain(payment is not null ? "Unpaid" : fulfilment is not null ? "Unfulfilled" : "Cancelled");
    }

    [Theory]
    [InlineData("99")]
    [InlineData("Lost")]
    public async Task UpdateShipmentStatus_WithAnUnknownStatus_NamesTheAllowedOnes(string status)
    {
        var result = await ActionTestHarness.For<UpdateShipmentStatusAction>()
            .WithService(new Mock<IShipmentService>(MockBehavior.Strict).Object)
            .WithSettings(new UpdateShipmentStatusActionSettings { ShipmentId = Guid.NewGuid().ToString(), NewStatus = status })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.Exception!.Message.ShouldContain("Delivered");
    }

    [Fact]
    public async Task UpdateOrderStatus_WithANumber_NamesTheAllowedOnes()
    {
        var result = await ActionTestHarness.For<UpdateOrderStatusAction>()
            .WithService(new Mock<IInvoiceService>(MockBehavior.Strict).Object)
            .WithSettings(new UpdateOrderStatusActionSettings { OrderId = Guid.NewGuid().ToString(), NewStatus = "99" })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.Exception!.Message.ShouldContain("Processing");
    }

    [Fact]
    public async Task AdjustStock_TimedOutAfterTheChange_DoesNotFailSoThatARetryChangesItAgain()
    {
        using var timeout = new CancellationTokenSource();
        var warehouses = new Mock<IWarehouseService>();
        warehouses.Setup(s => s.AdjustStock(It.IsAny<StockAdjustmentParameters>(), It.IsAny<CancellationToken>()))
            .Callback(timeout.Cancel)
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(s => s.GetAvailableStockAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, CancellationToken>((_, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(25);
            });

        var result = await ActionTestHarness.For<AdjustStockAction>()
            .WithService(warehouses.Object)
            .WithService(inventory.Object)
            .WithSettings(new AdjustStockActionSettings
            {
                ProductId = Guid.NewGuid().ToString(),
                WarehouseId = Guid.NewGuid().ToString(),
                Quantity = "5"
            })
            .ExecuteAsync(timeout.Token);

        result.Status.ShouldBe(ActionResultStatus.Success);
    }
}
