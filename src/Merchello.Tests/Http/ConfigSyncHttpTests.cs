using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>A config import needs the same permissions as making each change by hand.</summary>
[Collection(HttpTestCollection.Name)]
public class ConfigSyncHttpTests(MerchelloHttpFixture site)
{
    private const string Url = "/umbraco/api/v1/config-sync";

    [Fact]
    public async Task Import_ThatChangesAMarket_NeedsThePermissionToChangeMarkets()
    {
        using var settingsOnly = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write);
        using var both = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write, MerchelloPermissions.Catalog.Write);
        var alias = $"m{Guid.NewGuid():N}";
        var request = await CreateRequestAsync(settingsOnly);
        request["snapshot"]!["markets"] = new JsonArray(new JsonObject { ["alias"] = alias, ["name"] = alias, ["currencyCode"] = "EUR" });

        using var preview = await settingsOnly.PostAsJsonAsync($"{Url}/preview", request);
        preview.StatusCode.ShouldBe(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("warnings").EnumerateArray()
            .ShouldContain(w => w.GetString()!.Contains(MerchelloPermissions.Catalog.Write));

        // Rights that the caller gives itself in the body must not count.
        request["context"] = new JsonObject { ["canChangeMarkets"] = true };
        using var refused = await settingsOnly.PostAsJsonAsync($"{Url}/import", request);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).ShouldContain(MerchelloPermissions.Catalog.Write);
        (await CountMarketsAsync(alias)).ShouldBe(0);

        using var allowed = await both.PostAsJsonAsync($"{Url}/import", request);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
        (await CountMarketsAsync(alias)).ShouldBe(1);

        // The same file again changes no market, so the person with only the settings permission can import it.
        using var unchanged = await settingsOnly.PostAsJsonAsync($"{Url}/import", request);
        unchanged.StatusCode.ShouldBe(HttpStatusCode.OK, await unchanged.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Import_IsInTheAuditTrailWithThePersonAndTheBackoffice()
    {
        using var client = await site.CreateAdministratorClientAsync();
        var request = await CreateRequestAsync(client);
        var name = $"r{Guid.NewGuid():N}";
        request["snapshot"]!["returnReasons"] = new JsonArray(new JsonObject { ["name"] = name });

        using var response = await client.PostAsJsonAsync($"{Url}/import", request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var entry = await scope.ExecuteWithContextAsync(db => db.AuditTrailEntries.AsNoTracking()
            .SingleAsync(e => e.EntityType == "StoreConfiguration" && e.ChangesJson!.Contains(name)));
        scope.Complete();
        entry.Source.ShouldBe("Backoffice");
        entry.UserId.ShouldNotBeNull();
        entry.UserName!.ShouldContain("@example.com");
    }

    /// <summary>An import of nothing but what a test adds, so that the tests of this site do not disturb each other.</summary>
    private static async Task<JsonObject> CreateRequestAsync(HttpClient client)
    {
        var file = JsonNode.Parse(await client.GetStringAsync($"{Url}/export"))!;
        return new JsonObject
        {
            ["dryRun"] = false,
            ["snapshot"] = new JsonObject { ["storeKey"] = file["storeKey"]!.DeepClone() }
        };
    }

    private async Task<int> CountMarketsAsync(string alias)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var count = await scope.ExecuteWithContextAsync(db => db.Markets.CountAsync(m => m.Alias == alias));
        scope.Complete();
        return count;
    }
}
