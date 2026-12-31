using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A customer pays an order that staff made with a payment link, and the gateway sends them back to the shop. Their browser
/// has never seen the checkout.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class PaymentLinkReturnHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Provider = "mollie";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _customer = site.CreateStorefrontClient();
    private Invoice _invoice = null!;

    public Task InitializeAsync() => site.SeedAsync(data => _invoice = data.CreateInvoiceWithOrders(1, 1, 10m));

    public Task DisposeAsync()
    {
        _customer.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomerOfALink_IsThanked_AndLearnsNothingAboutTheOrder(bool isRecorded)
    {
        if (isRecorded)
        {
            await SettleAsync();
        }

        var answer = await ReturnAsync("&source=link");

        answer.GetProperty("success").GetBoolean().ShouldBeTrue();
        answer.GetProperty("isUnknownVisitor").GetBoolean().ShouldBeTrue();
        answer.GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("Thank you");
        foreach (var name in (string[])["invoiceId", "paymentId", "redirectUrl"])
        {
            (answer.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null).ShouldBeFalse(name);
        }

        answer.GetRawText().ShouldNotContain(_invoice.InvoiceNumber);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&source=web")]
    public async Task AnotherReturn_IsStillRefused(string marker)
    {
        await SettleAsync();

        var answer = await ReturnAsync(marker);

        answer.GetProperty("success").GetBoolean().ShouldBeFalse();
        answer.GetProperty("isUnknownVisitor").GetBoolean().ShouldBeTrue("the page then does not speak of a failed payment");
    }

    /// <summary>The checkout remembers a declined card, but the customer then paid with the link that staff sent.</summary>
    [Theory]
    [InlineData("&source=link", true)]
    [InlineData("", false)]
    public async Task ADeclinedCardInTheCheckout_SaysNothingAboutTheLink(string marker, bool isAwaited)
    {
        await PutBasketOfTheOrderInTheBrowserAsync();
        await _shop.QueryAsync(async db =>
        {
            InFlightPayment.RecordFailure(await db.Invoices.SingleAsync(i => i.Id == _invoice.Id), Provider, "tr_declined", DateTime.UtcNow).ShouldBeTrue();
            return await db.SaveChangesAsync();
        });

        var answer = await ReturnAsync(marker);

        answer.GetProperty("success").GetBoolean().ShouldBe(isAwaited, answer.GetRawText());
        answer.GetProperty("isUnknownVisitor").GetBoolean().ShouldBeFalse();
        answer.GetProperty("invoiceId").GetGuid().ShouldBe(_invoice.Id);
    }

    private async Task PutBasketOfTheOrderInTheBrowserAsync()
    {
        var productId = Guid.Empty;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
            var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse);
            productId = product.Id;
        });
        await _shop.PostOkAsync(_customer, "/api/merchello/storefront/basket/add", new { productId, quantity = 1 });
        var basketId = (await _customer.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("id").GetGuid();
        await _shop.QueryAsync(async db =>
        {
            (await db.Invoices.SingleAsync(i => i.Id == _invoice.Id)).BasketId = basketId;
            return await db.SaveChangesAsync();
        });
    }

    private async Task<JsonElement> ReturnAsync(string marker)
    {
        var answer = await _shop.SendAsync(_customer, HttpMethod.Get, $"/api/merchello/checkout/return?invoiceId={_invoice.Id}&provider={Provider}{marker}");
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    /// <summary>What the webhook does when the money arrives.</summary>
    private async Task SettleAsync() =>
        (await _shop.UseAsync<IPaymentService, bool>(async payments =>
            (await payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = _invoice.Id, ProviderAlias = Provider, TransactionId = $"tr_{Guid.NewGuid():N}", Amount = _invoice.Total
            })).Success)).ShouldBeTrue();
}
