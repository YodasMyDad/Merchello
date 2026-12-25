using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The Backoffice adds or removes single product filters, selling plans and order tags, so a page that was opened
/// before a colleague's save keeps what the colleague changed. A PUT still replaces the whole list.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class SingleItemSaveHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private HttpClient _client = null!;
    private ProductRoot _root = null!;
    private Product _product = null!;
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        _client = await site.CreateAdministratorClientAsync();
        await site.SeedAsync(data =>
        {
            var name = Guid.NewGuid().ToString("N");
            _root = data.CreateProductRoot(name, data.CreateTaxGroup(name, 20m), data.CreateProductType(name));
            _product = data.CreateProduct(name, _root);
            _invoice = data.CreateInvoice($"{name}@example.com");
        });
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ProductFilters_KeepAColleaguesChange()
    {
        var group = (await SendAsync(HttpStatusCode.Created, "POST", "filter-groups", new { name = Guid.NewGuid().ToString("N") }))!["id"];
        List<Guid> filters = [];
        for (var i = 0; i < 3; i++)
        {
            filters.Add(Id(await SendAsync(HttpStatusCode.Created, "POST", $"filter-groups/{group}/filters", new { name = $"Filter {i}" })));
        }

        var variantIds = new[] { _product.Id };
        await SendAsync(HttpStatusCode.OK, "PUT", $"products/{_product.Id}/filters", new { filterIds = new[] { filters[0] } });
        // A colleague replaces filter 0 by filter 1, then the page that still shows filter 0 adds filter 2
        await SendAsync(HttpStatusCode.OK, "PUT", $"products/{_root.Id}/variant-filters", new { addFilterIds = new[] { filters[1] }, removeFilterIds = new[] { filters[0] }, variantIds });
        await SendAsync(HttpStatusCode.OK, "PUT", $"products/{_root.Id}/variant-filters", new { addFilterIds = new[] { filters[2] }, removeFilterIds = Array.Empty<Guid>(), variantIds });

        (await SendAsync(HttpStatusCode.OK, "GET", $"products/{_product.Id}/filters"))!.AsArray().Select(Id)
            .ShouldBe([filters[1], filters[2]], ignoreOrder: true);
    }

    [Fact]
    public async Task SellingPlans_KeepAColleaguesChangeAndTheirOrder()
    {
        List<Guid> groups = [];
        for (var i = 0; i < 4; i++)
        {
            groups.Add(Id(await SendAsync(HttpStatusCode.Created, "POST", "selling-plans", new
            {
                name = Guid.NewGuid().ToString("N"), sellingPlans = new[] { new { name = "Monthly", billingInterval = 30 } }
            })));
        }

        var address = $"products/{_root.Id}/selling-plans";
        await SendAsync(HttpStatusCode.OK, "PUT", address, new { sellingPlanGroupIds = new[] { groups[2], groups[0] } });
        await SendAsync(HttpStatusCode.OK, "PATCH", address, new { addSellingPlanGroupIds = new[] { groups[1] } });

        var saved = await SendAsync(HttpStatusCode.OK, "PATCH", address, new
        {
            addSellingPlanGroupIds = new[] { groups[3], groups[1] }, removeSellingPlanGroupIds = new[] { groups[0] }
        });
        Assigned(saved).ShouldBe([groups[2], groups[1], groups[3]]);

        await SendAsync(HttpStatusCode.BadRequest, "PATCH", address, new { addSellingPlanGroupIds = new[] { Guid.NewGuid() } });
        Assigned(await SendAsync(HttpStatusCode.OK, "GET", address)).ShouldBe([groups[2], groups[1], groups[3]]);
    }

    [Fact]
    public async Task OrderTags_KeepAColleaguesChange()
    {
        await SendAsync(HttpStatusCode.OK, "PUT", $"orders/{_invoice.Id}/tags", new { tags = new[] { "old" } });
        await SendAsync(HttpStatusCode.OK, "POST", "orders/bulk/tags", new { invoiceIds = new[] { _invoice.Id }, addTags = new[] { "colleague" }, removeTags = new[] { "old" } });

        await SendAsync(HttpStatusCode.OK, "POST", "orders/bulk/tags", new { invoiceIds = new[] { _invoice.Id }, addTags = new[] { "mine" }, removeTags = Array.Empty<string>() });

        (await SendAsync(HttpStatusCode.OK, "GET", $"orders/{_invoice.Id}"))!["tags"]!.AsArray().Select(t => t!.GetValue<string>())
            .ShouldBe(["colleague", "mine"], ignoreOrder: true);
    }

    private static IEnumerable<Guid> Assigned(JsonNode? plans) => plans!["assignedGroupIds"]!.AsArray().Select(x => x!.GetValue<Guid>());

    private static Guid Id(JsonNode? item) => item!["id"]!.GetValue<Guid>();

    private async Task<JsonNode?> SendAsync(HttpStatusCode expected, string method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/umbraco/api/v1/{url}");
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(expected, $"{method} {url}: {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }
}
