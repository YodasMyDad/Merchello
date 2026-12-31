using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.Http;

/// <summary>
/// A shop whose market for Norway sells a lamp for 7,500 yen, while kroner are the usual currency of Norway. The
/// lamp is 50 in the store's currency elsewhere. Sweden has no market. The site has a published page, so that the
/// checkout page can be loaded.
/// </summary>
public sealed class YenMarketShop(MerchelloHttpFixture site)
{
    public const string Country = "NO";
    public const string CountryWithoutMarket = "SE";
    public const string Currency = "JPY";
    public const decimal LampPrice = 7500m;

    private readonly QuoteShop _requests = new(site);
    private ExchangeRateSnapshot? _ratesBefore;
    private Guid _marketId;
    private Guid _priceListId;
    private int _contentTypeId;

    public Product Lamp { get; private set; } = null!;

    /// <summary>A place in Norway to collect the lamp.</summary>
    public Guid PickupWarehouseId { get; private set; }

    public string StoreCurrency { get; private set; } = null!;

    public async Task OpenAsync()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse($"Yen {id}", Country);
            warehouse.AllowLocalPickup = true;
            PickupWarehouseId = warehouse.Id;
            data.AddServiceRegion(warehouse, Country);
            data.AddServiceRegion(warehouse, CountryWithoutMarket);
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
            var root = data.CreateProductRoot($"Lamp {id}", data.CreateTaxGroup($"No tax {id}", 0m));
            Lamp = data.CreateProduct($"Lamp {id}", root, price: 50m);
            Lamp.Sku = $"LAMP-{id}";
            data.AddWarehouseToProductRoot(root, warehouse);
            data.CreateProductWarehouse(Lamp, warehouse, stock: 500);
        });
        await _requests.UseAsync<ICacheService, bool>(async cache =>
        {
            await cache.RemoveByTagAsync(Constants.CacheTags.Locations); // Seeding does not tell the site about new delivery countries
            return true;
        });
        StoreCurrency = await _requests.UseAsync<IMerchelloStoreSettingsService, string>(async settings =>
            (await settings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode);
        _ratesBefore = await _requests.UseAsync<IExchangeRateCache, ExchangeRateSnapshot?>(async rates =>
        {
            var before = await rates.GetSnapshotAsync();
            await rates.SetSnapshotAsync(new ExchangeRateSnapshot(
                "test", StoreCurrency, new Dictionary<string, decimal> { [Currency] = 160m, ["NOK"] = 11m, ["SEK"] = 10m, ["EUR"] = 0.9m }, DateTime.UtcNow));
            return before;
        });
        _marketId = await _requests.UseAsync<IMarketService, Guid>(async markets => (await markets.CreateMarketAsync(new CreateMarketDto
        {
            Name = $"Norway {id}", Alias = $"norway-{id}", CurrencyCode = Currency, CountryCodes = [Country], PricesIncludeTax = false, IsActive = true
        })).ResultObject!.Id);
        _priceListId = await _requests.UseAsync<IPriceListService, Guid>(async lists =>
        {
            var list = (await lists.CreatePriceListAsync(new CreatePriceListDto
            {
                Name = $"Norway {id}", Alias = $"norway-{id}", CurrencyCode = Currency, IsActive = true,
                Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = _marketId }]
            })).ResultObject!;
            (await lists.UpsertEntriesAsync(list.Id,
                [new UpsertPriceListEntryDto { ProductId = Lamp.Id, CurrencyCode = Currency, Price = LampPrice, MinQuantity = 1 }])).Success.ShouldBeTrue();
            return list.Id;
        });
        await PublishPageAsync(id);
    }

    /// <summary>Takes away what other tests would notice.</summary>
    public async Task CloseAsync()
    {
        await _requests.RestoreRatesAsync(_ratesBefore);
        await _requests.UseAsync<IPriceListService, bool>(async lists => (await lists.DeletePriceListAsync(_priceListId)).Success);
        await _requests.UseAsync<IMarketService, bool>(async markets => (await markets.DeleteMarketAsync(_marketId)).Success);
        await _requests.UseAsync<IContentTypeService, bool>(types =>
        {
            types.Delete(types.Get(_contentTypeId)!);
            return Task.FromResult(true);
        });
    }

    /// <summary>A browser of a shopper who chose a country in the storefront and has a lamp in the basket.</summary>
    public async Task<HttpClient> StartShoppingAsync(string country = Country)
    {
        var browser = site.CreateStorefrontClient();
        await FillBasketAsync(browser, country);
        return browser;
    }

    public async Task FillBasketAsync(HttpClient browser, string country)
    {
        await PostAsync(browser, "storefront/shipping/country", new { countryCode = country });
        await PostAsync(browser, "storefront/basket/add", new { productId = Lamp.Id, quantity = 1 });
    }

    public Task<JsonElement> PostAsync(HttpClient browser, string url, object body) =>
        _requests.PostOkAsync(browser, $"/api/merchello/{url}", body);

    public async Task<JsonElement> GetAsync(HttpClient browser, string url)
    {
        var answer = await _requests.SendAsync(browser, HttpMethod.Get, $"/api/merchello/{url}");
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    /// <summary>Loads a page of the checkout, as the browser does.</summary>
    /// <returns>What the page itself shows.</returns>
    public async Task<(string Currency, decimal Total)> LoadPageAsync(HttpClient browser, string url = "/checkout")
    {
        var page = await _requests.SendAsync(browser, HttpMethod.Get, url);
        while (page.Status is HttpStatusCode.Redirect)
        {
            page = await _requests.SendAsync(browser, HttpMethod.Get, "/checkout");
        }

        page.Status.ShouldBe(HttpStatusCode.OK, page.Body);
        var data = Regex.Match(page.Body, "<script id=\"checkout-initial-data\"[^>]*>(.*?)</script>", RegexOptions.Singleline);
        data.Success.ShouldBeTrue("this is not the checkout page");
        return Shown(JsonSerializer.Deserialize<JsonElement>(data.Groups[1].Value).GetProperty("state").GetProperty("basket"));
    }

    public async Task SaveAddressAsync(HttpClient browser, string country = Country)
    {
        var address = CreateAddress(country);
        await PostAsync(browser, "checkout/addresses", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
    }

    public async Task ChooseShippingAsync(HttpClient browser)
    {
        var state = await GetAsync(browser, "checkout/state");
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[0].GetProperty("selectionKey").GetString()!);
        selections.ShouldNotBeEmpty("the shopper cannot choose a delivery");
        await PostAsync(browser, "checkout/shipping", new { selections });
    }

    public Task ChoosePaymentMethodAsync(HttpClient browser) =>
        _requests.ChoosePaymentMethodAsync(browser, Constants.PaymentProviders.Aliases.PurchaseOrder);

    /// <summary>What checkout shows in this browser.</summary>
    public async Task<(string Currency, decimal Total)> GetShownAsync(HttpClient browser) =>
        Shown(await GetAsync(browser, "checkout/basket"));

    /// <summary>Pays by purchase order.</summary>
    public async Task<Invoice> PayAsync(HttpClient browser) =>
        await _requests.GetInvoiceAsync(await PostAsync(browser, "checkout/process-direct-payment", QuoteShop.PurchaseOrder));

    public async Task<Basket> GetBasketAsync(HttpClient browser) =>
        await _requests.GetBasketAsync((await GetAsync(browser, "checkout/basket")).GetProperty("id").GetGuid());

    /// <summary>Opens the recovery link in the email to a buyer who left.</summary>
    /// <param name="browser">The browser.</param>
    /// <param name="basketId">The basket they left.</param>
    /// <param name="onThePage">Follow the link itself and press the button there, or ask the API as a page of the shop's own can.</param>
    public async Task RecoverAsync(HttpClient browser, Guid basketId, bool onThePage)
    {
        var token = await _requests.AbandonAsync(basketId);
        if (onThePage)
        {
            var url = $"/checkout/recover/{token}";
            var page = await _requests.SendAsync(browser, HttpMethod.Get, url);
            var formToken = Regex.Match(page.Body, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
            formToken.Success.ShouldBeTrue(page.Body);
            using var pressed = await browser.PostAsync(url, new FormUrlEncodedContent([new("__RequestVerificationToken", formToken.Groups[1].Value)]));
            pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            await LoadPageAsync(browser);
        }
        else
        {
            await _requests.RecoverAsync(browser, token);
        }
    }

    public async Task<QuoteShop.Member> SignInAsNewMemberAsync(HttpClient browser)
    {
        var member = await _requests.CreateMemberAsync();
        await SignInAsync(browser, member);
        return member;
    }

    public Task SignInAsync(HttpClient browser, QuoteShop.Member member) => _requests.SignInAsync(browser, member);

    /// <summary>The country that the storefront shows its prices for.</summary>
    public async Task<string> GetStorefrontCountryAsync(HttpClient browser) =>
        (await GetAsync(browser, "storefront/shipping/country")).GetProperty("code").GetString()!;

    public AddressDto CreateAddress(string country) => new()
    {
        Name = "Test Buyer", AddressOne = "1 Storgata", TownCity = "Oslo", PostalCode = "0155", CountryCode = country,
        Email = $"yen-{Lamp.Id:N}@example.com", Phone = "02000000000"
    };

    private static (string Currency, decimal Total) Shown(JsonElement basket) =>
        (basket.GetProperty("displayCurrencyCode").GetString()!, basket.GetProperty("displayTotal").GetDecimal());

    private Task PublishPageAsync(string id) => _requests.UseAsync<IContentTypeService, bool>(async types =>
    {
        var shortStrings = site.Services.GetService(typeof(IShortStringHelper)) as IShortStringHelper;
        var type = new ContentType(shortStrings!, UmbracoConstants.System.Root) { Name = $"Page {id}", Alias = $"page{id}", AllowedAsRoot = true };
        (await types.CreateAsync(type, UmbracoConstants.Security.SuperUserKey)).Success.ShouldBeTrue();
        _contentTypeId = type.Id;
        return await _requests.UseAsync<IContentService, bool>(contents =>
        {
            var page = contents.Create("Home", UmbracoConstants.System.Root, type.Alias);
            contents.Save(page).Success.ShouldBeTrue();
            var published = contents.Publish(page, ["*"]);
            published.Success.ShouldBeTrue(published.Result.ToString());
            return Task.FromResult(true);
        });
    });
}
