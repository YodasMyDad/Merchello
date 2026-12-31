using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Backoffice requests through the real pipeline, signed in with tokens that Umbraco issued.
/// </summary>
[Collection(HttpTestCollection.Name)]
public partial class BackofficeHttpTests(MerchelloHttpFixture site)
{
    private const string OrdersUrl = "/umbraco/api/v1/orders";
    private const string FilterGroupsUrl = "/umbraco/api/v1/filter-groups";

    [Fact]
    public async Task EveryBackofficeAction_RejectsARequestWithoutCredentials()
    {
        var actions = site.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(x => x.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action &&
                        typeof(MerchelloApiControllerBase).IsAssignableFrom(action.ControllerTypeInfo))
            .SelectMany(x => x.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods.Select(method => (
                Method: method,
                Url: ToUrl(x.RoutePattern.RawText!),
                IsUpload: x.Metadata.GetMetadata<ConsumesAttribute>() != null)))
            .Distinct()
            .ToList();
        actions.Count.ShouldBeGreaterThan(500);
        using var client = site.CreateClient();

        var open = new List<string>();
        foreach (var (method, url, isUpload) in actions)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            if (isUpload)
            {
                request.Content = new MultipartFormDataContent { { new StringContent("sku"), "file", "products.csv" } };
            }

            using var response = await client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                open.Add($"{method} {url} -> {(int)response.StatusCode}");
            }
        }

        open.ShouldBeEmpty();
    }

    [Fact]
    public async Task Permissions_DecideWhatASignedInUserMayDo()
    {
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Orders.Read);
        using var withoutPermission = await site.CreateBackofficeClientAsync(hasMerchelloSection: true);
        using var withoutSection = await site.CreateBackofficeClientAsync(hasMerchelloSection: false, MerchelloPermissions.Orders.Read);

        (await GetStatusAsync(reader, OrdersUrl)).ShouldBe(HttpStatusCode.OK);
        (await GetStatusAsync(reader, FilterGroupsUrl)).ShouldBe(HttpStatusCode.Forbidden);
        (await GetStatusAsync(withoutPermission, OrdersUrl)).ShouldBe(HttpStatusCode.Forbidden);
        (await GetStatusAsync(withoutSection, OrdersUrl)).ShouldBe(HttpStatusCode.Forbidden);

        using var delete = await reader.PostAsJsonAsync($"{OrdersUrl}/delete", new { ids = new[] { Guid.NewGuid() } });
        delete.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Orders_ArePagedAndSerializedForTheBackoffice()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        await site.SeedAsync(data => data.CreatePayment(data.CreateInvoice(email, total: 1234.5m)));
        using var client = await site.CreateAdministratorClientAsync();

        var page = await client.GetFromJsonAsync<JsonElement>($"{OrdersUrl}?search={email}&page=1&pageSize=10");

        page.GetProperty("totalItems").GetInt32().ShouldBe(1);
        var order = page.GetProperty("items").EnumerateArray().Single();
        order.GetProperty("total").GetDecimal().ShouldBe(1234.5m);
        order.GetProperty("paymentStatusDisplay").GetString().ShouldBe("Paid");
    }

    [Fact]
    public async Task FilterGroup_CanBeCreatedReadAndDeleted()
    {
        using var client = await site.CreateAdministratorClientAsync();
        var name = $"Colour {Guid.NewGuid():N}";

        using var created = await client.PostAsJsonAsync(FilterGroupsUrl, new { name });
        created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await client.GetFromJsonAsync<JsonElement>($"{FilterGroupsUrl}/{id}")).GetProperty("name").GetString().ShouldBe(name);

        using var deleted = await client.DeleteAsync($"{FilterGroupsUrl}/{id}");
        deleted.IsSuccessStatusCode.ShouldBeTrue();
        (await GetStatusAsync(client, $"{FilterGroupsUrl}/{id}")).ShouldBe(HttpStatusCode.NotFound);
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        return response.StatusCode;
    }

    /// <summary>Fills a route template with values that satisfy its constraints.</summary>
    private static string ToUrl(string template) => "/" + RouteParameter().Replace(template, match =>
        match.Groups["constraints"].Value switch
        {
            var x when x.Contains("guid") => Guid.NewGuid().ToString(),
            var x when x.Contains("int") => "1",
            var x when x.Contains("apiVersion") => "1",
            _ => "value"
        });

    [GeneratedRegex(@"\{(?<name>[^:}?=]+)(?<constraints>[^}]*)\}")]
    private static partial Regex RouteParameter();
}
