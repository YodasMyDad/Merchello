using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Whoever reads a gift card code can spend the card. Through the real pipeline: who sees one, and who may change cards.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class GiftCardHttpTests(MerchelloHttpFixture site)
{
    private const string Url = "/umbraco/api/v1/gift-cards";

    [Fact]
    public async Task GiftCardList_ReadOnlyUser_ReturnsMaskedCodeOnly()
    {
        var (id, code) = await IssueAsync();
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);

        foreach (var path in new[] { $"{Url}?pageSize=200", $"{Url}/{id}", $"{Url}/{id}/transactions", $"{Url}?search={code}" })
        {
            var body = await reader.GetStringAsync(path);
            body.ShouldNotContain(code);
        }

        (await reader.GetStringAsync($"{Url}/{id}")).ShouldContain($"GC-****-{code[^4..]}");
    }

    [Fact]
    public async Task Search_FindsTheWholeCodeAndTheLastFour_ButNoOtherPart()
    {
        var (id, code) = await IssueAsync();
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);

        async Task<bool> FindsAsync(string search) =>
            (await reader.GetStringAsync($"{Url}?pageSize=200&search={Uri.EscapeDataString(search)}")).Contains(id.ToString());

        (await FindsAsync(code.ToLowerInvariant())).ShouldBeTrue();
        (await FindsAsync(code[^4..])).ShouldBeTrue();
        (await FindsAsync($"GC-****-{code[^4..]}")).ShouldBeTrue();
        (await FindsAsync(code[..8])).ShouldBeFalse();
        (await FindsAsync(code[^5..])).ShouldBeFalse();
    }

    [Fact]
    public async Task SearchInTheBody_FindsTheSameCardsAsTheUrl()
    {
        var (id, code) = await IssueAsync();
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);
        using var other = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Orders.Read);

        using var found = await reader.PostAsJsonAsync($"{Url}/search", new { search = code, status = 10, page = 1, pageSize = 25 });
        using var refused = await other.PostAsJsonAsync($"{Url}/search", new { search = code });

        var body = await found.Content.ReadAsStringAsync();
        found.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldBe(await reader.GetStringAsync($"{Url}?search={code}&status=10"));
        body.ShouldContain(id.ToString());
        body.ShouldNotContain(code);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LookupByCode_InTheBody_FindsTheCardAndDoesNotRepeatTheCode()
    {
        var (id, code) = await IssueAsync();
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);

        using var found = await reader.PostAsJsonAsync($"{Url}/by-code", new { code });
        using var unknown = await reader.PostAsJsonAsync($"{Url}/by-code", new { code = "GC-DOESNOTEXIST" });

        var body = await found.Content.ReadAsStringAsync();
        found.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldContain(id.ToString());
        body.ShouldNotContain(code);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reveal_NeedsItsOwnPermission_AndIsInTheAuditTrail()
    {
        var (id, code) = await IssueAsync();
        using var manager = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write, MerchelloPermissions.GiftCards.Manage);
        using var viewer = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.GiftCards.ViewCodes);

        using var refused = await manager.PostAsync($"{Url}/{id}/reveal-code", null);
        using var revealed = await viewer.PostAsync($"{Url}/{id}/reveal-code", null);
        using var unknown = await viewer.PostAsync($"{Url}/{Guid.NewGuid()}/reveal-code", null);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        revealed.StatusCode.ShouldBe(HttpStatusCode.OK);
        revealed.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await revealed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe(code);
        var entries = await ReadAsync(db => db.AuditTrailEntries.AsNoTracking().Where(a => a.EntityId == id).ToListAsync());
        var entry = entries.Where(a => a.ActionDescription!.Contains("revealed")).ShouldHaveSingleItem();
        entry.UserId.ShouldNotBeNull();
        JsonSerializer.Serialize(entries).ShouldNotContain(code);
    }

    [Fact]
    public async Task DiscountsWrite_AloneCannotChangeCards_ButGiftCardsManageCan()
    {
        var (id, _) = await IssueAsync();
        using var discounts = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);
        using var manager = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.GiftCards.Manage);
        var changes = new (string Path, object Body)[]
        {
            ("", new { initialBalance = 10, currencyCode = "GBP" }),
            ("/bulk", new { count = 1, initialBalance = 10, currencyCode = "GBP" }),
            ($"/{id}/adjust", new { deltaAmount = 5, reason = "Goodwill" }),
            ($"/{id}/reload", new { amount = 5 }),
            ($"/{id}/suspend", new { reason = "Check" }),
            ($"/{id}/activate", new { }),
            ($"/{id}/cancel", new { reason = "Check" })
        };

        foreach (var (path, body) in changes)
        {
            using var refused = await discounts.PostAsJsonAsync(Url + path, body);
            using var allowed = await manager.PostAsJsonAsync(Url + path, body);

            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
            allowed.IsSuccessStatusCode.ShouldBeTrue($"{path}: {await allowed.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task PrintedNumberThatIsTheCode_IsMaskedToo()
    {
        var code = $"PRINT{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var (id, _) = await IssueAsync(new { initialBalance = 10, currencyCode = "GBP", customCode = code, physicalCardNumber = code });
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);

        (await reader.GetStringAsync($"{Url}/{id}")).ShouldNotContain(code);
    }

    [Fact]
    public async Task Reveal_ByAnApiKey_NeedsThePermissionAndTheStore_AndNamesTheKeyInTheAuditTrail()
    {
        var (id, code) = await IssueAsync();
        using var admin = await site.CreateAdministratorClientAsync();
        using var createdStore = await admin.PostAsJsonAsync("/umbraco/api/v1/stores", new
        {
            displayName = "Other", storeKey = $"other-{Guid.NewGuid():N}"[..30], storeCurrencyCode = "GBP"
        });
        var otherStoreId = (await createdStore.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        try
        {
            using var viewer = await CreateKeyClientAsync(admin, null, MerchelloPermissions.Discounts.Read, MerchelloPermissions.GiftCards.ViewCodes);
            using var manager = await CreateKeyClientAsync(admin, null, MerchelloPermissions.Discounts.Write, MerchelloPermissions.GiftCards.Manage);
            using var otherStore = await CreateKeyClientAsync(admin, otherStoreId, MerchelloPermissions.GiftCards.ViewCodes);

            using var refused = await manager.PostAsync($"{Url}/{id}/reveal-code", null);
            using var hidden = await otherStore.PostAsync($"{Url}/{id}/reveal-code", null);
            using var revealed = await viewer.PostAsync($"{Url}/{id}/reveal-code", null);

            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            revealed.StatusCode.ShouldBe(HttpStatusCode.OK, await revealed.Content.ReadAsStringAsync());
            (await revealed.Content.ReadAsStringAsync()).ShouldContain(code);
            var entry = (await ReadAsync(db => db.AuditTrailEntries.AsNoTracking().Where(a => a.EntityId == id).ToListAsync()))
                .Where(a => a.ActionDescription!.Contains("revealed")).ShouldHaveSingleItem();
            entry.UserName.ShouldStartWith("API Key: ERP (mk_");
            entry.Source.ShouldBe("API");
        }
        finally
        {
            // The site is shared: with one active store left it is a single-store site again.
            (await admin.DeleteAsync($"/umbraco/api/v1/stores/{otherStoreId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task ApiKeyWithGiftCardsManage_ChangesCards_AndDiscountsWriteAloneDoesNot()
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var discounts = await CreateKeyClientAsync(admin, null, MerchelloPermissions.Discounts.Write);
        using var manager = await CreateKeyClientAsync(admin, null, MerchelloPermissions.GiftCards.Manage);
        var card = new { initialBalance = 10, currencyCode = "GBP" };

        using var refused = await discounts.PostAsJsonAsync(Url, card);
        using var allowed = await manager.PostAsJsonAsync(Url, card);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        allowed.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task ShortCode_IsHiddenCompletelyInTheAuditTrail()
    {
        // Letters that no ID or time in the audit trail has, so they are only found when the code is really there
        const string code = "QZXWVK";
        var (id, _) = await IssueAsync(new { initialBalance = 10, currencyCode = "GBP", customCode = code });

        var entries = await ReadAsync(db => db.AuditTrailEntries.AsNoTracking().Where(a => a.EntityId == id).ToListAsync());

        entries.ShouldNotBeEmpty();
        JsonSerializer.Serialize(entries).ShouldNotContain(code[^4..]);
    }

    /// <summary>
    /// A refund that was for the gift card or for the jacket: staff with the permission issue the card, once.
    /// </summary>
    [Fact]
    public async Task UnclearCard_IsListedAndIssuedOnce_WithGiftCardsManage()
    {
        Invoice invoice = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse(Guid.NewGuid().ToString("N"));
            invoice = data.CreateInvoice(total: 100m);
            var order = data.CreateOrder(invoice, warehouse, status: OrderStatus.ReadyToFulfill);
            data.CreateLineItem(order, name: "Voucher", amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            data.CreateLineItem(order, name: "Jacket", amount: 50m, taxRate: 0m);
            var payment = data.CreatePayment(invoice, 100m);
            var refund = data.CreatePayment(invoice, -50m);
            refund.PaymentType = PaymentType.PartialRefund;
            refund.ParentPaymentId = payment.Id;
        });
        var path = $"{Url}/purchased/{invoice.Id}";
        using var discounts = await site.CreateBackofficeClientAsync(
            hasMerchelloSection: true, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Discounts.Write);
        using var manager = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.GiftCards.Manage);

        var card = (await manager.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().ShouldHaveSingleItem();
        card.GetProperty("name").GetString().ShouldBe("Voucher");
        card.GetProperty("unclearRefundAmount").GetDecimal().ShouldBe(50m);
        var body = new { lineItemId = card.GetProperty("lineItemId").GetGuid(), issuanceIndex = card.GetProperty("issuanceIndex").GetInt32() };

        using var refusedList = await discounts.GetAsync(path);
        using var refusedIssue = await discounts.PostAsJsonAsync($"{path}/issue", body);
        using var issued = await manager.PostAsJsonAsync($"{path}/issue", body);
        using var again = await manager.PostAsJsonAsync($"{path}/issue", body);

        refusedList.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        refusedIssue.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        issued.StatusCode.ShouldBe(HttpStatusCode.OK, await issued.Content.ReadAsStringAsync());
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await manager.GetFromJsonAsync<JsonElement>(path)).GetArrayLength().ShouldBe(0);
        var codes = await ReadAsync(db => db.GiftCards.AsNoTracking().Where(g => g.SourceInvoiceId == invoice.Id).Select(g => g.Code).ToListAsync());
        (await issued.Content.ReadAsStringAsync()).ShouldNotContain(codes.ShouldHaveSingleItem());
    }

    /// <summary>
    /// A physical card has its code printed in groups. The code and the printed number are then the same secret.
    /// </summary>
    [Theory]
    [InlineData("{0}{1}{2}{3}", "{0}{1}{2}{3}")]
    [InlineData("{0}{1}{2}{3}", "{0} {1} {2} {3}")]
    [InlineData("{0}{1}{2}{3}", "{0}-{1}-{2}-{3}")]
    [InlineData("GC-{0}{1}{2}{3}", "{0}{1}{2}{3}")]
    [InlineData("{0}{1}{2}{3}", "No. {0} {1} {2} {3}")]
    public async Task PhysicalCard_ReadOnlyUser_DoesNotSeeTheCode(string codeFormat, string printedFormat)
    {
        var parts = Enumerable.Range(0, 4).Select(_ => (object)Random.Shared.Next(1000, 9999).ToString()).ToArray();
        var code = string.Format(codeFormat, parts);
        using var manager = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.GiftCards.Manage);
        using var reader = await site.CreateBackofficeClientAsync(hasMerchelloSection: true, MerchelloPermissions.Discounts.Read);
        using var created = await manager.PostAsJsonAsync(Url, new
        {
            initialBalance = 50, currencyCode = "GBP", cardType = 10, customCode = code, physicalCardNumber = string.Format(printedFormat, parts), activateImmediately = true
        });
        var body = await created.Content.ReadAsStringAsync();
        created.IsSuccessStatusCode.ShouldBeTrue(body);
        var id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();

        var seen = JsonDocument.Parse(await reader.GetStringAsync($"{Url}/{id}")).RootElement;

        var digits = string.Concat((seen.GetProperty("physicalCardNumber").GetString() ?? "").Where(char.IsAsciiDigit));
        digits.ShouldNotBe(string.Concat(parts), "The reader sees every digit of the code");
    }

    /// <summary>
    /// Code that was built before these classes needed more services calls the constructors from then.
    /// </summary>
    [Fact]
    public async Task EarlierConstructors_StillIssueAndListCards()
    {
        Payment payment = null!;
        await site.SeedAsync(data =>
        {
            var invoice = data.CreateInvoice(total: 50m);
            var order = data.CreateOrder(invoice, data.CreateWarehouse(Guid.NewGuid().ToString("N")), status: OrderStatus.ReadyToFulfill);
            data.CreateLineItem(order, name: "Voucher", amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            payment = data.CreatePayment(invoice, 50m);
        });
        await using var services = site.Services.CreateAsyncScope();
        var get = services.ServiceProvider;
        var giftCards = get.GetRequiredService<IGiftCardService>();
        var controller = new GiftCardsApiController(giftCards)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = get } }
        };
        ((OkObjectResult)await controller.GetWaitingGiftCards(payment.InvoiceId)).Value
            .ShouldBeAssignableTo<System.Collections.IEnumerable>()!.Cast<object>().Count().ShouldBe(1);

        await new GiftCardPurchaseFulfilmentHandler(
            get.GetRequiredService<IInvoiceService>(),
            get.GetRequiredService<IPaymentService>(),
            giftCards,
            NullLogger<GiftCardPurchaseFulfilmentHandler>.Instance).HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        (await giftCards.GetGiftCardsBySourceInvoiceAsync(payment.InvoiceId)).Count.ShouldBe(1);
    }

    private async Task<HttpClient> CreateKeyClientAsync(HttpClient admin, Guid? storeId, params string[] permissions)
    {
        using var created = await admin.PostAsJsonAsync("/umbraco/api/v1/api-keys", new { name = "ERP", storeId, permissions });
        var body = await created.Content.ReadAsStringAsync();
        created.IsSuccessStatusCode.ShouldBeTrue(body);
        var client = site.CreateClient();
        client.DefaultRequestHeaders.Add(
            CommerceApiKeyAuthenticationDefaults.HeaderName,
            JsonDocument.Parse(body).RootElement.GetProperty("plaintextKey").GetString());
        return client;
    }

    private async Task<(Guid Id, string Code)> IssueAsync(object? card = null)
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var issued = await admin.PostAsJsonAsync(Url, card ?? new { initialBalance = 50, currencyCode = "GBP", isReloadable = true });
        issued.StatusCode.ShouldBe(HttpStatusCode.Created, await issued.Content.ReadAsStringAsync());
        var body = await issued.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("id").GetGuid(), body.GetProperty("code").GetString()!);
    }

    private async Task<T> ReadAsync<T>(Func<MerchelloDbContext, Task<T>> read)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(read);
        scope.Complete();
        return result;
    }
}
