using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.Http;

/// <summary>
/// The link in a basket reminder, through the real pipeline. Mail scanners open every link in an email, so opening it
/// changes nothing. The person who goes on to the checkout gets the basket back and counts as recovered.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class RecoveryLinkHttpTests
{
    private const string BasketUrl = "/api/merchello/checkout/basket";
    private readonly MerchelloHttpFixture _site;
    private readonly string _token = $"recovery-{Guid.NewGuid():N}";
    private readonly Guid _checkoutId = Guid.NewGuid();
    private Guid _basketId;
    private Guid _productId;

    public RecoveryLinkHttpTests(MerchelloHttpFixture site)
    {
        _site = site;
        // All tests come from the same address.
        site.Services.GetRequiredService<IRateLimiter>().Reset("cart-recovery:unknown");
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("HEAD", false)]
    [InlineData("GET", true)]
    [InlineData("HEAD", true)]
    public async Task OpeningTheLink_ChangesNothing(string method, bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        var before = await LoadAsync();
        var basketsBefore = await CountBasketsAsync();
        using var scanner = _site.CreateClient();

        using var response = await scanner.SendAsync(new HttpRequestMessage(new HttpMethod(method), Link));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var after = await LoadAsync();
        after.Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
        after.DateRecovered.ShouldBeNull();
        after.LastActivityUtc.ShouldBe(before.LastActivityUtc);
        (await CountBasketsAsync()).ShouldBe(basketsBefore);
        (await scanner.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("isEmpty").GetBoolean().ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoingOnToTheCheckout_RestoresTheBasketAndCounts_OnAnyDevice(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateClient();

        using var response = await ContinueAsync(shopper);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        response.Headers.Location!.ToString().ShouldBe("/checkout/information");
        var basket = await shopper.GetFromJsonAsync<JsonElement>(BasketUrl);
        basket.GetProperty("lineItems").GetArrayLength().ShouldBe(1);
        // Without the customer's sign-in it is a copy, so the link does not open the customer's own basket.
        (basket.GetProperty("id").GetGuid() == _basketId).ShouldBe(!hasCustomer);
        var checkout = await LoadAsync();
        checkout.Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        checkout.DateRecovered.ShouldNotBeNull();
        checkout.BasketId.ShouldBe(_basketId);
    }

    [Fact]
    public async Task PostWithoutTheTokenOfThePage_ShowsThePageAgain()
    {
        await SeedAsync(hasCustomer: false);
        using var client = _site.CreateClient();

        using var response = await client.PostAsync(Link, new FormUrlEncodedContent([]));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        ReadFormToken(await response.Content.ReadAsStringAsync()).ShouldNotBeEmpty();
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
    }

    [Theory]
    [InlineData(AbandonedCheckoutStatus.Converted)]
    [InlineData(AbandonedCheckoutStatus.Expired)]
    public async Task LinkOfAFinishedCheckout_OffersNoButton(AbandonedCheckoutStatus status)
    {
        await SeedAsync(hasCustomer: false, status);
        using var client = _site.CreateClient();

        var page = await client.GetStringAsync(Link);

        page.ShouldNotContain("method=\"post\"");
        (await LoadAsync()).Status.ShouldBe(status);
    }

    /// <summary>A visitor who already filled a basket on this device keeps it, however often they press the button.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task VisitorWithAnOwnBasket_KeepsBoth(bool hasCustomer, int presses)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);

        for (var i = 0; i < presses; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        (await GetUnitsAsync(shopper)).ShouldBe(
            new Dictionary<Guid, int> { [ownProductId] = 2, [_productId] = 1 }, ignoreOrder: true);
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        // The customer's own basket is still theirs, without the visitor's items.
        if (hasCustomer)
        {
            (await QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(b => b.Id == _basketId))).LineItems.Count.ShouldBe(1);
        }
    }

    /// <summary>What is in both baskets does not double, also not a line without a product, such as an item from staff.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameItemInBothBaskets_KeepsTheLargerQuantity(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        await QueryAsync(async db =>
        {
            var basket = await db.Baskets.SingleAsync(b => b.Id == _basketId);
            basket.LineItems.Add(LineItemFactory.CreateCustomLineItem(
                Guid.Empty, "Gift wrap", "WRAP", 4m, cost: 0m, quantity: 1, isTaxable: false, taxRate: 0m));
            return await db.SaveChangesAsync();
        });
        using var shopper = _site.CreateStorefrontClient();
        using var added = await shopper.PostAsJsonAsync(
            "/api/merchello/storefront/basket/add", new { productId = _productId, quantity = 3 });
        added.StatusCode.ShouldBe(HttpStatusCode.OK);

        for (var i = 0; i < 2; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        (await shopper.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
            .Select(l => (l.GetProperty("sku").GetString() == "WRAP", l.GetProperty("quantity").GetInt32()))
            .ShouldBe([(false, 3), (true, 1)], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ButtonPressedTwiceAtOnce_RestoresOnceAndLosesNothing(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        var formToken = ReadFormToken(await shopper.GetStringAsync(Link));

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => PressButtonAsync(shopper, formToken))));

        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Redirect);
        (await GetUnitsAsync(shopper)).ShouldBe(
            new Dictionary<Guid, int> { [ownProductId] = 2, [_productId] = 1 }, ignoreOrder: true);
    }

    [Theory]
    [InlineData("Accept", "text/html,application/xhtml+xml,*/*;q=0.8")]
    [InlineData("Sec-Fetch-Dest", "document")]
    [InlineData("Sec-Fetch-Dest", "iframe")]
    [InlineData("Sec-Fetch-Dest", "image")]
    [InlineData("Sec-Purpose", "prefetch")]
    [InlineData("Purpose", "prefetch")]
    public async Task OpeningOrPreviewingTheApiAddress_ChangesNothingAndGoesToThePage(string header, string value)
    {
        await SeedAsync(hasCustomer: false);
        using var client = _site.CreateClient();
        client.DefaultRequestHeaders.Add(header, value);

        using var response = await client.GetAsync(ApiLink);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe(Link);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
    }

    [Fact]
    public async Task ScriptOfAnotherSite_CannotRestoreWithTheObsoleteGet()
    {
        await SeedAsync(hasCustomer: false);
        using var client = _site.CreateClient();
        client.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "empty");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        using var response = await client.GetAsync(ApiLink);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
    }

    /// <summary>
    /// The calls that the guides of 2.14.2 show: <c>apiFetch</c> of the headless guide behind the shop's proxy, the plain
    /// <c>fetch</c> with cookies of the page on abandoned carts, and a server that calls for the browser.
    /// </summary>
    [Theory]
    [InlineData("apiFetch", false)]
    [InlineData("apiFetch", true)]
    [InlineData("fetch", false)]
    [InlineData("server", false)]
    public async Task HeadlessShopOf2142_StillRestoresWithGet(string caller, bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateClient();
        var ownProductId = await FillOwnBasketAsync(shopper);

        using var request = new HttpRequestMessage(HttpMethod.Get, ApiLink);
        if (caller != "server")
        {
            request.Headers.Add("Accept", "*/*");
            request.Headers.Add("Sec-Fetch-Dest", "empty");
            request.Headers.Add("Sec-Fetch-Mode", "cors");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("Referer", $"https://shop.example.com/recover-cart/{_token}");
        }

        if (caller == "apiFetch")
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new ByteArrayContent([]) { Headers = { ContentType = new("application/json") } };
        }

        using var response = await shopper.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["success", "message", "basket", "hasUnavailableItems", "unavailableItems", "warnings"]);
        body.GetProperty("success").GetBoolean().ShouldBeTrue();
        body.GetProperty("basket").GetProperty("lineItems").GetArrayLength().ShouldBe(2);
        (await GetUnitsAsync(shopper)).ShouldBe(
            new Dictionary<Guid, int> { [ownProductId] = 2, [_productId] = 1 }, ignoreOrder: true);
        // As in 2.14.2: a copy of a customer's basket on a device where they are not signed in does not count.
        (await LoadAsync()).Status.ShouldBe(hasCustomer ? AbandonedCheckoutStatus.Abandoned : AbandonedCheckoutStatus.Recovered);
    }

    [Fact]
    public async Task ObsoleteGet_IsLoggedOnce()
    {
        await using var scope = _site.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IRateLimiter>().Reset("notice:cart-recovery-get");
        var logger = new Mock<ILogger<CheckoutApiController>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var controller = ActivatorUtilities.CreateInstance<CheckoutApiController>(scope.ServiceProvider, logger.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider }
        };

        for (var i = 0; i < 3; i++)
        {
            (await controller.RecoverBasket("unknown", CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        }

        var notice = logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).ShouldHaveSingleItem().Arguments[2]?.ToString();
        notice.ShouldNotBeNull().ShouldContain("GET /api/merchello/checkout/recover/{token}");
    }

    [Fact]
    public async Task RestoringThroughTheApi_NeedsThePostWithTheHeader_AndKeepsTheVisitorsBasket()
    {
        await SeedAsync(hasCustomer: false);
        using var other = _site.CreateClient();
        using var refused = await other.PostAsync(ApiLink, null);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);

        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        using var response = await shopper.PostAsync(ApiLink, null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("success").GetBoolean().ShouldBeTrue();
        (await GetUnitsAsync(shopper)).ShouldBe(
            new Dictionary<Guid, int> { [ownProductId] = 2, [_productId] = 1 }, ignoreOrder: true);
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
    }

    private string Link => $"/checkout/recover/{_token}";

    private string ApiLink => $"/api/merchello/checkout/recover/{_token}";

    /// <summary>Puts two units of another product in the visitor's own basket.</summary>
    private async Task<Guid> FillOwnBasketAsync(HttpClient client)
    {
        Product product = null!;
        await _site.SeedAsync(data => product = CreateProduct(data, 3m));
        using var response = await client.PostAsJsonAsync(
            "/api/merchello/storefront/basket/add", new { productId = product.Id, quantity = 2 });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return product.Id;
    }

    private static async Task<Dictionary<Guid, int>> GetUnitsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
        .ToDictionary(l => l.GetProperty("productId").GetGuid(), l => l.GetProperty("quantity").GetInt32());

    private static Product CreateProduct(TestDataBuilder data, decimal price)
    {
        var warehouse = data.CreateWarehouse();
        data.AddServiceRegion(warehouse, "GB");
        var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: price);
        data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
        data.CreateProductWarehouse(product, warehouse);
        return product;
    }

    /// <summary>Opens the link and presses the button, like a person.</summary>
    private async Task<HttpResponseMessage> ContinueAsync(HttpClient client)
    {
        var page = await client.GetStringAsync(Link);
        return await PressButtonAsync(client, ReadFormToken(page));
    }

    private Task<HttpResponseMessage> PressButtonAsync(HttpClient client, string formToken) =>
        client.PostAsync(Link, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = formToken
        }));

    private static string ReadFormToken(string page)
    {
        var form = Regex.Match(page, "<form method=\"post\"[^>]*>(.*?)</form>", RegexOptions.Singleline);
        form.Success.ShouldBeTrue(page);
        return Regex.Match(form.Groups[1].Value, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
    }

    /// <summary>Umbraco answers every page with "no published content" until the site has a page.</summary>
    private async Task PublishHomePageAsync()
    {
        await using var scope = _site.Services.CreateAsyncScope();
        var contentService = scope.ServiceProvider.GetRequiredService<IContentService>();
        if (contentService.GetRootContent().Any(x => x.Published))
        {
            return;
        }

        var contentType = new ContentType(scope.ServiceProvider.GetRequiredService<IShortStringHelper>(), -1)
        {
            Alias = "testHomePage",
            Name = "Test home page",
            AllowedAsRoot = true
        };
        await scope.ServiceProvider.GetRequiredService<IContentTypeService>().CreateAsync(contentType, UmbracoConstants.Security.SuperUserKey);
        var home = contentService.Create("Home", -1, contentType.Alias);
        contentService.Save(home);
        contentService.Publish(home, ["*"]).Success.ShouldBeTrue();
    }

    private async Task SeedAsync(bool hasCustomer, AbandonedCheckoutStatus status = AbandonedCheckoutStatus.Abandoned)
    {
        await PublishHomePageAsync();
        Basket basket = null!;
        await _site.SeedAsync(data =>
        {
            var product = CreateProduct(data, 10m);
            _productId = product.Id;
            basket = data.CreateBasket(hasCustomer ? data.CreateCustomer().Id : null);
            basket.LineItems.Add(data.CreateBasketLineItem(product));
        });
        _basketId = basket.Id;
        await QueryAsync(db =>
        {
            db.Baskets.Add(basket);
            db.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Id = _checkoutId,
                BasketId = basket.Id,
                CustomerId = basket.CustomerId,
                Email = $"{_checkoutId:N}@example.com",
                Status = status,
                DateAbandoned = DateTime.UtcNow.AddHours(-2),
                LastActivityUtc = DateTime.UtcNow.AddHours(-3),
                RecoveryToken = _token,
                RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(7),
                BasketTotal = 10m,
                CurrencyCode = "GBP"
            });
            return db.SaveChangesAsync();
        });
    }

    private Task<AbandonedCheckout> LoadAsync() =>
        QueryAsync(db => db.AbandonedCheckouts.AsNoTracking().SingleAsync(x => x.Id == _checkoutId));

    private Task<int> CountBasketsAsync() => QueryAsync(db => db.Baskets.CountAsync());

    private async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        await using var services = _site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }
}
