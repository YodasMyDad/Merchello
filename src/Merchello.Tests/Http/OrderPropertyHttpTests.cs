using System.Net;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Services;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Staff edit the fields that a shop adds to its orders. The records that Merchello keeps in the same place are not theirs.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class OrderPropertyHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);
    private HttpClient _staff = null!;
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        _staff = await site.CreateAdministratorClientAsync();
        await site.SeedAsync(data =>
        {
            _invoice = data.CreateInvoiceWithOrders(1, 1, 10m);
            foreach (var name in InternalInvoiceFields.Names)
            {
                _invoice.ExtendedData[name] = "kept";
            }
        });
    }

    public Task DisposeAsync()
    {
        _staff.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AFieldOfMerchello_CannotBeChangedOrRemoved()
    {
        foreach (var name in InternalInvoiceFields.Names)
        {
            foreach (var (written, value) in new[] { (name, ""), (name.ToUpperInvariant(), "other"), ($" {name.ToLowerInvariant()} ", "other") })
            {
                (await SaveAsync(written, value)).Status.ShouldBe(HttpStatusCode.BadRequest, written);
            }
        }

        var data = await ReadAsync();
        data.Count.ShouldBe(InternalInvoiceFields.Names.Count);
        data.Values.ShouldAllBe(v => v == "kept");
    }

    [Fact]
    public async Task AFieldOfTheShop_IsSaved()
    {
        (await SaveAsync("erpReference", "ERP-42")).Status.ShouldBe(HttpStatusCode.OK);

        (await ReadAsync())["erpReference"].ShouldBe("ERP-42");
    }

    private Task<QuoteShop.Answer> SaveAsync(string alias, string value) =>
        _shop.SendAsync(_staff, HttpMethod.Put, $"/umbraco/api/v1/orders/{_invoice.Id}/extended-data", new { alias, value });

    private async Task<Dictionary<string, string?>> ReadAsync() =>
        (await _shop.QueryAsync(db => db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id)))
        .ExtendedData.ToDictionary(x => x.Key, x => x.Value.UnwrapJsonElement()?.ToString());
}
