using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Until 2.17 the default store kept its carts in the cookie without a store key. Its shoppers still have their cart after the
/// upgrade, and no other store gets it.
/// </summary>
[Collection("Integration Tests")]
public class OldBasketCookieTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string OldCookie = Constants.Cookies.BasketId;
    private const string NewCookie = $"{Constants.Cookies.BasketId}_uk";

    private readonly ServiceTestFixture _fixture;
    private readonly HttpContext _request;
    private readonly MerchelloStore _first = NewStore("default");
    private readonly MerchelloStore _uk = NewStore("uk");

    public OldBasketCookieTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _request = _fixture.MockHttpContext.HttpContext!;
        _fixture.DbContext.MerchelloStores.AddRange(_first, _uk);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _request.Items.Clear();
        _request.Request.Headers.Remove("Cookie");
        _request.Response.Headers.Remove("Set-Cookie");
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CartOfTheDefaultStore_IsKept_UnderItsNewName()
    {
        var basket = await AddBasketAsync(_uk);
        Visit(_uk, isDefaultStore: true, $"{OldCookie}={basket.Id}");

        (await GetBasketAsync()).ShouldNotBeNull().Id.ShouldBe(basket.Id);

        var cookies = _request.Response.Headers.SetCookie.Select(c => c!).ToList();
        cookies.ShouldContain(c => c.StartsWith($"{NewCookie}={basket.Id}"));
        // Signing out only gives up the new one, so the old one must not bring the cart back
        cookies.ShouldContain(c => c.StartsWith($"{OldCookie}=;"));
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("uk", false)]
    public async Task CartOfAnotherStore_OrForAStoreThatIsNotTheDefault_IsLeftAlone(string storeOfBasket, bool isDefaultStore)
    {
        var basket = await AddBasketAsync(storeOfBasket == "uk" ? _uk : _first);
        Visit(_uk, isDefaultStore, $"{OldCookie}={basket.Id}");

        (await GetBasketAsync()).ShouldBeNull();

        _request.Response.Headers.SetCookie.ShouldBeEmpty();
    }

    [Fact]
    public async Task CartUnderTheNewName_ComesFirst()
    {
        var old = await AddBasketAsync(_uk);
        var current = await AddBasketAsync(_uk);
        Visit(_uk, isDefaultStore: true, $"{OldCookie}={old.Id}; {NewCookie}={current.Id}");

        (await GetBasketAsync()).ShouldNotBeNull().Id.ShouldBe(current.Id);

        _request.Response.Headers.SetCookie.ShouldBeEmpty();
    }

    private void Visit(MerchelloStore store, bool isDefaultStore, string cookies)
    {
        _request.Items.Clear();
        _request.Response.Headers.Remove("Set-Cookie");
        _request.Request.Headers.Cookie = cookies;
        ((StoreContext)_fixture.GetService<IStoreContext>()).SetStore(store.Id, store.StoreKey, isDefaultStore, isMultiStoreActive: true);
    }

    private Task<Basket?> GetBasketAsync() => _fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters());

    private async Task<Basket> AddBasketAsync(MerchelloStore store)
    {
        var data = _fixture.CreateDataBuilder();
        var product = data.CreateProduct($"Lamp {Guid.NewGuid():N}", price: 10m);
        var basket = data.CreateBasket();
        basket.StoreId = store.Id;
        basket.LineItems.Add(data.CreateBasketLineItem(product));
        await data.SaveChangesAsync();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return basket;
    }

    private static MerchelloStore NewStore(string key) => new() { StoreKey = key, DisplayName = key, StoreName = key, IsActive = true, IsDefault = key == "uk" };
}
