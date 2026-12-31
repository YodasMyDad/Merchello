using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A user who may work in one store cannot reach another one, through any address or save.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class StoreScopingHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Api = "/umbraco/api/v1";
    private const string Uploads = $"{Api}/orders/custom-uploads/";

    private HttpClient _admin = null!;
    private HttpClient _limited = null!;
    private Guid _defaultStoreId;
    private Guid _closedStoreId;
    private Guid _productId;
    private Guid _warehouseId;

    public async Task InitializeAsync()
    {
        _admin = await site.CreateAdministratorClientAsync();
        _limited = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true,
            MerchelloPermissions.Settings.Read,
            MerchelloPermissions.Settings.Write,
            MerchelloPermissions.Catalog.Read,
            MerchelloPermissions.Catalog.Write,
            MerchelloPermissions.Orders.Read);
        ProductRoot product = null!;
        await site.SeedAsync(data =>
        {
            var name = Guid.NewGuid().ToString("N");
            product = data.CreateProductRoot(name, data.CreateTaxGroup(name, 20m), data.CreateProductType(name));
            _warehouseId = data.CreateWarehouse(name).Id;
        });
        _productId = product.Id;

        _defaultStoreId = (await _admin.GetFromJsonAsync<JsonElement>($"{Api}/stores")).EnumerateArray()
            .Single(x => x.GetProperty("isDefault").GetBoolean()).GetProperty("id").GetGuid();
        using var created = await _admin.PostAsJsonAsync($"{Api}/stores", new
        {
            displayName = "Closed", storeKey = $"closed-{Guid.NewGuid():N}"[..30], storeCurrencyCode = "GBP"
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        _closedStoreId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await ShouldAnswerAsync(HttpStatusCode.OK, _admin, "PATCH", $"stores/{_closedStoreId}", new { addAllowedUserGroupKeys = new[] { Guid.NewGuid() } });
    }

    public async Task DisposeAsync()
    {
        // The site is shared: with one active store left it is a single-store site again
        (await _admin.DeleteAsync($"{Api}/stores/{_closedStoreId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _admin.Dispose();
        _limited.Dispose();
    }

    [Theory]
    [InlineData("logo")]
    [InlineData("logo.png")]
    [InlineData("logo.PNG")]
    [InlineData("logo.jpg")]
    [InlineData("logo.css")]
    [InlineData("logo%2Epng")]
    [InlineData("logo.png/")]
    public async Task ApiAddressThatLooksLikeAFile_StillChecksTheStore(string token)
    {
        (await SendAsync(_limited, Uploads + token, _closedStoreId.ToString())).ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_admin, Uploads + token, "no-such-store")).ShouldBe(HttpStatusCode.NotFound);
        // The store may be used; the file does not exist
        (await SendAsync(_limited, Uploads + token, _defaultStoreId.ToString())).ShouldNotBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/App_Plugins/Merchello/none.js")]
    [InlineData("/media/none.png")]
    [InlineData("/none.css")]
    public async Task StaticFile_NeedsNoStore(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Merchello-Store", "no-such-store");
        using var response = await _admin.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("no-such-store");
    }

    [Fact]
    public async Task EverySaveOfAnotherStore_IsRefusedAndChangesNothing()
    {
        await ShouldAnswerAsync(HttpStatusCode.NoContent, _admin, "PATCH", $"stores/{_closedStoreId}/catalog", new { addProductRootIds = new[] { _productId } });
        var before = await GetStoreAsync(_closedStoreId);
        var store = $"stores/{_closedStoreId}";
        var ids = new[] { _productId };
        (string Method, string Url, object Body)[] saves =
        [
            ("PUT", store, new { displayName = "Mine", isActive = true, sortOrder = 1 }),
            ("PATCH", store, new { changes = new[] { new { field = "displayName", value = "Mine" } } }),
            ("PUT", $"{store}/domains", Array.Empty<object>()),
            ("PATCH", $"{store}/domains", new { changes = new[] { new { value = new { hostname = "mine.example" } } } }),
            ("PUT", $"{store}/catalog", new { restrictCatalogToAssignedProducts = true, productRootIds = Array.Empty<Guid>() }),
            ("PATCH", $"{store}/catalog", new { restrictCatalogToAssignedProducts = true, removeProductRootIds = ids }),
            ("PUT", $"{store}/warehouses", new { restrictWarehousesToAssigned = true, warehouseIds = new[] { _warehouseId } }),
            ("PATCH", $"{store}/warehouses", new { restrictWarehousesToAssigned = true, addWarehouseIds = new[] { _warehouseId } }),
            ("PUT", $"products/{_productId}/stores", new { storeIds = new[] { _closedStoreId } }),
            ("PATCH", $"products/{_productId}/stores", new { addStoreIds = new[] { _closedStoreId } }),
            ("PATCH", $"products/{_productId}/stores", new { removeStoreIds = new[] { _closedStoreId } })
        ];

        foreach (var (method, url, body) in saves)
        {
            await ShouldAnswerAsync(HttpStatusCode.Forbidden, _limited, method, url, body);
        }

        (await GetStoreAsync(_closedStoreId)).ShouldBe(before);
    }

    [Fact]
    public async Task StoreSettingsOfAnotherStore_AreRefused()
    {
        var change = new { changes = new[] { new { field = "store.name", value = "Mine" } } };

        await ShouldAnswerAsync(HttpStatusCode.Forbidden, _limited, "PATCH", "settings/store-configuration", change, _closedStoreId);
        await ShouldAnswerAsync(HttpStatusCode.Forbidden, _limited, "PUT", "settings/store-configuration", new { store = new { name = "Mine" } }, _closedStoreId);
        await ShouldAnswerAsync(HttpStatusCode.OK, _limited, "PATCH", "settings/store-configuration", new { changes = new[] { new { field = "store.phone", value = "123" } } }, _defaultStoreId);
        await ShouldAnswerAsync(HttpStatusCode.Forbidden, _limited, "PATCH", "settings/store-configuration", new { changes = new[] { new { field = "mcp.enabled", value = true } } }, _defaultStoreId);
        await ShouldAnswerAsync(HttpStatusCode.Forbidden, _limited, "PATCH", "settings/store-configuration", new { changes = new[] { new { field = "checkout.customScriptUrl", value = "/a.js" } } }, _defaultStoreId);
    }

    [Fact]
    public async Task ProductListOfALimitedUser_KeepsTheStoresTheyCannotSee()
    {
        await ShouldAnswerAsync(HttpStatusCode.NoContent, _admin, "PUT", $"products/{_productId}/stores", new { storeIds = new[] { _closedStoreId } });

        await ShouldAnswerAsync(HttpStatusCode.NoContent, _limited, "PUT", $"products/{_productId}/stores", new { storeIds = new[] { _defaultStoreId } });
        (await GetProductStoresAsync()).ShouldBe([_closedStoreId, _defaultStoreId], ignoreOrder: true);
        await ShouldAnswerAsync(HttpStatusCode.NoContent, _limited, "PATCH", $"products/{_productId}/stores", new { removeStoreIds = new[] { _defaultStoreId } });
        (await GetProductStoresAsync()).ShouldBe([_closedStoreId]);
    }

    [Fact]
    public async Task ConflictingSaves_AnswerWithTheCurrentValue()
    {
        var url = $"stores/{_closedStoreId}";
        object Rename(string value) => new { changes = new[] { new { field = "displayName", value, expectedValue = "Closed" } } };
        await ShouldAnswerAsync(HttpStatusCode.OK, _admin, "PATCH", url, Rename("Anna"));
        var body = await ShouldAnswerAsync(HttpStatusCode.Conflict, _admin, "PATCH", url, Rename("Ben"));
        body.GetProperty("settingConflicts")[0].GetProperty("currentValue").GetString().ShouldBe("Anna");
        body.GetProperty("errors")[0].GetString().ShouldNotBeNullOrWhiteSpace();

        var settings = await _admin.GetFromJsonAsync<JsonElement>($"{Api}/settings/store-configuration");
        object Phone(string value) => new { changes = new[] { new { field = "store.phone", value, expectedValue = settings.GetProperty("store").GetProperty("phone") } } };
        var mine = Guid.NewGuid().ToString("N");
        await ShouldAnswerAsync(HttpStatusCode.OK, _admin, "PATCH", "settings/store-configuration", Phone(mine));
        body = await ShouldAnswerAsync(HttpStatusCode.Conflict, _admin, "PATCH", "settings/store-configuration", Phone("other"));
        body.GetProperty("settingConflicts")[0].GetProperty("field").GetString().ShouldBe("store.phone");
        body.GetProperty("settingConflicts")[0].GetProperty("currentValue").GetString().ShouldBe(mine);
    }

    private async Task<string> GetStoreAsync(Guid id) =>
        (await _admin.GetFromJsonAsync<JsonElement>($"{Api}/stores/{id}")).GetRawText();

    private async Task<List<Guid>> GetProductStoresAsync()
    {
        await using var scope = site.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMerchelloMultiStoreService>().GetProductStoreIdsAsync(_productId);
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string url, string store)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Merchello-Store", store);
        using var response = await client.SendAsync(request);
        if (store == "no-such-store")
        {
            // Only the store check answers this, not the missing file
            (await response.Content.ReadAsStringAsync()).ShouldContain("store", Case.Insensitive);
        }

        return response.StatusCode;
    }

    private static async Task<JsonElement> ShouldAnswerAsync(
        HttpStatusCode expected,
        HttpClient client,
        string method,
        string url,
        object body,
        Guid? storeId = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{Api}/{url}") { Content = JsonContent.Create(body) };
        if (storeId.HasValue)
        {
            request.Headers.Add("X-Merchello-Store", storeId.Value.ToString());
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(expected, $"{method} {url}: {text}");
        return text.StartsWith('{') ? JsonDocument.Parse(text).RootElement : default;
    }
}
