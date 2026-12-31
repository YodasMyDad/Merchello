using System.Net;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Staff change a draft order in the moment its buyer pays. Either staff are first, and the buyer is not told that the
/// order is placed, or the buyer is first, and the order stays.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteStaffRaceHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData("save", 40)]
    [InlineData("cancel", 20)]
    [InlineData("delete", 20)]
    [InlineData("new link", 20)]
    public async Task StaffAndBuyerAtTheSameMoment_APlacedOrderIsKept(string action, int rounds)
    {
        List<string> wrong = [];
        var placed = 0;
        for (var round = 0; round < rounds; round++)
        {
            var quote = await _shop.CreateQuoteAsync();
            using var buyer = site.CreateStorefrontClient();
            await _shop.OpenLinkAsync(buyer, quote);
            await _shop.DeliverToAsync(buyer, _shop.CreateWelshAddress());
            await _shop.ChooseShippingAsync(buyer);
            var pay = Task.Run(() => _shop.TryPayAsync(buyer));
            await Task.Delay(round * 320 / rounds);
            var isChanged = await ActAsync(action, quote);
            var answer = await pay;

            if (answer.Status != HttpStatusCode.OK || !answer.Json.GetProperty("success").GetBoolean())
            {
                ((int)answer.Status).ShouldBeLessThan(500, answer.Body);
                continue;
            }

            placed++;
            var invoiceId = answer.Json.GetProperty("invoiceId").GetGuid();
            var invoice = await _shop.QueryAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId));
            var draft = await _shop.UseAsync<IDraftOrderService, DraftOrder?>(drafts => drafts.GetByIdAsync(quote.Id));
            if (invoice.IsCancelled || draft?.ConvertedInvoiceId != invoiceId || (isChanged && action != "new link"))
            {
                wrong.Add($"{round}: staff changed it {isChanged}, order cancelled {invoice.IsCancelled} ({invoice.CancellationReason}), draft {draft?.Status} {draft?.ConvertedInvoiceId}");
            }
        }

        wrong.ShouldBeEmpty();
        placed.ShouldBeGreaterThan(0, "the buyer is never first, so this proves nothing");
    }

    private Task<bool> ActAsync(string action, QuoteShop.Quote quote) => _shop.UseAsync<IDraftOrderService, bool>(async drafts =>
    {
        switch (action)
        {
            case "save":
                quote.Draft.LineItems[0].UnitPrice += 11m;
                return (await drafts.UpdateAsync(quote.Id, quote.Draft)).Success;
            case "cancel":
                return (await drafts.CancelAsync(quote.Id)).Success;
            case "delete":
                return (await drafts.DeleteAsync(quote.Id)).Success;
            default:
                return (await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
                {
                    DraftOrderId = quote.Id, BaseOriginUrl = "https://localhost"
                })).Success;
        }
    });
}
