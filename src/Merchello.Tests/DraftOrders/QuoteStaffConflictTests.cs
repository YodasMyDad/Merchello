using System.Data.Common;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Staff save or delete the lines of a quote while its buyer reads them. SQL Server can then stop the buyer's query as the
/// victim of a deadlock, or the write of the order can find that a row changed. The buyer must not get an error for that.
/// </summary>
[Collection("Integration Tests")]
public class QuoteStaffConflictTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;
    private readonly DeadlockOnce _deadlock = new();

    public QuoteStaffConflictTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadingTheQuote_IsDoneAgain(bool isByLink)
    {
        var draft = await CreateAsync();
        await _store.OpenLinkAsync(draft);
        var token = (await _fixture.GetService<IDraftOrderService>().GetByIdAsync(draft.Id))!.PaymentLinkToken!;
        using var scope = _fixture.CreateScope();
        var drafts = Create<DraftOrderService>(scope);

        var read = await (isByLink ? drafts.GetByTokenAsync(token) : drafts.GetByIdAsync(draft.Id));

        _deadlock.Count.ShouldBe(1);
        read.ShouldNotBeNull().LineItems.Count.ShouldBe(draft.LineItems.Count);
    }

    [Fact]
    public async Task Ordering_IsDoneAgain()
    {
        var draft = await CreateAsync();
        var basket = await _store.OpenLinkAsync(draft);
        using var scope = _fixture.CreateScope();

        var order = await _store.TryPlaceOrderAsync(basket, invoices: Create<InvoiceService>(scope));

        _deadlock.Count.ShouldBe(1);
        order.Success.ShouldBeTrue(string.Join("; ", order.Messages.Select(x => x.Message)));
        order.ResultObject!.Total.ShouldBe(draft.Total);
    }

    /// <summary>A quote that was opened in version 2.14.2 has no terms in its basket yet.</summary>
    [Fact]
    public async Task AddingTheTermsToAnOlderBasket_IsDoneAgain()
    {
        var draft = await CreateAsync();
        Basket basket = await _store.OpenLinkAsync(draft);
        var data = basket.GetProtectedExtendedData();
        data.Remove("DraftQuote").ShouldBeTrue();
        basket.SetProtectedExtendedData(data);
        using var scope = _fixture.CreateScope();

        await Create<CheckoutService>(scope).CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });

        _deadlock.Count.ShouldBe(1);
        QuotedBasket.GetTerms(basket).ShouldNotBeNull();
        basket.Total.ShouldBe(draft.Total);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WritingTheOrder_IsDoneAgain(bool isDeadlock)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = true);
        var basket = await _store.OpenLinkAsync(draft);
        await _store.PlaceOrderAsync(basket); // The order that the new one replaces
        var conflict = new ConflictOnce(isDeadlock ? SqlServerDeadlock.CreateException() : new DbUpdateConcurrencyException("A row changed"));
        using var scope = _fixture.CreateScope();
        var invoices = ActivatorUtilities.CreateInstance<InvoiceService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, conflict));

        var order = await _store.TryPlaceOrderAsync(basket, invoices: invoices);

        conflict.Count.ShouldBe(1);
        order.Success.ShouldBeTrue(string.Join("; ", order.Messages.Select(x => x.Message)));
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(x => !x.IsCancelled)).Id.ShouldBe(order.ResultObject!.Id);
        (await db.DraftOrders.AsNoTracking().SingleAsync(x => x.Id == draft.Id)).ConvertedInvoiceId.ShouldBe(order.ResultObject.Id);
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == _store.ProductId)).ReservedStock.ShouldBe(3);
    }

    private Task<DraftOrder> CreateAsync() => _store.CreateQuoteAsync(false, false, "GBP", "shop rate");

    private T Create<T>(IServiceScope scope) =>
        ActivatorUtilities.CreateInstance<T>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, _deadlock));

    /// <summary>The first time an order is saved, it fails.</summary>
    private sealed class ConflictOnce(Exception failure) : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Count == 0 && eventData.Context!.ChangeTracker.Entries<Invoice>().Any(x => x.State == EntityState.Added) && Count++ == 0
                ? throw failure
                : ValueTask.FromResult(result);
    }

    /// <summary>The first query for the lines of a quote fails as SQL Server fails the victim of a deadlock.</summary>
    private sealed class DeadlockOnce : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Count == 0 && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("merchelloDraftOrderLineItems"))
            {
                Count++;
                throw SqlServerDeadlock.CreateException();
            }

            return ValueTask.FromResult(result);
        }
    }
}
