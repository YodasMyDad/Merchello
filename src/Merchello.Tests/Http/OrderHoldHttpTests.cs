using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Placing and releasing a hold through the real pipeline, signed in as Backoffice staff.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class OrderHoldHttpTests(MerchelloHttpFixture site)
{
    private const string OrdersUrl = "/umbraco/api/v1/orders";

    [Fact]
    public async Task StaffWhoMayEditOrders_PlaceAndReleaseAHold()
    {
        var (invoiceId, orderId) = await SeedAsync();
        using var staff = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write);

        var before = await GetOrderAsync(staff, invoiceId);
        before.GetProperty("canPlaceHold").GetBoolean().ShouldBeTrue();
        before.GetProperty("hold").ValueKind.ShouldBe(JsonValueKind.Null);
        using var placed = await staff.PostAsJsonAsync($"{OrdersUrl}/{orderId}/hold", new { reason = "Check the address" });
        placed.StatusCode.ShouldBe(HttpStatusCode.OK, await placed.Content.ReadAsStringAsync());

        var hold = (await GetOrderAsync(staff, invoiceId)).GetProperty("hold");
        hold.GetProperty("source").GetString().ShouldBe("Staff");
        hold.GetProperty("reason").GetString().ShouldBe("Check the address");
        hold.GetProperty("releaseStatusLabel").GetString().ShouldBe("Ready to Fulfill");
        hold.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ShouldBe(["NotFullyPaid"]);

        // A warning nobody has seen stops the release
        using var unseen = await ReleaseAsync(staff, orderId, hold, warnings: []);
        unseen.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using var released = await ReleaseAsync(staff, orderId, hold, warnings: ["NotFullyPaid"]);
        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        (await released.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("statusLabel").GetString().ShouldBe("Ready to Fulfill");

        using var again = await ReleaseAsync(staff, orderId, hold, warnings: ["NotFullyPaid"]);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task StaffWhoMayOnlyReadOrders_CanDoNeither()
    {
        var (_, orderId) = await SeedAsync();
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Orders.Read);

        using var placed = await reader.PostAsJsonAsync($"{OrdersUrl}/{orderId}/hold", new { reason = "x" });
        using var released = await reader.PostAsJsonAsync($"{OrdersUrl}/{orderId}/hold/release", new { holdVersion = "", reason = "x" });

        placed.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        released.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task WrongRequests_AreExplained()
    {
        var (_, orderId) = await SeedAsync();
        using var admin = await site.CreateAdministratorClientAsync();

        using var noReason = await admin.PostAsJsonAsync($"{OrdersUrl}/{orderId}/hold", new { reason = " " });
        using var unknown = await admin.PostAsJsonAsync($"{OrdersUrl}/{Guid.NewGuid()}/hold", new { reason = "x" });

        noReason.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noReason.Content.ReadAsStringAsync()).ShouldContain("reason is required");
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static Task<HttpResponseMessage> ReleaseAsync(HttpClient client, Guid orderId, JsonElement hold, string[] warnings) =>
        client.PostAsJsonAsync($"{OrdersUrl}/{orderId}/hold/release", new
        {
            holdVersion = hold.GetProperty("version").GetString(),
            acknowledgedWarnings = warnings,
            reason = "Checked"
        });

    private static async Task<JsonElement> GetOrderAsync(HttpClient client, Guid invoiceId) =>
        (await client.GetFromJsonAsync<JsonElement>($"{OrdersUrl}/{invoiceId}")).GetProperty("orders").EnumerateArray().Single();

    private async Task<(Guid InvoiceId, Guid OrderId)> SeedAsync()
    {
        var ids = (InvoiceId: Guid.Empty, OrderId: Guid.Empty);
        await site.SeedAsync(data =>
        {
            var order = data.CreateOrder(status: OrderStatus.ReadyToFulfill);
            data.CreateLineItem(order, name: "Item", amount: 100m);
            ids = (order.InvoiceId, order.Id);
        });
        return ids;
    }
}
