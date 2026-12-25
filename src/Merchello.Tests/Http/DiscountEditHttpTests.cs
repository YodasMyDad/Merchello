using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Two people have the same discount open. The form sends every field, so the second save holds the old values of the first.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class DiscountEditHttpTests(MerchelloHttpFixture site)
{
    [Fact]
    public async Task SecondOfTwoOpenForms_IsRefused_UntilItIsLoadedAgain()
    {
        var url = await CreateDiscountAsync();
        using var staff = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);
        var first = await LoadAsync(staff, url);
        var second = await LoadAsync(staff, url);

        first["value"] = 5; // corrects a mistake
        (await staff.PutAsJsonAsync(url, first)).StatusCode.ShouldBe(HttpStatusCode.OK);
        second["name"] = "Winter sale";
        using var refused = await staff.PutAsJsonAsync(url, second);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("isChangedSinceLoaded").GetBoolean().ShouldBeTrue();
        problem.GetProperty("errors")[0].GetString()!.ShouldContain("Load the discount again");
        var now = await LoadAsync(staff, url);
        now["value"]!.GetValue<decimal>().ShouldBe(5m);
        now["name"]!.GetValue<string>().ShouldBe("Sale");

        now["name"] = "Winter sale";
        (await staff.PutAsJsonAsync(url, now)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var saved = await LoadAsync(staff, url);
        saved["value"]!.GetValue<decimal>().ShouldBe(5m);
        saved["name"]!.GetValue<string>().ShouldBe("Winter sale");
    }

    /// <summary>The form keeps the answer of its save, not a new read.</summary>
    [Fact]
    public async Task OneOpenForm_CanBeSavedAgainAndAgain()
    {
        var url = await CreateDiscountAsync();
        using var staff = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);
        var form = await LoadAsync(staff, url);
        for (var value = 1; value <= 3; value++)
        {
            form["value"] = value;
            using var answer = await staff.PutAsJsonAsync(url, form);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK);
            form = (await answer.Content.ReadFromJsonAsync<JsonObject>())!;
        }

        using var paused = await staff.PostAsync($"{url}/deactivate", null);
        form = (await paused.Content.ReadFromJsonAsync<JsonObject>())!;
        form["name"] = "Paused sale";
        (await staff.PutAsJsonAsync(url, form)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ClientThatSendsNoVersion_SavesAsBefore()
    {
        var url = await CreateDiscountAsync();
        using var staff = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);

        (await staff.PutAsJsonAsync(url, new { value = 5 })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await staff.PutAsJsonAsync(url, new { name = "Winter sale" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var saved = await LoadAsync(staff, url);
        saved["value"]!.GetValue<decimal>().ShouldBe(5m);
        saved["name"]!.GetValue<string>().ShouldBe("Winter sale");
    }

    /// <summary>In a sale orders come in all the time. They are no edits.</summary>
    [Fact]
    public async Task OrderThatUsesTheDiscount_DoesNotStopTheForm()
    {
        var url = await CreateDiscountAsync();
        using var staff = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);
        var form = await LoadAsync(staff, url);
        Invoice? invoice = null;
        await site.SeedAsync(data => invoice = data.CreateInvoice());
        using (var scope = site.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IDiscountService>().TryRecordUsageAsync(
                Guid.Parse(url[(url.LastIndexOf('/') + 1)..]), invoice!.Id, null, 1m, totalUsageLimit: 100, perCustomerLimit: null)).ShouldBeTrue();
        }

        form["name"] = "Winter sale";
        (await staff.PutAsJsonAsync(url, form)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task<string> CreateDiscountAsync()
    {
        using var scope = site.Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "Sale", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Code, Code = $"SALE-{Guid.NewGuid():N}",
            ValueType = DiscountValueType.Percentage, Value = 50m, StartsAt = DateTime.UtcNow.AddDays(-1)
        });
        created.Success.ShouldBeTrue();
        return $"/umbraco/api/v1/discounts/{created.ResultObject!.Id}";
    }

    private static async Task<JsonObject> LoadAsync(HttpClient client, string url) => (await client.GetFromJsonAsync<JsonObject>(url))!;
}
