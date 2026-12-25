using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data.Common;
using System.Reflection;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Buyers and staff who work on one quote at the same moment, on one server or on several.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerQuoteTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public SqlServerQuoteTests(SqlServerFixture server)
    {
        _fixture = server.ResetServices();
        _store = new QuoteStore(_fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<bool, bool, int> Storms()
    {
        var storms = new TheoryData<bool, bool, int>();
        foreach (var seed in Enumerable.Range(1, 12))
        {
            storms.Add(false, true, seed);
            storms.Add(true, false, seed);
            storms.Add(true, true, seed);
        }

        return storms;
    }

    [SqlServerFact]
    public async Task StaffRaiseThePriceOnAnotherServer_WhileTheBuyerPays_TheOldPriceIsNotCharged()
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "typed rate");
        var basket = await _store.OpenLinkAsync(draft);
        var staff = new BeforeUpdateOf("[merchelloDraftOrders]", () => ChangePriceAsync(draft.Id, 444.44m));
        using var scope = _fixture.CreateScope();
        var invoices = ActivatorUtilities.CreateInstance<InvoiceService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, staff));

        var created = await _store.TryPlaceOrderAsync(basket, invoices: invoices);

        (await staff.Work.WaitAsync(TimeSpan.FromSeconds(60))).ShouldBeTrue("staff changed the price before the order was made");
        created.Success.ShouldBeFalse($"charged {created.ResultObject?.Total}, quoted {draft.Total} before");
        created.Messages.ShouldContain(x => x.Message!.Contains("reload your payment link"));
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);
        (await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft))).Total.ShouldBeGreaterThan(draft.Total);
    }

    /// <summary>The buyer changes the address in two tabs and pays in two others, while staff can change the price.</summary>
    [SqlServerTheory]
    [MemberData(nameof(Storms))]
    public async Task AddressChanges_Payments_AndStaffChanges_AtTheSameMoment_MakeOneCorrectOrder(bool areOnManyServers, bool isPriceChanged, int seed)
    {
        var random = new Random(seed * 31337);
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var basketId = (await _store.OpenLinkAsync(draft)).Id;
        var countries = new[] { "GB", "DE", "NO", "US" };
        var failures = new ConcurrentQueue<string>();
        var actions = new List<Func<Task>>();
        for (var tab = 0; tab < 2; tab++)
        {
            var route = Enumerable.Range(0, 5).Select(_ => countries[random.Next(countries.Length)]).ToList();
            actions.Add(async () =>
            {
                foreach (var country in route)
                {
                    await AttemptAsync(async services =>
                    {
                        var checkout = services.GetRequiredService<ICheckoutService>();
                        var basket = (await checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }))!;
                        await _store.MoveAsync(basket, QuoteStore.Address(country), services: services);
                        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
                    });
                }
            });
            actions.Add(async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    await AttemptAsync(async services =>
                    {
                        var basket = (await services.GetRequiredService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }))!;
                        var shown = QuotedBasket.GetTerms(basket)!.Payable!;
                        var country = basket.ShippingAddress.CountryCode;
                        var made = await _store.TryPlaceOrderAsync(basket, services: services);
                        if (made.Success)
                        {
                            (made.ResultObject!.Total, made.ResultObject.Tax, made.ResultObject.ShippingAddress.CountryCode)
                                .ShouldBe((shown.Total, shown.Tax, country), "charged as shown");
                        }
                    });
                }
            });
        }

        if (isPriceChanged)
        {
            actions.Add(async () =>
            {
                foreach (var price in new[] { 444.44m, 555.55m })
                {
                    await AttemptAsync(services => ChangePriceAsync(draft.Id, price, services));
                }
            });
        }

        await Task.WhenAll(actions.Select(action => Task.Run(async () =>
        {
            if (areOnManyServers)
            {
                BeAnotherServer();
            }

            await action();
        })));

        failures.ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        var after = await db.DraftOrders.AsNoTracking().SingleAsync(x => x.Id == draft.Id);
        var invoices = await db.Invoices.AsNoTracking()
            .Include(x => x.Orders!).ThenInclude(x => x.LineItems)
            .Where(x => !x.IsDeleted && !x.IsCancelled)
            .ToListAsync();
        invoices.Count.ShouldBeLessThanOrEqualTo(1);
        foreach (var invoice in invoices)
        {
            invoice.Id.ShouldBe(after.ConvertedInvoiceId!.Value);
            (invoice.Total - invoice.Tax).ShouldBe(after.Total - after.Tax, "the order has the price staff see in the draft");
            decimal? rate = invoice.ShippingAddress.CountryCode switch { "GB" => 0.2m, "DE" => 0.19m, "NO" => 0m, _ => null };
            if (rate != null)
            {
                var goods = invoice.Orders!.SelectMany(x => x.LineItems!).Where(x => x.Amount > 0m).Sum(x => x.Amount * x.Quantity) - draft.DiscountAmount;
                invoice.Tax.ShouldBe((goods + draft.ShippingAmount) * rate.Value, 0.02m, "taxed for its own address");
            }
        }

        async Task AttemptAsync(Func<IServiceProvider, Task> work)
        {
            try
            {
                using var scope = _fixture.CreateScope();
                await work(scope.ServiceProvider);
            }
            catch (Exception ex) when (ex is not ShouldAssertException)
            {
                // Losing the race is an answer that checkout gives too
                if (ex is not DbUpdateConcurrencyException && !ex.ToString().Contains("deadlock", StringComparison.OrdinalIgnoreCase))
                {
                    failures.Enqueue(ex.ToString());
                }
            }
        }
    }

    /// <summary>Staff delete the quote on another server while its buyer opens it and orders. The buyer gets an answer, never an error.</summary>
    [SqlServerFact]
    public async Task StaffDeleteTheQuote_WhileTheBuyerOrders_TheBuyerGetsAnAnswer()
    {
        var failures = new ConcurrentQueue<string>();
        for (var round = 0; round < 60; round++)
        {
            var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = true);
            var basket = await _store.OpenLinkAsync(draft);
            using var deleted = new CancellationTokenSource();
            var pages = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                while (!deleted.IsCancellationRequested)
                {
                    await AttemptAsync(services => services.GetRequiredService<IDraftOrderService>().GetByIdAsync(draft.Id));
                }
            }));
            var buyer = Task.Run(async () =>
            {
                BeAnotherServer();
                await AttemptAsync(services => _store.TryPlaceOrderAsync(basket, services: services));
            });
            await Task.Delay(round % 20 * 5);
            await AttemptAsync(services => services.GetRequiredService<IDraftOrderService>().DeleteAsync(draft.Id));
            await deleted.CancelAsync();
            await Task.WhenAll([.. pages, buyer]);
        }

        failures.GroupBy(x => x).Select(x => $"{x.Count()} x {x.Key}").ShouldBeEmpty();

        async Task AttemptAsync(Func<IServiceProvider, Task> work)
        {
            try
            {
                using var scope = _fixture.CreateScope();
                await work(scope.ServiceProvider);
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex.ToString());
            }
        }
    }

    private async Task<bool> ChangePriceAsync(Guid draftId, decimal price, IServiceProvider? services = null)
    {
        using var scope = _fixture.CreateScope();
        var drafts = (services ?? scope.ServiceProvider).GetRequiredService<IDraftOrderService>();
        var draft = (await drafts.GetByIdAsync(draftId))!;
        return (await drafts.UpdateAsync(draftId, new CreateDraftOrderDto
        {
            CustomerEmail = draft.CustomerEmail!, CurrencyCode = draft.CurrencyCode,
            BillingAddress = QuoteStore.Address("GB"), ShippingAddress = QuoteStore.Address("GB"), ShippingSameAsBilling = false,
            SelectedShippingOptionId = draft.SelectedShippingOptionId, ShippingAmount = draft.ShippingAmount, DiscountAmount = draft.DiscountAmount,
            LineItems = draft.LineItems.OrderBy(x => x.SortOrder).Select(x => new CreateDraftOrderLineItemDto
            {
                ProductId = x.ProductId, WarehouseId = x.WarehouseId, Sku = x.Sku!, Name = x.Name!, Quantity = x.Quantity,
                UnitPrice = x.ProductId.HasValue ? price : x.UnitPrice, IsTaxable = true, TaxGroupId = x.TaxGroupId, LineItemType = x.LineItemType
            }).ToList()
        })).Success;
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

    /// <summary>Does something on another server, just before this one updates a table for the first time.</summary>
    private sealed class BeforeUpdateOf(string table, Func<Task<bool>> work) : DbCommandInterceptor
    {
        public Task<bool> Work { get; private set; } = Task.FromResult(false);

        private bool _isStarted;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_isStarted &&
                command.CommandText.Contains("UPDATE", StringComparison.Ordinal) &&
                command.CommandText.Contains(table, StringComparison.Ordinal))
            {
                _isStarted = true;
                using (ExecutionContext.SuppressFlow())
                {
                    Work = Task.Run(() =>
                    {
                        BeAnotherServer();
                        return work();
                    });
                }

                await Task.WhenAny(Work, Task.Delay(TimeSpan.FromSeconds(8), cancellationToken));
            }

            return result;
        }
    }
}
