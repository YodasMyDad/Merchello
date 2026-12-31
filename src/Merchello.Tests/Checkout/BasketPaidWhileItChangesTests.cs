using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A payment settles while the shopper changes the same basket. That deletes the basket, and no change may add it again.
/// </summary>
[Collection("Integration Tests")]
public class BasketPaidWhileItChangesTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly HttpContext _request;
    private readonly CheckoutService _checkout;
    private Guid _paidBasketId;
    private int _settled;

    public BasketPaidWhileItChangesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _request = _fixture.MockHttpContext.HttpContext!;
        _request.Items.Clear();

        // The payment settles just before a basket is saved, or while a change of its items is being checked
        var attribution = new Mock<IOrderAttributionService>();
        attribution.Setup(x => x.ApplyToBasket(It.IsAny<Basket>())).Callback(Settle);
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(x => x.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .Callback(Settle).ReturnsAsync(false);
        publisher.Setup(x => x.PublishCancelableAsync(It.IsAny<BasketItemQuantityChangingNotification>(), It.IsAny<CancellationToken>()))
            .Callback(Settle).ReturnsAsync(false);
        publisher.Setup(x => x.PublishCancelableAsync(It.IsAny<BasketItemRemovingNotification>(), It.IsAny<CancellationToken>()))
            .Callback(Settle).ReturnsAsync(false);
        _checkout = ActivatorUtilities.CreateInstance<CheckoutService>(
            _fixture.GetService<IServiceProvider>(), attribution.Object, publisher.Object);
    }

    public void Dispose()
    {
        _request.Items.Clear();
        _request.Request.Headers.Remove("Cookie");
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Save_IsRefused()
    {
        var (basket, _) = await StartAsync();

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket }));

        await PaidBasketShouldBeGoneAsync();
    }

    [Fact]
    public async Task NewBasket_IsAddedOnce_AndUpdatedAfterThat()
    {
        var basket = _checkout.CreateBasket("USD", "$");

        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        basket.Currency = "EUR";
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        (await QueryAsync(db => db.Baskets.SingleAsync())).Currency.ShouldBe("EUR");
    }

    [Fact]
    public async Task AddedProduct_LandsInANewBasket()
    {
        var (_, product) = await StartAsync();

        await _checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = _checkout.CreateLineItem(product, 3) });

        await PaidBasketShouldBeGoneAsync();
        var newBasket = await QueryAsync(db => db.Baskets.SingleAsync());
        newBasket.LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(3);
        (await _checkout.GetBasket(new GetBasketParameters()))!.Id.ShouldBe(newBasket.Id);
        _request.Response.Headers.SetCookie.ToString().ShouldContain(newBasket.Id.ToString());
    }

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    public async Task ChangedQuantity_LeavesNoBasket(int quantity)
    {
        var (basket, _) = await StartAsync();

        await _checkout.UpdateLineItemQuantity(basket.LineItems[0].Id, quantity, "GB");

        await PaidBasketShouldBeGoneAsync();
        (await _checkout.GetBasket(new GetBasketParameters())).ShouldBeNull("the page may not show the paid items");
    }

    [Fact]
    public async Task RemovedItem_LeavesNoBasket()
    {
        var (basket, _) = await StartAsync();

        await _checkout.RemoveLineItem(basket.LineItems[0].Id, "GB");

        await PaidBasketShouldBeGoneAsync();
        (await _checkout.GetBasket(new GetBasketParameters())).ShouldBeNull("the page may not show the paid items");
    }

    [Fact]
    public async Task DiscountCode_GetsAClearAnswer()
    {
        await StartAsync();
        var discounts = new Mock<ICheckoutDiscountService>();
        discounts.Setup(x => x.ApplyDiscountCodeAsync(It.IsAny<Basket>(), "SAVE10", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string _, string? _, CancellationToken _) => new CrudResult<Basket> { ResultObject = b });
        var mapper = new Mock<ICheckoutDtoMapper>();
        mapper.Setup(x => x.MapBasketToDto(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>())).Returns(new CheckoutBasketDto());
        var controller = new CheckoutApiController(
            _checkout,
            _fixture.GetService<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            Mock.Of<ICheckoutMemberService>(),
            discounts.Object,
            Mock.Of<IAddressLookupService>(),
            new AtomicRateLimiter(),
            Mock.Of<IStorefrontContextService>(),
            mapper.Object,
            Mock.Of<ICurrencyConversionService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var answer = await controller.ApplyDiscount(new ApplyDiscountRequestDto { Code = "SAVE10" }, CancellationToken.None);

        answer.ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<ApplyDiscountResponseDto>().Message.ShouldBe("No basket found.");
        await PaidBasketShouldBeGoneAsync();
    }

    [Fact]
    public async Task OtherCurrency_GivesTheBasketBackUnsaved()
    {
        var (basket, _) = await StartAsync();
        Settle();

        var answer = await _checkout.EnsureBasketCurrencyAsync(
            new EnsureBasketCurrencyParameters { Basket = basket, CurrencyCode = "EUR", CurrencySymbol = "€" });

        answer.Id.ShouldBe(basket.Id);
        answer.Currency.ShouldBe("EUR");
        await PaidBasketShouldBeGoneAsync();
    }

    [Fact]
    public async Task OrderedAgain_LandsInANewBasket()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer();
        var invoice = data.CreateInvoice(customer.Email, total: 10m, customer: customer);
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct("Chair", price: 10m);
        data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 10);
        data.CreateLineItem(data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Standard", warehouse, 0m)), product, quantity: 2);
        await data.SaveChangesAsync();
        await StartAsync(customer.Id);
        var account = ActivatorUtilities.CreateInstance<CustomerAccountService>(_fixture.GetService<IServiceProvider>(), _checkout);

        var answer = await account.ReorderAsync(customer.Id, invoice.Id);

        answer.Success.ShouldBeTrue(answer.Message);
        await PaidBasketShouldBeGoneAsync();
        var newBasket = await QueryAsync(db => db.Baskets.SingleAsync());
        newBasket.Id.ShouldBe(answer.BasketId!.Value);
        var line = newBasket.LineItems.ShouldHaveSingleItem();
        line.ProductId.ShouldBe(product.Id);
        line.Quantity.ShouldBe(2);
    }

    /// <summary>A basket with one lamp, in the browser of this request.</summary>
    private async Task<(Basket Basket, Product Product)> StartAsync(Guid? customerId = null)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct("Lamp", price: 10m);
        data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 10);
        await data.SaveChangesAsync();
        var basket = data.CreateBasket(customerId, "USD", "$");
        basket.LineItems.Add(data.CreateBasketLineItem(product));
        await QueryAsync(async db =>
        {
            db.Baskets.Add(basket);
            return await db.SaveChangesAsync();
        });
        _fixture.DbContext.ChangeTracker.Clear();
        _request.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basket.Id}";
        _paidBasketId = basket.Id;
        return (await QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync()), product);
    }

    private void Settle() =>
        _settled += QueryAsync(db => db.Baskets.Where(b => b.Id == _paidBasketId).ExecuteDeleteAsync()).GetAwaiter().GetResult();

    private async Task PaidBasketShouldBeGoneAsync()
    {
        (await QueryAsync(db => db.Baskets.AnyAsync(b => b.Id == _paidBasketId))).ShouldBeFalse("the paid basket came back");
        _settled.ShouldBe(1, "the payment settles once, before the change is saved");
    }

    private async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        using var scope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }
}
