using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Shopper requests through the real pipeline: routing, cookies, CSRF and the JSON the checkout script reads.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class StorefrontHttpTests(MerchelloHttpFixture site)
{
    private const string AddToBasketUrl = "/api/merchello/storefront/basket/add";

    [Theory]
    [InlineData(null, null, HttpStatusCode.Forbidden)]
    [InlineData("fetch", "https://attacker.example", HttpStatusCode.Forbidden)]
    [InlineData("fetch", "null", HttpStatusCode.Forbidden)]
    [InlineData("fetch", null, HttpStatusCode.OK)]
    [InlineData("fetch", "https://localhost", HttpStatusCode.OK)]
    public async Task SignOut_NeedsTheCustomHeaderAndATrustedOrigin(string? requestedWith, string? origin, HttpStatusCode expected)
    {
        using var client = site.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/merchello/checkout/sign-out");
        if (requestedWith != null)
        {
            request.Headers.Add("X-Requested-With", requestedWith);
        }

        if (origin != null)
        {
            request.Headers.Add("Origin", origin);
        }

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(expected);
    }

    [Fact]
    public async Task Basket_BelongsToTheBrowserThatCreatedIt()
    {
        var product = await SeedProductAsync(price: 10m);
        using var shopper = site.CreateStorefrontClient();
        using var stranger = site.CreateStorefrontClient();
        await PostAsync(shopper, AddToBasketUrl, new { productId = product.Id, quantity = 2 });

        var basket = await shopper.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket");
        var line = basket.GetProperty("lineItems").EnumerateArray().Single();
        line.GetProperty("productId").GetGuid().ShouldBe(product.Id);
        line.GetProperty("quantity").GetInt32().ShouldBe(2);
        basket.GetProperty("subTotal").GetDecimal().ShouldBe(20m);

        using var response = await stranger.DeleteAsync($"/api/merchello/storefront/basket/{line.GetProperty("id").GetGuid()}");
        (await shopper.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("lineItems").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Checkout_FromEmptyBasketToFreeOrder_CreatesThePaidInvoice()
    {
        var product = await SeedProductAsync(price: 0m);
        using var client = site.CreateStorefrontClient();
        var email = $"{Guid.NewGuid():N}@example.com";
        await PostAsync(client, AddToBasketUrl, new { productId = product.Id, quantity = 1 });

        var initialized = await PostAsync(client, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true, email });
        initialized.GetProperty("shippingAutoSelected").GetBoolean().ShouldBeTrue(initialized.ToString());
        var address = new { name = "Test Shopper", addressOne = "1 Test Street", townCity = "London", postalCode = "SW1A 1AA", countryCode = "GB", email, phone = "02000000000" };
        await PostAsync(client, "/api/merchello/checkout/addresses", new { email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });

        var state = await client.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state?countryCode=GB");
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[0].GetProperty("selectionKey").GetString()!);
        await PostAsync(client, "/api/merchello/checkout/shipping", new { selections });

        var paid = await PostAsync(client, "/api/merchello/checkout/complete-free-order", new { acceptedTerms = true });

        var invoice = await FindInvoiceAsync(paid.GetProperty("invoiceId").GetGuid());
        invoice.BillingAddress.Email.ShouldBe(email);
        invoice.Total.ShouldBe(0m);
        invoice.Orders!.Single().LineItems!.Select(x => x.ProductId).ShouldContain(product.Id);
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object body)
    {
        using var response = await client.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{url}: {text}");
        var json = JsonSerializer.Deserialize<JsonElement>(text);
        json.GetProperty("success").GetBoolean().ShouldBeTrue($"{url}: {text}");
        return json;
    }

    private async Task<Product> SeedProductAsync(decimal price)
    {
        Product product = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Free delivery", warehouse, fixedCost: 0m);
            product = data.CreateProduct(price: price);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse, stock: 100);
        });
        return product;
    }

    private async Task<Invoice> FindInvoiceAsync(Guid invoiceId)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(db => db.Invoices
            .Include(x => x.Orders!).ThenInclude(x => x.LineItems)
            .SingleAsync(x => x.Id == invoiceId));
        scope.Complete();
        return invoice;
    }
}
