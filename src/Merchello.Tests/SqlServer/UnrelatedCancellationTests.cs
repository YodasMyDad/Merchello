using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Orders that have nothing in common are cancelled in the same moment. SQL Server reads a whole table when it has few
/// rows, so a cancellation that reads after it locked its own orders can wait for the orders of another one.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class UnrelatedCancellationTests(SqlServerFixture server)
{
    private const int Rounds = 30;

    [SqlServerTheory]
    [InlineData("invoice", 2, 0)]
    [InlineData("invoice", 4, 0)]
    [InlineData("invoice", 4, 1500)]
    [InlineData("order", 4, 0)]
    [InlineData("status", 4, 0)]
    public async Task CancellingUnrelatedOrdersAtOnce_DoesNotDeadlock(string cancelled, int atOnce, int otherInvoices)
    {
        var fixture = server.ResetServices();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var shipping = data.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 1000, reservedStock: Rounds * atOnce * 2);
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Codes",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = DiscountValueType.FixedAmount,
            Value = 1m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        fixture.DbContext.Add(discount);
        for (var i = 0; i < otherInvoices; i++)
        {
            data.CreateOrder(data.CreateInvoice($"other{i}@example.com", total: 10m), warehouse, shipping, OrderStatus.Completed);
        }

        await data.SaveChangesAsync();
        var failures = new ConcurrentBag<string>();
        List<Guid> codes = [];
        using var deadlocks = new SqlServerDeadlockCounter();
        for (var round = 0; round < Rounds; round++)
        {
            List<(Guid Invoice, Guid[] Orders)> all = [];
            for (var i = 0; i < atOnce; i++)
            {
                var invoice = data.CreateInvoice($"r{round}x{i}@example.com", total: 10m);
                Order[] orders =
                [
                    data.CreateOrder(invoice, warehouse, shipping, OrderStatus.Pending),
                    data.CreateOrder(invoice, warehouse, shipping, OrderStatus.Pending)
                ];
                foreach (var order in orders)
                {
                    data.CreateLineItem(order, product, quantity: 1);
                }

                var code = new DiscountCouponCode { DiscountId = discount.Id, Code = $"R{round}X{i}", RedemptionCount = 1, RedeemedInvoiceId = invoice.Id };
                fixture.DbContext.Add(code);
                fixture.DbContext.Add(new DiscountUsage
                {
                    Id = Guid.NewGuid(), DiscountId = discount.Id, InvoiceId = invoice.Id, DiscountCouponCodeId = code.Id, DateCreated = DateTime.UtcNow
                });
                codes.Add(code.Id);
                all.Add((invoice.Id, orders.Select(o => o.Id).ToArray()));
            }

            await data.SaveChangesAsync();
            await Task.WhenAll(all.Select(one => Together.StartRequest(async () =>
            {
                using var scope = fixture.CreateScope();
                try
                {
                    await CancelAsync(scope.ServiceProvider.GetRequiredService<IInvoiceService>(), cancelled, one.Invoice, one.Orders);
                }
                catch (Exception ex)
                {
                    failures.Add(ex.GetBaseException().Message);
                }

                return true;
            }))).WaitAsync(TimeSpan.FromSeconds(120));
        }

        failures.ShouldBeEmpty();
        deadlocks.Count.ShouldBe(0);
        await using var db = fixture.CreateDbContext();
        (await db.Orders.CountAsync(o => o.Status == OrderStatus.Cancelled)).ShouldBe(Rounds * atOnce * 2);
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(w => w.ProductId == product.Id)).ReservedStock.ShouldBe(0);
        if (cancelled != "status") // Changing the status of the last order leaves the invoice open
        {
            (await db.DiscountCouponCodes.CountAsync(c => codes.Contains(c.Id) && c.RedemptionCount == 0)).ShouldBe(codes.Count);
        }
    }

    private static async Task CancelAsync(IInvoiceService invoices, string cancelled, Guid invoiceId, Guid[] orderIds)
    {
        if (cancelled == "invoice")
        {
            (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoiceId, Reason = "Test" })).ResultObject.ShouldBe(2);
            return;
        }

        foreach (var orderId in orderIds)
        {
            var result = cancelled == "order"
                ? await invoices.CancelOrderAsync(orderId, "Test")
                : await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = OrderStatus.Cancelled });
            result.ResultObject.ShouldBeTrue();
        }
    }
}
