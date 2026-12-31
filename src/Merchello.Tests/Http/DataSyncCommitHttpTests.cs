using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Starts an import the way the backoffice, older cached clients and API callers do.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class DataSyncCommitHttpTests(MerchelloHttpFixture site)
{
    private const string Url = "/umbraco/api/v1/data-sync";

    [Theory]
    [InlineData(null, "Acme")] // no body and no content type
    [InlineData("", "Acme")]
    [InlineData("{}", "Acme")]
    [InlineData("{\"clearBlankValues\":false}", "Acme")]
    [InlineData("{\"clearBlankValues\":true,\"clearFingerprint\":\"<from the preview>\"}", null)]
    [InlineData("{\"clearBlankValues\":true}", "Acme", HttpStatusCode.BadRequest)]
    [InlineData("{\"clearBlankValues\":true,\"clearFingerprint\":\"0123\"}", "Acme", HttpStatusCode.BadRequest)]
    public async Task Commit_ClearsBlankValuesOnlyWhenTheRequestSaysSo(
        string? body, string? expectedVendor, HttpStatusCode expectedStatus = HttpStatusCode.OK)
    {
        var handle = $"commit-{Guid.NewGuid():N}";
        await site.SeedAsync(data =>
        {
            var root = data.CreateProductRoot(handle, data.CreateTaxGroup(handle), data.CreateProductType(handle, handle));
            (root.RootUrl, root.Vendor) = (handle, "Acme");
            data.CreateProduct(handle, root, 10m).Sku = handle;
        });
        using var client = await site.CreateAdministratorClientAsync();
        using var upload = new MultipartFormDataContent
        {
            { new StringContent($"Handle,Title,Vendor,Variant SKU,Variant Price\n{handle},{handle},,{handle},12\n"), "file", "products.csv" }
        };
        using var uploaded = await client.PostAsync($"{Url}/sessions/upload", upload);
        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync());
        var session = await uploaded.Content.ReadFromJsonAsync<JsonElement>();
        var valueToClear = session.GetProperty("dryRunPreview").GetProperty("valuesToClear").EnumerateArray().ShouldHaveSingleItem();
        (valueToClear.GetProperty("column").GetString(), valueToClear.GetProperty("count").GetInt32()).ShouldBe(("Vendor", 1));

        var fingerprint = session.GetProperty("dryRunPreview").GetProperty("clearFingerprint").GetString();
        fingerprint.ShouldNotBeNullOrWhiteSpace();
        body = body?.Replace("<from the preview>", fingerprint);
        using var content = body == null ? null : new StringContent(body, Encoding.UTF8, "application/json");
        using var commit = await client.PostAsync($"{Url}/sessions/{session.GetProperty("id").GetGuid()}/commit", content);
        commit.StatusCode.ShouldBe(expectedStatus, await commit.Content.ReadAsStringAsync());
        if (expectedStatus != HttpStatusCode.OK)
        {
            (await commit.Content.ReadAsStringAsync()).ShouldContain("Vendor (1)");
            (await WaitForPriceAsync(handle, 10m)).ShouldBe((expectedVendor, 10m));
            return;
        }

        var runId = (await commit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using (var scope = site.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Core.DataSync.Services.Interfaces.IDataSyncService>().TryProcessNextQueuedRunAsync();
        }

        var (vendor, price) = await WaitForPriceAsync(handle, 12m);
        (vendor, price).ShouldBe((expectedVendor, 12m), $"run {runId}");
    }

    /// <summary>
    /// The background job of the site may have taken the run first.
    /// </summary>
    private async Task<(string? Vendor, decimal Price)> WaitForPriceAsync(string sku, decimal price)
    {
        (string?, decimal) current = default;
        for (var attempt = 0; attempt < 100 && current.Item2 != price; attempt++)
        {
            await Task.Delay(attempt == 0 ? 0 : 100);
            await using var services = site.Services.CreateAsyncScope();
            using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
            current = await scope.ExecuteWithContextAsync(async db =>
            {
                var product = await db.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync(p => p.Sku == sku);
                return (product.ProductRoot.Vendor, product.Price);
            });
            scope.Complete();
        }

        return current;
    }
}
