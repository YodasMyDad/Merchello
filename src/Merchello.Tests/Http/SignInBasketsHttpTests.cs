using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A guest with a basket signs in as a customer who has one too, while one of the two is being paid. The basket whose
/// payment settles is deleted, so its items may not be in the other one by then, and nothing else may be in it.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class SignInBasketsHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string BasketUrl = "/api/merchello/checkout/basket";
    private const string Provider = "stripe";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _otherDevice = site.CreateStorefrontClient();
    private readonly HttpClient _shopper = site.CreateStorefrontClient();
    private QuoteShop.Member _member = null!;
    private Guid _membersProductId;
    private Guid _guestsProductId;
    private Guid _addedLaterProductId;

    public async Task InitializeAsync()
    {
        _member = await _shop.CreateMemberAsync();
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
            _membersProductId = CreateProduct();
            _guestsProductId = CreateProduct();
            _addedLaterProductId = CreateProduct();

            Guid CreateProduct()
            {
                Product product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m);
                data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
                data.CreateProductWarehouse(product, warehouse);
                return product.Id;
            }
        });
        await _shop.SignInAsync(_otherDevice, _member);
        await AddAsync(_otherDevice, _membersProductId);
        await AddAsync(_shopper, _guestsProductId);
    }

    public Task DisposeAsync()
    {
        _otherDevice.Dispose();
        _shopper.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The money is on its way
    public async Task MembersBasketIsPaid_GuestItemsStay(bool isInFlight)
    {
        var invoiceId = await StartPayingAsync(_otherDevice, isInFlight);

        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);
        await SettleAsync(invoiceId);

        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId], "the paid items are gone and the others are not");
        (await GetProductsAsync(_otherDevice)).ShouldBe([_guestsProductId]);
    }

    [Fact]
    public async Task PaymentOfMembersBasketIsCancelled_ItsItemsComeBack()
    {
        var invoiceId = await StartPayingAsync(_otherDevice, isInFlight: false);
        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);

        await CancelAsync(invoiceId);

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId, _guestsProductId], ignoreOrder: true);
    }

    [Fact]
    public async Task MembersBasketComesBack_WhenTheOtherOneIsOrderedFirst()
    {
        await StartPayingAsync(_otherDevice, isInFlight: false);
        await _shop.SignInAsync(_shopper, _member);

        await SettleAsync(await StartPayingAsync(_shopper, isInFlight: false));

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);
    }

    /// <summary>The guest approves the payment in a bank app and signs in meanwhile.</summary>
    [Fact]
    public async Task GuestBasketIsPaid_MembersItemsStay()
    {
        var invoiceId = await StartPayingAsync(_shopper, isInFlight: true);

        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);
        await SettleAsync(invoiceId);

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);
    }

    /// <summary>The cart in use is never swapped for the one whose payment ends elsewhere, also not behind an open payment page.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentOfGuestBasketFails_TheCartInUseStays(bool isPaymentPageOpen)
    {
        var guestsInvoiceId = await StartPayingAsync(_shopper, isInFlight: true);
        await _shop.SignInAsync(_shopper, _member);
        await AddAsync(_shopper, _addedLaterProductId);
        var basketInUse = await GetBasketIdAsync(_shopper);
        var membersInvoiceId = isPaymentPageOpen ? await StartPayingAsync(_shopper, isInFlight: false) : Guid.Empty;

        await ChangeInvoiceAsync(guestsInvoiceId, InFlightPayment.Clear);

        (await GetBasketIdAsync(_shopper)).ShouldBe(basketInUse);
        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId, _addedLaterProductId], ignoreOrder: true);
        (await GetBasketIdAsync(_otherDevice)).ShouldBe(basketInUse);
        if (isPaymentPageOpen)
        {
            await SettleAsync(membersInvoiceId);
            (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId], "what was not paid comes back");
            return;
        }

        await CancelAsync(guestsInvoiceId);
        (await GetBasketIdAsync(_shopper)).ShouldBe(basketInUse);
        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId, _addedLaterProductId, _guestsProductId], ignoreOrder: true);
    }

    /// <summary>On a shared computer the guest can be somebody else.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AddressOfTheGuest_IsOnlyTakenOverWithTheEmailOfTheMember(bool isInFlight, bool isOwnEmail)
    {
        var address = _shop.CreateAddress("7 Private Lane");
        address.Email = isOwnEmail ? _member.Email : address.Email;
        await _shop.DeliverToAsync(_shopper, address);
        await StartPayingAsync(_shopper, isInFlight);

        await _shop.SignInAsync(_shopper, _member);
        if (isInFlight)
        {
            await SettleAsync(await StartPayingAsync(_shopper, isInFlight: false)); // Then the guest's items come back
        }

        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);
        var basket = await _shop.GetBasketAsync(await GetBasketIdAsync(_shopper));
        var shown = (await _shop.GetStateAsync(_shopper)).GetRawText();
        shown.Contains("7 Private Lane").ShouldBe(isOwnEmail);
        basket.ShippingAddress.AddressOne.ShouldBe(isOwnEmail ? "7 Private Lane" : string.Empty);
        basket.ShippingAddress.CountryCode.ShouldBe("GB");
        if (!isOwnEmail)
        {
            shown.ShouldNotContain(address.Email!);
            basket.BillingAddress.Email.ShouldBeNullOrEmpty();
        }
    }

    /// <summary>The card was declined, and the shopper signs in to pay with a card they saved.</summary>
    [Fact]
    public async Task GuestSignsInAfterADeclinedPayment_GoesOnWithTheSameItems()
    {
        var invoiceId = await StartPayingAsync(_shopper, isInFlight: false);

        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);
        await SettleAsync(invoiceId);

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);
    }

    [Fact]
    public async Task BothAreBeingPaid_ShopperKeepsTheOneOfThisBrowser()
    {
        var membersInvoiceId = await StartPayingAsync(_otherDevice, isInFlight: true);
        var guestsInvoiceId = await StartPayingAsync(_shopper, isInFlight: true);

        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);
        await SettleAsync(guestsInvoiceId);
        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);
        await SettleAsync(membersInvoiceId);

        (await GetProductsAsync(_shopper)).ShouldBeEmpty();
    }

    /// <summary>An empty basket is no reason to take the shopper away from what they pay.</summary>
    [Fact]
    public async Task MembersBasketIsEmpty_ShopperKeepsTheOneBeingPaid()
    {
        var line = (await _otherDevice.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems")[0].GetProperty("id").GetGuid();
        using var removed = await _otherDevice.DeleteAsync($"/api/merchello/storefront/basket/{line}");
        removed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var invoiceId = await StartPayingAsync(_shopper, isInFlight: true);

        await _shop.SignInAsync(_shopper, _member);
        (await GetProductsAsync(_shopper)).ShouldBe([_guestsProductId]);
        await SettleAsync(invoiceId);

        (await GetProductsAsync(_shopper)).ShouldBeEmpty();
    }

    [Fact]
    public async Task NoneIsBeingPaid_TheBasketsBecomeOne()
    {
        await _shop.SignInAsync(_shopper, _member);

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId, _guestsProductId], ignoreOrder: true);
    }

    /// <summary>The shopper starts another basket after paying, and the page that the gateway sent them to loads again.</summary>
    [Fact]
    public async Task ReturnFromTheGateway_ClearsOnlyTheBasketThatWasPaid()
    {
        var invoiceId = await StartPayingAsync(_shopper, isInFlight: false);
        await SettleAsync(invoiceId);

        (await ReturnAndSeeIfBasketCookieIsClearedAsync()).ShouldBeTrue();
        await AddAsync(_shopper, _membersProductId);
        (await ReturnAndSeeIfBasketCookieIsClearedAsync()).ShouldBeFalse();

        (await GetProductsAsync(_shopper)).ShouldBe([_membersProductId]);

        async Task<bool> ReturnAndSeeIfBasketCookieIsClearedAsync()
        {
            using var returned = await _shopper.GetAsync($"/api/merchello/checkout/return?invoiceId={invoiceId}&provider={Provider}");
            var body = await returned.Content.ReadAsStringAsync();
            JsonDocument.Parse(body).RootElement.GetProperty("success").GetBoolean().ShouldBeTrue(body);
            return returned.Headers.TryGetValues("Set-Cookie", out var cookies) &&
                   cookies.Any(c => c.StartsWith($"{Core.Constants.Cookies.BasketId}=;", StringComparison.Ordinal));
        }
    }

    private Task AddAsync(HttpClient browser, Guid productId) =>
        _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId, quantity = 1 });

    private static async Task<Guid> GetBasketIdAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("id").GetGuid();

    private static async Task<List<Guid>> GetProductsAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
        .Select(line => line.GetProperty("productId").GetGuid())
        .ToList();

    /// <summary>Places the order of the basket in this browser. Nothing is paid yet.</summary>
    private async Task<Guid> StartPayingAsync(HttpClient browser, bool isInFlight)
    {
        var basketId = await GetBasketIdAsync(browser);
        Invoice invoice = null!;
        await site.SeedAsync(data =>
        {
            invoice = data.CreateInvoiceWithOrders(1, 1, 10m);
            invoice.BasketId = basketId;
        });
        if (isInFlight)
        {
            await ChangeInvoiceAsync(invoice.Id, i => InFlightPayment.Mark(i, Provider, $"pi_{Guid.NewGuid():N}", DateTime.UtcNow));
        }

        return invoice.Id;
    }

    private Task<int> ChangeInvoiceAsync(Guid invoiceId, Action<Invoice> change) => _shop.QueryAsync(async db =>
    {
        change(await db.Invoices.SingleAsync(i => i.Id == invoiceId));
        return await db.SaveChangesAsync();
    });

    private async Task CancelAsync(Guid invoiceId) =>
        (await _shop.UseAsync<IInvoiceService, bool>(async invoices =>
            (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoiceId, Reason = "Not paid" })).Success)).ShouldBeTrue();

    /// <summary>What the webhook does when the money arrives.</summary>
    private async Task SettleAsync(Guid invoiceId)
    {
        (await _shop.UseAsync<IPaymentService, bool>(async payments =>
            (await payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoiceId, ProviderAlias = Provider, TransactionId = $"pi_{Guid.NewGuid():N}", Amount = 12m
            })).Success)).ShouldBeTrue();
        await _shop.UseAsync<IInvoiceService, bool>(async invoices =>
        {
            await invoices.PublishDeferredInvoiceNotificationsAsync(invoiceId);
            return true;
        });
    }
}
