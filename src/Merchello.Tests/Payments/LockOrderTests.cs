using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A payment keeps its invoice locked while the gateway is asked. Work that starts at that moment and needs the same
/// invoice must not make the payment, or itself, wait for ever.
/// </summary>
[Collection("Integration Tests")]
public class LockOrderTests : IClassFixture<ServiceTestFixture>
{
    private const string Gateway = "gw";

    private readonly ServiceTestFixture _fixture;
    private readonly TaskCompletionSource _gatewayAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Two seconds are enough for the other request to get as far as it can.</summary>
    private TimeSpan _gatewayTime = TimeSpan.FromSeconds(2);

    public LockOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        UseSlowGateway();
    }

    [Fact]
    public async Task PaymentAndRestockOfTheSameBackorder_BothFinish()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var product = data.CreateProduct("Lamp", data.CreateProductRoot("Lamp", data.CreateTaxGroup("Zero", 0m)), 10m);
        data.CreateProductWarehouse(product, warehouse, stock: 0, reservedStock: 1).AllowBackorder = true;
        var invoice = data.CreateInvoice(total: 10m);
        invoice.DueDate = DateTime.UtcNow.AddDays(30); // Goes on without a payment, so the restock takes it as well
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Post", warehouse, fixedCost: 0m), OrderStatus.AwaitingStock);
        data.CreateLineItem(order, product, name: "Lamp", quantity: 1, amount: 10m, isTaxable: false, taxRate: 0m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var payment = PayAsync(invoice);
        await _gatewayAsked.Task;
        var restock = InRequestAsync((IWarehouseService warehouses) => warehouses.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            Adjustment = 5
        }));

        await Together.ShouldFinishAsync(("payment", payment), ("restock", restock));

        (await payment).Success.ShouldBeTrue();
        (await restock).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.Orders.SingleAsync(o => o.Id == order.Id)).Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await db.Payments.CountAsync(p => p.InvoiceId == invoice.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task PaymentWhileStaffMarkTheDraftAsPaid_BothFinish_AndItIsPaidOnce()
    {
        var (draftId, invoice) = await CreateUnpaidDraftInvoiceAsync();

        var payment = PayAsync(invoice);
        await _gatewayAsked.Task;
        var staff = InRequestAsync((IDraftOrderService drafts) =>
            drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draftId, MarkAsPaid = true }));

        await Together.ShouldFinishAsync(("payment", payment), ("staff", staff));

        (await payment).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.DraftOrders.SingleAsync(d => d.Id == draftId)).Status.ShouldBe(DraftOrderStatus.Completed);
    }

    [Fact]
    public async Task PaymentWhileTheOfferPageEnds_BothFinish()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var invoice = data.CreateInvoice(total: 10m);
        invoice.ExtendedData["PostPurchasePendingVaultProvider"] = Gateway;
        data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Post", warehouse, fixedCost: 0m), OrderStatus.ReadyToFulfill);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var payment = PayAsync(invoice);
        await _gatewayAsked.Task;
        var offers = InRequestAsync(async (IPostPurchaseUpsellService upsells) =>
        {
            await upsells.ClearPendingVaultAsync(invoice.Id);
            return true;
        });

        await Together.ShouldFinishAsync(("payment", payment), ("offers", offers));

        (await payment).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PaymentsRestocksCancellationsAndHoldsAtOnce_AllFinish_AndTheStockIsRight(int seed)
    {
        const int count = 8;
        _gatewayTime = TimeSpan.FromMilliseconds(100);
        var random = new Random(seed);
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var shipping = data.CreateShippingOption("Post", warehouse, fixedCost: 0m);
        var product = data.CreateProduct("Lamp", data.CreateProductRoot("Lamp", data.CreateTaxGroup("Zero", 0m)), 10m);
        data.CreateProductWarehouse(product, warehouse, stock: 0, reservedStock: count).AllowBackorder = true;
        List<(Invoice Invoice, Order Order)> orders = [];
        for (var i = 0; i < count; i++)
        {
            var invoice = data.CreateInvoice($"c{i}@example.com", total: 10m);
            invoice.DueDate = DateTime.UtcNow.AddDays(30);
            var order = data.CreateOrder(invoice, warehouse, shipping, OrderStatus.AwaitingStock);
            data.CreateLineItem(order, product, name: "Lamp", quantity: 1, amount: 10m, isTaxable: false, taxRate: 0m);
            orders.Add((invoice, order));
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        List<Func<(string, Task)>> work = [];
        List<Task<CrudResult<Payment>>> payments = [];
        for (var i = 0; i < count; i++)
        {
            var (invoice, order) = orders[i];
            work.Add(() =>
            {
                payments.Add(PayAsync(invoice));
                return ("payment", payments[^1]);
            });
            var kind = i % 4;
            work.Add(() => Disturb(kind, invoice, order));
        }

        var requests = work.OrderBy(_ => random.Next()).Select(start => start()).ToArray();
        await Together.ShouldFinishAsync(requests);

        await using var db = _fixture.CreateDbContext();
        (await db.Payments.CountAsync()).ShouldBe((await Task.WhenAll(payments)).Count(p => p.Success));
        var live = await db.Orders.CountAsync(o => o.Status != OrderStatus.Cancelled);
        (await db.ProductWarehouses.SingleAsync(w => w.ProductId == product.Id)).ReservedStock.ShouldBe(live);

        (string, Task) Disturb(int kind, Invoice invoice, Order order) => kind switch
        {
            0 => ("cancel order", InRequestAsync((IInvoiceService invoices) => invoices.CancelOrderAsync(order.Id, "Test"))),
            1 => ("cancel invoice", InRequestAsync((IInvoiceService invoices) =>
                invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" }))),
            2 => ("hold", InRequestAsync((IInvoiceService invoices) =>
                invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.OnHold }))),
            _ => ("restock", InRequestAsync((IWarehouseService warehouses) => warehouses.AdjustStock(new StockAdjustmentParameters
            {
                ProductId = product.Id,
                WarehouseId = warehouse.Id,
                Adjustment = 2
            })))
        };
    }

    private Task<CrudResult<Payment>> PayAsync(Invoice invoice) =>
        InRequestAsync((IPaymentService payments) => payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = Gateway,
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }));

    private Task<T> InRequestAsync<TService, T>(Func<TService, Task<T>> work)
        where TService : notnull =>
        Together.StartRequest(async () =>
        {
            using var scope = _fixture.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<TService>());
        });

    private void UseSlowGateway()
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Gateway, DisplayName = "Gateway", SupportsVaultedPayments = true });
        provider.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        provider.Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest request, CancellationToken _) =>
            {
                _gatewayAsked.TrySetResult();
                await Task.Delay(_gatewayTime);
                return PaymentResult.Completed(Guid.NewGuid().ToString("N"), request.Amount ?? 0m);
            });
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Gateway, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, new PaymentProviderSetting
            {
                ProviderAlias = Gateway,
                DisplayName = "Gateway",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));
    }

    private async Task<(Guid DraftId, Invoice Invoice)> CreateUnpaidDraftInvoiceAsync()
    {
        var currency = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        data.AddServiceRegion(warehouse, "GB");
        var shipping = data.CreateShippingOption("Post", warehouse, fixedCost: 0m);
        var customer = data.CreateCustomer("draft@example.com");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var draft = await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = currency,
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shipping.Id,
            BillingAddress = new AddressDto { Name = "B", AddressOne = "1", TownCity = "T", PostalCode = "AB1 2CD", CountryCode = "GB", Email = customer.Email },
            LineItems = [new CreateDraftOrderLineItemDto { WarehouseId = warehouse.Id, Sku = "X", Name = "X", Quantity = 1, UnitPrice = 100m, IsTaxable = false, LineItemType = LineItemType.Custom }]
        });
        draft.Success.ShouldBeTrue(string.Join("; ", draft.Messages.Select(m => m.Message)));
        var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id });
        converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return (draft.ResultObject.Id, converted.ResultObject!);
    }
}
