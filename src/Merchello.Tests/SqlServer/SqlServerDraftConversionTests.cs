using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Staff make the order from a draft order on several servers, while others change it and the buyer orders.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerDraftConversionTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public SqlServerDraftConversionTests(SqlServerFixture server)
    {
        _fixture = server.ResetServices();
        _store = new QuoteStore(_fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<bool, bool, int> Storms()
    {
        var storms = new TheoryData<bool, bool, int>();
        foreach (var seed in Enumerable.Range(1, 8))
        {
            storms.Add(false, false, seed);
            storms.Add(true, false, seed);
            storms.Add(false, true, seed);
            storms.Add(true, true, seed);
        }

        return storms;
    }

    [SqlServerTheory]
    [MemberData(nameof(Storms))]
    public async Task EverybodyAtTheSameMoment_OneOrder_PaidOnce_WithTheStockOfOneOrder(bool draftHoldsStock, bool isOpenAlready, int seed)
    {
        var random = new Random(seed * 6271);
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = draftHoldsStock);
        var basket = await _store.OpenLinkAsync(draft);
        if (isOpenAlready)
        {
            await _store.PlaceOrderAsync(basket);
        }

        var unexpected = new ConcurrentQueue<string>();
        var actions = new List<Func<IServiceProvider, Task>>
        {
            ConvertAsync, ConvertAsync, ConvertAsync,
            async services =>
            {
                var own = (await services.GetRequiredService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }))!;
                var placed = await _store.TryPlaceOrderAsync(own, services: services);
                if (placed.Success && random.Next(2) == 0)
                {
                    // The buyer orders on account
                    await using var db = _fixture.CreateDbContext();
                    await db.Invoices.Where(x => x.Id == placed.ResultObject!.Id && !x.IsCancelled)
                        .ExecuteUpdateAsync(x => x.SetProperty(i => i.PurchaseOrder, "PO-1"));
                }
            },
            async services => await services.GetRequiredService<IDraftOrderService>().UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto =>
            {
                dto.ReserveInventory = draftHoldsStock;
                dto.LineItems[0].UnitPrice = 444.44m;
            }))
        };

        await Task.WhenAll(actions.Select(action => (Action: action, Delay: random.Next(0, 60))).Select(x => Task.Run(async () =>
        {
            BeAnotherServer();
            await Task.Delay(x.Delay);
            try
            {
                using var scope = _fixture.CreateScope();
                await x.Action(scope.ServiceProvider);
            }
            catch (Exception ex) when (
                ex is DbUpdateConcurrencyException || ex.ToString().Contains("deadlock", StringComparison.OrdinalIgnoreCase))
            {
                // Losing the race is an answer too
            }
            catch (Exception ex)
            {
                unexpected.Enqueue(ex.ToString());
            }
        })));

        unexpected.ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        var after = await db.DraftOrders.AsNoTracking().SingleAsync(x => x.Id == draft.Id);
        var open = await db.Invoices.AsNoTracking().Include(x => x.Payments).Include(x => x.Orders).Where(x => !x.IsCancelled).ToListAsync();
        open.Count.ShouldBeLessThanOrEqualTo(1);
        (await db.Orders.AsNoTracking().Where(x => x.Invoice!.IsCancelled).ToListAsync()).ShouldAllBe(x => x.Status == OrderStatus.Cancelled);
        if (open.Count == 1)
        {
            open[0].Id.ShouldBe(after.ConvertedInvoiceId!.Value);
            (open[0].Total, open[0].Tax).ShouldBe((after.Total, after.Tax));
            open[0].Payments!.Count.ShouldBe(after.Status == DraftOrderStatus.Completed ? 1 : 0);
        }
        else
        {
            after.Status.ShouldNotBe(DraftOrderStatus.Completed);
        }

        // Until the buyer has paid, the draft order keeps the stock it holds next to that of the unpaid order
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == _store.ProductId)).ReservedStock
            .ShouldBe((open.Count * 3) + (after.ReserveInventory ? 3 : 0));

        async Task ConvertAsync(IServiceProvider services) =>
            await services.GetRequiredService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = true });
    }

    /// <summary>The locks of this process do not exist on another server, so act as if they are all held already.</summary>
    private static void BeAnotherServer()
    {
        foreach (var name in new[] { "DraftOrders.Services.DraftOrderLocks", "Checkout.Services.BasketCheckoutLocks", "Payments.Services.InvoicePaymentLocks" })
        {
            var locks = typeof(InvoiceService).Assembly.GetType($"Merchello.Core.{name}", throwOnError: true)!;
            var held = (AsyncLocal<ImmutableHashSet<int>?>)locks.GetField("HeldStripes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            held.Value = [.. Enumerable.Range(0, 512)];
        }
    }
}
