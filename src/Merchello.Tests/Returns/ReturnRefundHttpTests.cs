using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// The refund and preview addresses over HTTP: permissions, store scope, and the body that older callers send.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class ReturnRefundHttpTests(MerchelloHttpFixture site)
{
    private const string Api = "/umbraco/api/v1";

    [Fact]
    public async Task RefundAndPreview_NeedTheRefundPermissionAndTheRightStore()
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var created = await admin.PostAsJsonAsync($"{Api}/stores", new { displayName = "Other", storeKey = $"other-{Guid.NewGuid():N}"[..30], storeCurrencyCode = "GBP" });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var otherStore = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var defaultStore = (await admin.GetFromJsonAsync<JsonElement>($"{Api}/stores")).EnumerateArray()
            .Single(x => x.GetProperty("isDefault").GetBoolean()).GetProperty("id").GetGuid();
        try
        {
            var id = await SeedReturnAsync(defaultStore);
            using var reader = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write);
            using var refunder = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund);
            using var anonymous = site.CreateClient();
            var before = await SnapshotAsync(id);

            (await SendAsync(anonymous, id, "refund/preview", null, null)).Status.ShouldBe(HttpStatusCode.Unauthorized);
            (await SendAsync(reader, id, "refund/preview", null, null)).Status.ShouldBe(HttpStatusCode.Forbidden);
            (await SendAsync(admin, id, "refund/preview", otherStore, new { })).Status.ShouldBe(HttpStatusCode.NotFound);
            (await SendAsync(admin, id, "refund", otherStore, new { })).Status.ShouldBe(HttpStatusCode.NotFound);
            var preview = await SendAsync(refunder, id, "refund/preview", defaultStore, new { });
            preview.Status.ShouldBe(HttpStatusCode.OK, preview.Body);
            preview.Body.ShouldContain("\"manualAmount\":50");
            (await SnapshotAsync(id)).ShouldBe(before);

            // The body of the 2.14.2 window
            var old = await SendAsync(refunder, id, "refund", defaultStore, new { returnTypeOverride = 1, restockingFee = 0, isManualRefund = false, reason = "x" });
            old.Status.ShouldBe(HttpStatusCode.OK, old.Body);
            old.Body[old.Body.IndexOf("\"manualAmountDue", StringComparison.Ordinal)..].ShouldStartWith("\"manualAmountDue\":50");
            old.Body.ShouldContain("by hand");
            var wrong = await SendAsync(refunder, id, "refund", defaultStore, new { manualAmountPaid = 49.99m });
            wrong.Status.ShouldBe(HttpStatusCode.BadRequest);
            var done = await SendAsync(refunder, id, "refund", defaultStore, new { manualAmountPaid = 50m });
            done.Status.ShouldBe(HttpStatusCode.OK, done.Body);
            (await SnapshotAsync(id)).ShouldContain("Completed");
        }
        finally
        {
            await admin.DeleteAsync($"{Api}/stores/{otherStore}");
        }
    }

    [Fact]
    public async Task Cancel_OfAReturnThatAnOlderVersionLeftBehind_NeedsTheNumberOfItsRefund()
    {
        using var admin = await site.CreateAdministratorClientAsync();
        var store = (await admin.GetFromJsonAsync<JsonElement>($"{Api}/stores")).EnumerateArray()
            .Single(x => x.GetProperty("isDefault").GetBoolean()).GetProperty("id").GetGuid();
        var id = await SeedReturnAsync(store, ReturnStatus.Processing);

        (await SendAsync(admin, id, "cancel", store, new { reason = "Mistake" })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(admin, id, "cancel", store, new { reason = "Mistake", refundsNotMade = new[] { 2 } })).Status.ShouldBe(HttpStatusCode.BadRequest);
        var cancelled = await SendAsync(admin, id, "cancel", store, new { reason = "Mistake", refundsNotMade = new[] { 1 } });

        cancelled.Status.ShouldBe(HttpStatusCode.OK, cancelled.Body);
        (await SnapshotAsync(id)).ShouldStartWith("Cancelled");
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, Guid id, string path, Guid? store, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Api}/returns/{id}/{path}") { Content = JsonContent.Create(body ?? new { }) };
        if (store.HasValue)
        {
            request.Headers.Add("X-Merchello-Store", store.ToString());
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<Guid> SeedReturnAsync(Guid storeId, ReturnStatus status = ReturnStatus.Received)
    {
        Return ret = null!;
        LineItem line = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            var customer = data.CreateCustomer($"{Guid.NewGuid():N}@example.com");
            var invoice = data.CreateInvoice(customer.Email, 50m, customer);
            invoice.StoreId = storeId;
            invoice.SubTotal = 50m;
            invoice.Tax = 0m;
            var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption(warehouse: warehouse), OrderStatus.Completed);
            line = data.CreateLineItem(order, null, "Thing", 1, 50m, isTaxable: false, taxRate: 0m);
            var payment = data.CreatePayment(invoice, 50m, currencyCode: invoice.CurrencyCode);
            payment.PaymentProviderAlias = "manual";
            ret = new Return
            {
                InvoiceId = invoice.Id, OrderId = order.Id, CustomerId = customer.Id, StoreId = storeId, RmaNumber = $"RMA-{Guid.NewGuid():N}"[..20],
                Status = status, CurrencyCode = invoice.CurrencyCode, RefundAmount = 50m
            };
        });
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await scope.ExecuteWithContextAsync<Task>(async db =>
        {
            var reason = await db.ReturnReasons.FirstOrDefaultAsync();
            if (reason == null)
            {
                reason = new ReturnReason { Name = "Other" };
                db.ReturnReasons.Add(reason);
            }

            ret.LineItems = [new ReturnLineItem { ReturnId = ret.Id, OriginalLineItemId = line.Id, ReturnReasonId = reason.Id, Name = "Thing", QuantityRequested = 1, QuantityReceived = 1, RefundAmount = 50m }];
            db.Returns.Add(ret);
            await db.SaveChangesAsync();
        });
        scope.Complete();
        return ret.Id;
    }

    private async Task<string> SnapshotAsync(Guid id)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var text = await scope.ExecuteWithContextAsync(async db =>
        {
            var ret = await db.Returns.AsNoTracking().SingleAsync(r => r.Id == id);
            var refunds = await db.Payments.CountAsync(p => p.InvoiceId == ret.InvoiceId && p.PaymentType != PaymentType.Payment);
            return $"{ret.Status} {ret.ConcurrencyStamp} {ret.DateUpdated:O} {ret.ExtendedData.Count} {refunds}";
        });
        scope.Complete();
        return text;
    }
}
