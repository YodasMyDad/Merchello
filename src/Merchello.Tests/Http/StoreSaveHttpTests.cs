using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Merchello's own pages send only changes (PATCH), so they never undo a colleague's change. That no page of Merchello
/// sends anything else is checked in <c>whole-list-saves.test.ts</c>. A PUT replaces everything, as in version 2.14.2,
/// because integrations and pages of other packages rely on it.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class StoreSaveHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Settings = "settings/store-configuration";

    private readonly List<ProductRoot> _products = [];
    private readonly List<Warehouse> _warehouses = [];
    private HttpClient _colleague = null!;
    private HttpClient _page = null!;
    private Guid _storeId;
    private string Store => $"stores/{_storeId}";

    public async Task InitializeAsync()
    {
        _colleague = await site.CreateAdministratorClientAsync();
        _page = await site.CreateAdministratorClientAsync();
        await MakePersonAsync(_page);
        // Browsers send these headers, programs do not
        _page.DefaultRequestHeaders.Add("Origin", _page.BaseAddress!.GetLeftPart(UriPartial.Authority));
        _page.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        await site.SeedAsync(data =>
        {
            for (var i = 0; i < 3; i++)
            {
                var name = Guid.NewGuid().ToString("N");
                _products.Add(data.CreateProductRoot(name, data.CreateTaxGroup(name, 20m), data.CreateProductType(name)));
                _warehouses.Add(data.CreateWarehouse(name));
            }
        });
        var created = await SendAsync(HttpStatusCode.Created, _colleague, "POST", "stores", new
        {
            displayName = "Page", storeKey = $"page-{Guid.NewGuid():N}"[..30], storeCurrencyCode = "GBP"
        });
        _storeId = created!["id"]!.GetValue<Guid>();
    }

    public async Task DisposeAsync()
    {
        await SendAsync(HttpStatusCode.NoContent, _colleague, "DELETE", Store);
        _colleague.Dispose();
        _page.Dispose();
    }

    /// <summary>One user has two tabs. The second one shows a colleague's product, the first one does not.</summary>
    [Fact]
    public async Task OwnPage_OlderOfTwoTabsAddsAProduct_ColleaguesProductStays()
    {
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Add(0));
        await SendAsync(HttpStatusCode.OK, _page, "GET", Store); // tab A shows product 0
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Add(1));
        await SendAsync(HttpStatusCode.OK, _page, "GET", Store); // tab B shows products 0 and 1

        await SendAsync(HttpStatusCode.NoContent, _page, "PATCH", $"{Store}/catalog", Add(2)); // tab A

        Ids((await GetStoreAsync())["assignedProductRootIds"]).ShouldBe(_products.Select(x => x.Id), ignoreOrder: true);
    }

    /// <summary>A colleague removed a product and added it again. The older tab still shows it and removes it.</summary>
    [Fact]
    public async Task OwnPage_OlderOfTwoTabsRemovesAProduct_ItIsRemoved()
    {
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Add(0, 1));
        await SendAsync(HttpStatusCode.OK, _page, "GET", Store); // tab A shows products 0 and 1
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Remove(1));
        await SendAsync(HttpStatusCode.OK, _page, "GET", Store); // tab B shows product 0
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Add(1));

        await SendAsync(HttpStatusCode.NoContent, _page, "PATCH", $"{Store}/catalog", Remove(1)); // tab A

        Ids((await GetStoreAsync())["assignedProductRootIds"]).ShouldBe([_products[0].Id]);
    }

    [Fact]
    public async Task OwnPage_OlderOfTwoTabsSavesSettings_KeepsOrRefuses()
    {
        var tabA = (await SendAsync(HttpStatusCode.OK, _page, "GET", Settings))!;
        var phone = Guid.NewGuid().ToString("N");
        await SendAsync(HttpStatusCode.OK, _colleague, "PATCH", Settings, Change("store.phone", phone));
        await SendAsync(HttpStatusCode.OK, _page, "GET", Settings); // tab B

        var saved = (await SendAsync(HttpStatusCode.OK, _page, "PATCH", Settings, ChangeOnTabA("email", $"{phone}@example.com")))!;
        saved["store"]!["phone"]!.GetValue<string>().ShouldBe(phone);

        var refused = (await SendAsync(HttpStatusCode.Conflict, _page, "PATCH", Settings, ChangeOnTabA("phone", "tab A")))!;
        refused["settingConflicts"]![0]!["currentValue"]!.GetValue<string>().ShouldBe(phone);
        (await SendAsync(HttpStatusCode.OK, _colleague, "GET", Settings))!["store"]!["phone"]!.GetValue<string>().ShouldBe(phone);

        object ChangeOnTabA(string field, string value) => new
        {
            changes = new[] { new { field = $"store.{field}", value, expectedValue = tabA["store"]![field]?.GetValue<string>() } }
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PutOfAStore_SavesWhatItSends(bool isBrowserPage)
    {
        var caller = isBrowserPage ? _page : _colleague;
        var loaded = (await SendAsync(HttpStatusCode.OK, caller, "GET", Store))!;
        await SendAsync(HttpStatusCode.OK, _colleague, "PATCH", Store, Change("sortOrder", 7));
        await SendAsync(HttpStatusCode.OK, _colleague, "PATCH", $"{Store}/domains", new { changes = new[] { new { value = new { hostname = $"{Guid.NewGuid():N}.example" } } } });
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/catalog", Add(0));
        await SendAsync(HttpStatusCode.NoContent, _colleague, "PATCH", $"{Store}/warehouses", new { addWarehouseIds = new[] { _warehouses[0].Id } });
        var host = $"{Guid.NewGuid():N}.example";

        loaded["displayName"] = "Second";
        await SendAsync(HttpStatusCode.OK, caller, "PUT", Store, loaded);
        await SendAsync(HttpStatusCode.OK, caller, "PUT", $"{Store}/domains", new[] { new { hostname = host, isPrimary = true } });
        await SendAsync(HttpStatusCode.NoContent, caller, "PUT", $"{Store}/catalog", new
        {
            restrictCatalogToAssignedProducts = true, productRootIds = new[] { _products[1].Id }
        });
        await SendAsync(HttpStatusCode.NoContent, caller, "PUT", $"{Store}/warehouses", new
        {
            restrictWarehousesToAssigned = true, warehouseIds = new[] { _warehouses[2].Id, _warehouses[1].Id }
        });

        var store = await GetStoreAsync();
        store["displayName"]!.GetValue<string>().ShouldBe("Second");
        store["sortOrder"]!.GetValue<int>().ShouldBe(loaded["sortOrder"]!.GetValue<int>());
        store["domains"]!.AsArray().Select(x => x!["hostname"]!.GetValue<string>()).ShouldBe([host]);
        store["restrictCatalogToAssignedProducts"]!.GetValue<bool>().ShouldBeTrue();
        Ids(store["assignedProductRootIds"]).ShouldBe([_products[1].Id]);
        store["restrictWarehousesToAssigned"]!.GetValue<bool>().ShouldBeTrue();
        Ids(store["assignedWarehouseIds"]).ShouldBe([_warehouses[2].Id, _warehouses[1].Id]);

        var product = $"products/{_products[1].Id}/stores";
        await SendAsync(HttpStatusCode.NoContent, caller, "PUT", product, new { storeIds = Array.Empty<Guid>() });
        Ids(await SendAsync(HttpStatusCode.OK, caller, "GET", product)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PutOfAllSettings_ReplacesThemUnlessItSendsAnOldVersion(bool isBrowserPage)
    {
        var caller = isBrowserPage ? _page : _colleague;
        await SendAsync(HttpStatusCode.OK, _colleague, "PATCH", Settings, Change("store.phone", "before"));
        var loaded = (await SendAsync(HttpStatusCode.OK, caller, "GET", Settings))!;
        await SendAsync(HttpStatusCode.OK, _colleague, "PATCH", Settings, Change("store.phone", "colleague"));
        var email = $"{Guid.NewGuid():N}@example.com";
        loaded["store"]!["email"] = email;

        var refused = (await SendAsync(HttpStatusCode.Conflict, caller, "PUT", Settings, loaded))!;
        refused["errors"]!.AsArray().Single()!.GetValue<string>().ShouldContain("Reload the settings");
        (await SendAsync(HttpStatusCode.OK, caller, "GET", Settings))!["store"]!["phone"]!.GetValue<string>().ShouldBe("colleague");

        loaded.AsObject().Remove("version");
        for (var i = 0; i < 2; i++)
        {
            var saved = (await SendAsync(HttpStatusCode.OK, caller, "PUT", Settings, loaded))!;
            saved["store"]!["email"]!.GetValue<string>().ShouldBe(email);
            saved["store"]!["phone"]!.GetValue<string>().ShouldBe("before");
            loaded["store"]!["email"] = email = $"{Guid.NewGuid():N}@example.com";
        }
    }

    /// <summary>The site's test clients sign in as API users.</summary>
    private async Task MakePersonAsync(HttpClient client)
    {
        var current = await client.GetFromJsonAsync<JsonNode>("/umbraco/management/api/v1/user/current");
        await using var scope = site.Services.CreateAsyncScope();
        var id = current!["id"]!.GetValue<Guid>();
        // Umbraco does not let anybody change the kind of a user
        using (var database = scope.ServiceProvider.GetRequiredService<IScopeProvider>().CreateScope())
        {
            database.Database.Execute("UPDATE umbracoUser SET kind = 0 WHERE [key] = @0", id);
            database.Complete();
        }

        scope.ServiceProvider.GetRequiredService<AppCaches>().IsolatedCaches.ClearCache<IUser>();
        (await scope.ServiceProvider.GetRequiredService<IUserService>().GetAsync(id))!.Kind.ShouldBe(UserKind.Default);
    }

    private async Task<JsonNode> GetStoreAsync() => (await SendAsync(HttpStatusCode.OK, _colleague, "GET", Store))!;

    private object Add(params int[] products) => new { addProductRootIds = products.Select(i => _products[i].Id) };

    private object Remove(params int[] products) => new { removeProductRootIds = products.Select(i => _products[i].Id) };

    private static object Change(string field, object value) => new { changes = new[] { new { field, value } } };

    private static IEnumerable<Guid> Ids(JsonNode? list) => list!.AsArray().Select(x => x!.GetValue<Guid>());

    private static async Task<JsonNode?> SendAsync(HttpStatusCode expected, HttpClient client, string method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/umbraco/api/v1/{url}");
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(expected, $"{method} {url}: {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }
}
