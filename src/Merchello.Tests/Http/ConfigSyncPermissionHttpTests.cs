using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Markets.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>Each Config Sync endpoint with each right missing.</summary>
[Collection(HttpTestCollection.Name)]
public class ConfigSyncPermissionHttpTests(MerchelloHttpFixture site)
{
    private const string Url = "/umbraco/api/v1/config-sync";

    [Fact]
    public async Task EachMissingRight_OnEachEndpoint()
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var none = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Catalog.Write);
        using var read = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Settings.Read);
        using var write = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write, MerchelloPermissions.Catalog.Write);
        var export = JsonNode.Parse(await admin.GetStringAsync($"{Url}/export"))!;
        var key = export["storeKey"]!.GetValue<string>();
        await ChangeAsync(async db =>
        {
            var other = new MerchelloStoreFactory().CreateStore("closed", "Closed", "EUR", "DE");
            other.AllowedUserGroupKeys = [Guid.NewGuid()];
            db.Add(other);
            if (!await db.MerchelloStores.AnyAsync(s => s.IsDefault))
            {
                db.Add(new MerchelloStoreFactory().CreateStore(key, "Shop", "USD", "US", isDefault: true));
            }

            await db.SaveChangesAsync();
        });

        try
        {
            await CheckAsync();
        }
        finally
        {
            // Other tests use the same site.
            await ChangeAsync(async db =>
            {
                await db.MerchelloStores.Where(s => s.StoreKey == "closed").ExecuteDeleteAsync();
                var store = await db.MerchelloStores.SingleAsync(s => s.IsDefault);
                store.Checkout.CustomScriptUrl = null;
                db.Entry(store).Property(x => x.Checkout).IsModified = true;
                await db.SaveChangesAsync();
            });
        }

        async Task CheckAsync()
        {
            (await none.GetAsync($"{Url}/export")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            var tax = Request(key, "taxGroups", new JsonArray(new JsonObject { ["name"] = $"T{Guid.NewGuid():N}", ["taxPercentage"] = 5 }));
            (await none.PostAsJsonAsync($"{Url}/preview", tax)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await none.PostAsJsonAsync($"{Url}/import", tax)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await read.PostAsJsonAsync($"{Url}/import", tax)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            // Read only: the preview names every right that is missing.
            (await WarningsAsync(read, tax)).ShouldContain("access to all stores", Case.Sensitive);
            (await WarningsAsync(write, tax)).ShouldContain("access to all stores");
            (await write.PostAsJsonAsync($"{Url}/import", tax)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            var settings = export["storeSettings"]!.DeepClone();
            settings["checkout"]!["customScriptUrl"] = "/js/x.js";
            var script = Request(key, "storeSettings", settings);
            (await WarningsAsync(write, script)).ShouldContain("Only an Administrator");
            (await write.PostAsJsonAsync($"{Url}/import", script)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            script["dryRun"] = true;
            (await write.PostAsJsonAsync($"{Url}/import", script)).StatusCode.ShouldBe(HttpStatusCode.OK, "a dry run through /import");
            script["dryRun"] = false;
            using var byAdmin = await admin.PostAsJsonAsync($"{Url}/import", script);
            byAdmin.StatusCode.ShouldBe(HttpStatusCode.OK, await byAdmin.Content.ReadAsStringAsync());

            // Taking the script away is a change as well.
            settings = settings.DeepClone();
            settings["checkout"]!["customScriptUrl"] = null;
            (await write.PostAsJsonAsync($"{Url}/import", Request(key, "storeSettings", settings))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            // Another store by header or by file.
            write.DefaultRequestHeaders.Add("X-Merchello-Store", "closed");
            var reason = Request("closed", "returnReasons", new JsonArray(new JsonObject { ["name"] = "Hidden" }));
            (await write.PostAsJsonAsync($"{Url}/import", reason)).IsSuccessStatusCode.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Export_HasMarketsOnlyForPeopleWhoMaySeeThem_AndSaysSo()
    {
        var alias = $"m{Guid.NewGuid():N}";
        await ChangeAsync(async db =>
        {
            db.Add(new Market { Name = alias, Alias = alias, CurrencyCode = "EUR" });
            await db.SaveChangesAsync();
        });
        using var settingsOnly = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Settings.Read);
        using var both = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read);

        var limited = await settingsOnly.GetStringAsync($"{Url}/export");
        var full = await both.GetStringAsync($"{Url}/export");

        limited.ShouldNotContain(alias);
        JsonNode.Parse(limited)!["leftOut"]!.AsArray().Select(x => x!.GetValue<string>()).ShouldBe(["markets"]);
        JsonNode.Parse(limited)!["storeSettings"].ShouldNotBeNull();
        full.ShouldContain(alias);
        JsonNode.Parse(full)!["leftOut"].ShouldBeNull();
    }

    private async Task ChangeAsync(Func<MerchelloDbContext, Task> change)
    {
        await using var services = site.Services.CreateAsyncScope();
        using (var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(change);
            scope.Complete();
        }

        var cache = services.ServiceProvider.GetRequiredService<ICacheService>();
        foreach (var tag in new[] { Constants.CacheTags.StoreDirectory, Constants.CacheTags.StoreSettings, Constants.CacheTags.Markets })
        {
            await cache.RemoveByTagAsync(tag);
        }
    }

    private static JsonObject Request(string storeKey, string section, JsonNode value) => new()
    {
        ["dryRun"] = false,
        ["snapshot"] = new JsonObject { ["storeKey"] = storeKey, [section] = value }
    };

    private static async Task<string> WarningsAsync(HttpClient client, JsonObject request)
    {
        using var response = await client.PostAsJsonAsync($"{Url}/preview", request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("warnings").GetRawText();
    }
}
