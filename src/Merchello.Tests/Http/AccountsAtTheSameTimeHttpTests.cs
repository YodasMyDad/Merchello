using System.Text.Json;
using Merchello.Core.Locality.Dtos;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Several shoppers make an account and sign in at the same time. On SQLite, Umbraco waited for minutes when another write got
/// in between what it read about a member and what it saved.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class AccountsAtTheSameTimeHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Password = "Shopper!12345";
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task EverybodyGetsAnAnswer()
    {
        var shoppers = Enumerable.Range(0, 12).Select(_ => ShopAsync()).ToList();

        // Far more than they need, and far less than the ten minutes that Umbraco tried for
        await Task.WhenAll(shoppers).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private async Task ShopAsync()
    {
        for (var i = 0; i < 2; i++)
        {
            var email = $"shopper-{Guid.NewGuid():N}@example.com";
            var address = new AddressDto
            {
                Name = "Test Buyer", AddressOne = "1 High Street", TownCity = "Leeds", PostalCode = "LS1 1AA", CountryCode = "GB",
                Phone = "01130000000", Email = email
            };
            using var browser = site.CreateStorefrontClient();
            await AddProductAsync(browser);
            await _shop.PostOkAsync(browser, "/api/merchello/checkout/addresses", new
            {
                email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, password = Password
            });
            await ShouldBeSignedInAsync(browser);

            using var otherBrowser = site.CreateStorefrontClient();
            await AddProductAsync(otherBrowser);
            await _shop.PostOkAsync(otherBrowser, "/api/merchello/checkout/sign-in", new { email, password = Password });
            await ShouldBeSignedInAsync(otherBrowser);
        }
    }

    private Task AddProductAsync(HttpClient browser) =>
        _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });

    private async Task ShouldBeSignedInAsync(HttpClient browser)
    {
        JsonElement state = await _shop.GetStateAsync(browser);
        state.GetProperty("isLoggedIn").GetBoolean().ShouldBeTrue();
    }
}
