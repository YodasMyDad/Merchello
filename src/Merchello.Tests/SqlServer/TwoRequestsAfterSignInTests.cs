using System.Data.Common;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// A guest with a filled basket has just signed in, and the page sends two requests that need the basket.
/// Only SQL Server lets the second one write between the read and the write of the first; SQLite makes it wait.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class TwoRequestsAfterSignInTests(SqlServerFixture server)
{
    private readonly ServiceTestFixture _fixture = server.ResetServices();

    [SqlServerTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task BothRequestsGetTheBasket(bool hasOwnBasket, bool isSecondRequestAtTheSameMoment)
    {
        var shop = await CreateShopAsync(hasOwnBasket);
        Basket? shownToOther = null;
        var other = new BeforeFirstWriteOfBaskets(async () =>
            shownToOther = await RequestAsync(shop.GuestBasket.Id, shop.CustomerId));

        var shown = await RequestAsync(shop.GuestBasket.Id, shop.CustomerId, isSecondRequestAtTheSameMoment ? [other] : []);

        var basketId = (shop.OwnBasket ?? shop.GuestBasket).Id;
        Dictionary<Guid, int> expected = new() { [shop.Lamp.Id] = hasOwnBasket ? 2 : 1, [shop.Rug.Id] = 1 };
        if (isSecondRequestAtTheSameMoment)
        {
            shownToOther.ShouldNotBeNull("the other request ran in between");
            ShouldHold(shownToOther, basketId, shop.CustomerId, expected);
        }

        ShouldHold(shown, basketId, shop.CustomerId, expected);
        ShouldHold((await GetStoredAsync()).ShouldHaveSingleItem(), basketId, shop.CustomerId, expected);
    }

    [SqlServerFact]
    public async Task GuestBasketIsBeingPaidByThen_TheTwoStayApart()
    {
        var shop = await CreateShopAsync(hasOwnBasket: true);
        var other = new BeforeFirstWriteOfBaskets(async () =>
        {
            await using var db = _fixture.CreateDbContext();
            (await db.Invoices.SingleAsync()).BasketId = shop.GuestBasket.Id;
            (await db.Baskets.SingleAsync(b => b.Id == shop.GuestBasket.Id)).CustomerNote = "Ring twice";
            await db.SaveChangesAsync();
        });

        var shown = await RequestAsync(shop.GuestBasket.Id, shop.CustomerId, other);

        Dictionary<Guid, int> guestLines = new() { [shop.Lamp.Id] = 1, [shop.Rug.Id] = 1 };
        ShouldHold(shown, shop.GuestBasket.Id, shop.CustomerId, guestLines);
        var stored = await GetStoredAsync();
        stored.Count.ShouldBe(2);
        ShouldHold(stored.Single(b => b.Id == shop.GuestBasket.Id), shop.GuestBasket.Id, shop.CustomerId, guestLines);
        ShouldHold(
            stored.Single(b => b.Id == shop.OwnBasket!.Id),
            shop.OwnBasket!.Id,
            shop.CustomerId,
            new Dictionary<Guid, int> { [shop.Lamp.Id] = 1 });
    }

    private async Task<Shop> CreateShopAsync(bool hasOwnBasket)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer();
        var lamp = data.CreateProduct("Lamp", price: 10m);
        var rug = data.CreateProduct("Rug", price: 20m);
        data.CreateInvoiceWithOrders(1, 1, 30m);
        await data.SaveChangesAsync();
        var guestBasket = data.CreateBasket();
        guestBasket.LineItems.AddRange([data.CreateBasketLineItem(lamp), data.CreateBasketLineItem(rug)]);
        Basket? ownBasket = null;
        if (hasOwnBasket)
        {
            ownBasket = data.CreateBasket(customer.Id);
            ownBasket.LineItems.Add(data.CreateBasketLineItem(lamp));
        }

        await using var db = _fixture.CreateDbContext();
        db.Baskets.AddRange(new[] { guestBasket, ownBasket }.OfType<Basket>());
        await db.SaveChangesAsync();
        return new Shop(customer.Id, lamp, rug, guestBasket, ownBasket);
    }

    private static void ShouldHold(Basket? basket, Guid id, Guid customerId, Dictionary<Guid, int> quantities)
    {
        basket.ShouldNotBeNull();
        basket.Id.ShouldBe(id);
        basket.CustomerId.ShouldBe(customerId);
        basket.LineItems
            .Where(l => l.LineItemType == LineItemType.Product)
            .Select(l => (l.ProductId!.Value, l.Quantity))
            .ShouldBe(quantities.Select(q => (q.Key, q.Value)), ignoreOrder: true);
    }

    private async Task<List<Basket>> GetStoredAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Baskets.AsNoTracking().ToListAsync();
    }

    private async Task<Basket?> RequestAsync(Guid cookieBasketId, Guid customerId, params IInterceptor[] interceptors)
    {
        using var scope = _fixture.CreateScope();
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={cookieBasketId}";
        var checkout = ActivatorUtilities.CreateInstance<CheckoutService>(
            scope.ServiceProvider,
            InterceptedScopeProviderFactory.Create(_fixture, interceptors),
            new HttpContextAccessor { HttpContext = context });
        return await checkout.GetBasket(new GetBasketParameters { CustomerId = customerId });
    }

    private sealed record Shop(Guid CustomerId, Product Lamp, Product Rug, Basket GuestBasket, Basket? OwnBasket);

    private sealed class BeforeFirstWriteOfBaskets(Func<Task> otherRequest) : DbCommandInterceptor
    {
        private bool _isStarted;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var text = command.CommandText;
            if (!_isStarted &&
                (text.Contains("UPDATE [merchelloBaskets]", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("DELETE FROM [merchelloBaskets]", StringComparison.OrdinalIgnoreCase)))
            {
                _isStarted = true;
                Task work;
                using (ExecutionContext.SuppressFlow())
                {
                    work = Task.Run(otherRequest, cancellationToken);
                }

                await work.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
