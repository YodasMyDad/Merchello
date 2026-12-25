using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The payment of a guest's basket settles while its owner signs in. That deletes the basket, and nothing may add it again.
/// </summary>
[Collection("Integration Tests")]
public class BasketPaidDuringSignInTests
{
    private readonly ServiceTestFixture _fixture;

    public BasketPaidDuringSignInTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaidBasket_DoesNotComeBack(bool hasOwnBasket)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer();
        var product = data.CreateProduct("Lamp", price: 10m);
        var invoice = data.CreateInvoiceWithOrders(1, 1, 10m);
        var guestBasket = data.CreateBasket();
        guestBasket.LineItems.Add(data.CreateBasketLineItem(product));
        invoice.BasketId = guestBasket.Id;
        await data.SaveChangesAsync();
        var ownBasket = data.CreateBasket(customer.Id);
        ownBasket.LineItems.Add(data.CreateBasketLineItem(product));
        List<Basket> baskets = hasOwnBasket ? [guestBasket, ownBasket] : [guestBasket];
        await QueryAsync(async db =>
        {
            db.Baskets.AddRange(baskets);
            return await db.SaveChangesAsync();
        });
        var attribution = new Mock<IOrderAttributionService>(); // Runs just before the basket is saved
        attribution.Setup(x => x.ApplyToBasket(It.IsAny<Basket>())).Callback(() =>
            QueryAsync(db => db.Baskets.Where(b => b.Id == guestBasket.Id).ExecuteDeleteAsync()).GetAwaiter().GetResult());
        var checkout = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.GetService<IServiceProvider>(), attribution.Object);
        var request = _fixture.MockHttpContext.HttpContext!;
        request.Items.Clear();
        request.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={guestBasket.Id}";
        try
        {
            var basket = await checkout.GetBasket(new GetBasketParameters { CustomerId = customer.Id });

            attribution.Verify(x => x.ApplyToBasket(It.IsAny<Basket>()), Times.Once);
            basket?.Id.ShouldBe(ownBasket.Id);
            (basket != null).ShouldBe(hasOwnBasket);
            (await QueryAsync(db => db.Baskets.Select(b => b.Id).ToListAsync())).ShouldBe(hasOwnBasket ? [ownBasket.Id] : []);
        }
        finally
        {
            request.Items.Clear();
            request.Request.Headers.Remove("Cookie");
        }
    }

    private async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        using var scope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }
}
