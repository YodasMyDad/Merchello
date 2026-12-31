using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shipping.Extensions;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Http;

/// <summary>
/// Several browsers have one quote open while staff change it, and any of them pays at any moment.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteManyBrowsersHttpTests(MerchelloHttpFixture site, ITestOutputHelper output) : IAsyncLifetime
{
    private const string Checkout = "/api/merchello/checkout";
    private const string PurchaseOrder = Constants.PaymentProviders.Aliases.PurchaseOrder;
    private const string TotalChanged = "checkout.totalChangedPayAgain";
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public async Task DisposeAsync()
    {
        await _shop.SetPurchaseOrderFeeAsync(0m);
        await _shop.CloseAsync();
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 15)];

    /// <summary>
    /// First and second share a basket (recovery link), third opened the payment link itself. Staff edit prices, lines,
    /// addresses and expiry in between, and anybody may press Pay at any moment.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task ThreeBrowsers_StaffEdits_PayAtAnyMoment(int seed)
    {
        var random = new Random(seed * 104729);
        await _shop.SetPurchaseOrderFeeAsync(random.Next(2) == 0 ? 3m : 0m);
        var typed = random.Next(2) == 0;
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.LineItems.ForEach(line =>
            (line.TaxRate, line.IsManualTaxRateOverride) = (typed ? 7.5m : null, typed)));
        using var c1 = site.CreateStorefrontClient();
        using var c2 = site.CreateStorefrontClient();
        using var c3 = site.CreateStorefrontClient();
        var shared = await _shop.OpenLinkAsync(c1, quote);
        (await _shop.RecoverAsync(c2, await _shop.AbandonAsync(shared))).ShouldBe(shared);
        await _shop.OpenLinkAsync(c3, quote);
        var clients = new[] { c1, c2, c3 };
        var pages = new Page?[3];
        var log = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            pages[i] = await LookAsync(clients[i]);
        }

        Invoice? paidInvoice = null;
        for (var i = 0; i < 16 && paidInvoice == null; i++)
        {
            var who = random.Next(3);
            var client = clients[who];
            var step = random.Next(15);
            log.Add($"{who}:{step}");
            switch (step)
            {
                case 0: await DeliverAsync(client, _shop.CreateWelshAddress(), random); break;
                case 1: await DeliverAsync(client, _shop.CreateNorthernIrishAddress(), random); break;
                case 2: await DeliverAsync(client, _shop.CreateAddress($"{random.Next(1, 99)} New Road", "M1 1AE"), random); break;
                case 3 or 4: await ChooseAsync(client, random); break;
                case 5: await _shop.SendAsync(client, HttpMethod.Post, $"{Checkout}/payment-method", new { providerAlias = "manual", methodAlias = random.Next(2) == 0 ? PurchaseOrder : "manual" }); break;
                case 6: await _shop.OpenLinkAsync(client, quote); break;
                case 7: await _shop.LoadPageAsync(client); break;
                case 8: await _shop.SendAsync(client, HttpMethod.Post, $"{Checkout}/gift-cards/apply", new { code = await _shop.CreateGiftCardAsync(20m) }); break;
                case 9: await _shop.SendAsync(client, HttpMethod.Post, $"{Checkout}/discount/apply", new { code = _shop.DiscountCode }); break;
                case 10: await StaffAsync(quote, random, log); continue; // The pages do not know
                case 11: await _shop.ChangeTaxRateAsync("WLS", random.Next(1, 25)); continue;
                case 12: await _shop.SendAsync(client, HttpMethod.Post, $"{Checkout}/capture-address", new { email = "typed@example.com" }); continue;
                default:
                    paidInvoice = await PressPayAsync(who);
                    continue;
            }

            pages[who] = await LookAsync(client);
        }

        paidInvoice ??= await PressPayAsync(random.Next(3), mustSucceed: true);
        var what = string.Join(" ", log);
        output.WriteLine(what);
        paidInvoice.ShouldNotBeNull(what);
        var draft = await _shop.UseAsync<IDraftOrderService, QuoteShop.Amounts>(async drafts => QuoteShop.Amounts.Of((await drafts.GetByIdAsync(quote.Id))!));
        (paidInvoice.Total - paidInvoice.Tax - (paidInvoice.PaymentFee ?? 0m)).ShouldBe(draft.Total - draft.Tax, what);
        foreach (var client in clients)
        {
            (await _shop.TryPayAsync(client)).Status.ShouldNotBe(HttpStatusCode.OK, what);
        }

        (await _shop.QueryAsync(db => db.Invoices.AsNoTracking().Where(x => !x.IsDeleted && !x.IsCancelled).ToListAsync()))
            .Count(x => x.ExtendedData.Values.Any(v => v?.ToString()?.Contains(quote.Id.ToString(), StringComparison.OrdinalIgnoreCase) == true) || x.Id == paidInvoice.Id)
            .ShouldBe(1, what);

        async Task<Invoice?> PressPayAsync(int who, bool mustSucceed = false)
        {
            var client = clients[who];
            for (var press = 1; press <= 5; press++)
            {
                var before = pages[who]!;
                var paid = await _shop.TryPayAsync(client);
                log.Add($"pay{who}={paid.Status}");
                if (paid.Status == HttpStatusCode.OK && paid.Json.GetProperty("success").GetBoolean())
                {
                    var invoice = await _shop.GetInvoiceAsync(paid.Json);
                    Page.Of(invoice).ShouldBe(before, string.Join(" ", log));
                    return invoice;
                }

                ((int)paid.Status).ShouldBeInRange(400, 499, paid.Body);
                var message = paid.Json.TryGetProperty("errorMessage", out var error) ? error.GetString()! : paid.Body;
                log.Add($"[{message[..Math.Min(60, message.Length)]}]");
                if (paid.Body.Contains(TotalChanged))
                {
                    pages[who] = await LookAsync(client);
                    pages[who]!.Total.ShouldNotBe(before.Total, "a refusal for nothing: " + string.Join(" ", log));
                    message.ShouldContain(pages[who]!.Total.ToString("N2"));
                }
                else if (message.Contains("shipping method") || message.Contains("shipping", StringComparison.OrdinalIgnoreCase))
                {
                    await ChooseAsync(client, random);
                    pages[who] = await LookAsync(client);
                }
                else if (message.Contains("No active checkout session") || message.Contains("reload your payment link") || message.Contains("no longer", StringComparison.Ordinal) || message.Contains("expired", StringComparison.Ordinal))
                {
                    if (message.Contains("expired", StringComparison.Ordinal))
                    {
                        await ExpireAsync(quote.Id, null);
                    }

                    await _shop.OpenLinkAsync(client, quote);
                    pages[who] = await LookAsync(client);
                }
                else
                {
                    throw new ShouldAssertException($"Refused with '{message}': {string.Join(" ", log)}");
                }

                if (!mustSucceed && random.Next(2) == 0)
                {
                    return null;
                }
            }

            throw new ShouldAssertException("refused in a circle: " + string.Join(" ", log));
        }
    }

    /// <summary>Two requests of one press, sent at the same moment, while the total has changed.</summary>
    [Fact]
    public async Task DoubleClickWhileTheTotalChanged_PaysNothing()
    {
        for (var round = 0; round < 4; round++)
        {
            using var browser = site.CreateStorefrontClient();
            var quote = await _shop.CreateQuoteAsync();
            await _shop.OpenLinkAsync(browser, quote);
            await _shop.DeliverToAsync(browser, _shop.CreateWelshAddress());
            await _shop.ChooseShippingAsync(browser);
            await _shop.ChoosePaymentMethodAsync(browser, PurchaseOrder);
            var before = await LookAsync(browser);
            await _shop.ChangeTaxRateAsync("WLS", 13m + round % 2);
            // Another browser makes the server work the basket out again
            using var other = site.CreateStorefrontClient();
            (await _shop.RecoverAsync(other, await _shop.AbandonAsync(await BasketIdAsync(quote.Id)))).ShouldNotBe(Guid.Empty);
            await _shop.DeliverToAsync(other, _shop.CreateNorthernIrishAddress());

            var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => _shop.TryPayAsync(browser, before.Total))));
            output.WriteLine($"{round}: {before.Total} " + string.Join(" | ", answers.Select(x => $"{x.Status} {x.Body[..Math.Min(140, x.Body.Length)]}")));
            foreach (var answer in answers.Where(x => x.Status == HttpStatusCode.OK))
            {
                (await _shop.GetInvoiceAsync(answer.Json)).Total.ShouldBe(before.Total, "paid without seeing the total");
            }
        }
    }

    /// <summary>
    /// The second request of one press is on its way before the first is refused, and is handled after it. A page of the
    /// shop's own does not send its total. Merchello's page does, and then another tab is refused as well.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    public async Task SecondRequestOfOnePress_IsRefusedToo_AndTheNextPressPays(bool sendsTotal, int fee)
    {
        await _shop.SetPurchaseOrderFeeAsync(fee);
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(browser);
        var old = await GetQuoteTotalAsync();
        await _shop.ChangeTaxRateAsync("WLS", 13m);
        var body = JsonSerializer.SerializeToNode(QuoteShop.PurchaseOrder)!;
        body["quoteTotalShown"] = sendsTotal ? old : null;
        var isFirstRefused = new TaskCompletionSource();
        using var slow = new HttpRequestMessage(HttpMethod.Post, $"{Checkout}/process-direct-payment")
        {
            Content = new SlowContent(JsonSerializer.SerializeToUtf8Bytes(body), isFirstRefused.Task)
        };
        var second = Task.Run(() => browser.SendAsync(slow));
        await Task.Delay(500);

        var first = await _shop.TryPayAsync(browser, sendsTotal ? old : null);
        isFirstRefused.SetResult();
        using var answer = await second.WaitAsync(TimeSpan.FromSeconds(60));

        first.Body.ShouldContain(TotalChanged);
        (await answer.Content.ReadAsStringAsync()).ShouldContain(TotalChanged);
        if (sendsTotal)
        {
            (await _shop.TryPayAsync(browser, old)).Body.ShouldContain(TotalChanged, customMessage: "a tab that still shows the old total");
        }

        var total = await GetQuoteTotalAsync();
        total.ShouldNotBe(old);
        first.Json.GetProperty("errorMessage").GetString()!.ShouldContain(total.ToString("N2", CultureInfo.InvariantCulture));
        var paid = await _shop.TryPayAsync(browser, sendsTotal ? total : null);
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        (await _shop.GetInvoiceAsync(paid.Json)).Total.ShouldBe(total);

        async Task<decimal> GetQuoteTotalAsync() =>
            (await _shop.GetStateAsync(browser)).GetProperty("basket").GetProperty("quoteTotal").GetDecimal();
    }

    /// <summary>
    /// A shop's own page does not send its total. The second click of a double click can follow just after the refusal, and
    /// nobody has read the new total by then.
    /// </summary>
    [Fact]
    public async Task SecondClickJustAfterTheRefusal_PaysNothing_AndALaterPressPays()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(browser);
        await _shop.GetStateAsync(browser);
        await _shop.ChangeTaxRateAsync("WLS", 13m);

        var first = await _shop.TryPayAsync(browser);
        var second = await _shop.TryPayAsync(browser);

        first.Body.ShouldContain(TotalChanged);
        second.Body.ShouldContain(TotalChanged);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var paid = await _shop.TryPayAsync(browser);
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        first.Json.GetProperty("errorMessage").GetString()!.ShouldContain(
            (await _shop.GetInvoiceAsync(paid.Json)).Total.ToString("N2", CultureInfo.InvariantCulture));
    }

    /// <summary>Two people press Pay at once, on one basket or on two, and staff may save the draft at that moment.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PayAtOnce_OneInvoice_AsShown(bool sameBasket, bool staff)
    {
        List<string> lost = [];
        for (var round = 0; round < 6; round++)
        {
            var quote = await _shop.CreateQuoteAsync();
            using var first = site.CreateStorefrontClient();
            using var second = site.CreateStorefrontClient();
            var basketId = await _shop.OpenLinkAsync(first, quote);
            if (sameBasket)
            {
                await _shop.RecoverAsync(second, await _shop.AbandonAsync(basketId));
            }
            else
            {
                await _shop.OpenLinkAsync(second, quote);
            }

            await _shop.DeliverToAsync(first, _shop.CreateWelshAddress());
            await _shop.DeliverToAsync(second, _shop.CreateNorthernIrishAddress());
            foreach (var client in new[] { first, second })
            {
                await _shop.ChooseShippingAsync(client);
                await _shop.ChoosePaymentMethodAsync(client, PurchaseOrder);
            }

            var pages = new[] { await LookAsync(first), await LookAsync(second) };
            var tasks = new List<Task<QuoteShop.Answer?>>
            {
                Task.Run(async () => (QuoteShop.Answer?)await _shop.TryPayAsync(first)),
                Task.Run(async () => (QuoteShop.Answer?)await _shop.TryPayAsync(second))
            };
            if (staff)
            {
                tasks.Add(Task.Run<QuoteShop.Answer?>(async () =>
                {
                    await Task.Delay(round * 30);
                    quote.Draft.LineItems[0].UnitPrice += 11m;
                    await _shop.UseAsync<IDraftOrderService, bool>(async drafts => (await drafts.UpdateAsync(quote.Id, quote.Draft)).Success);
                    return null;
                }));
            }

            var answers = await Task.WhenAll(tasks);
            var paid = 0;
            for (var i = 0; i < 2; i++)
            {
                output.WriteLine($"{round}.{i}: {answers[i]!.Status} {answers[i]!.Body[..Math.Min(160, answers[i]!.Body.Length)]}");
                if (answers[i]!.Status == HttpStatusCode.OK && answers[i]!.Json.GetProperty("success").GetBoolean())
                {
                    paid++;
                    Page.Of(await _shop.GetInvoiceAsync(answers[i]!.Json)).ShouldBe(pages[i]);
                }
                else if (answers[i]!.Status != HttpStatusCode.OK || !answers[i]!.Body.Contains("notCharged"))
                {
                    ((int)answers[i]!.Status).ShouldBeInRange(400, 499, answers[i]!.Body);
                }
            }

            paid.ShouldBeLessThanOrEqualTo(1);
            var after = await _shop.UseAsync<IDraftOrderService, Core.DraftOrders.Models.DraftOrder>(async drafts => (await drafts.GetByIdAsync(quote.Id))!);
            if (paid == 1)
            {
                var invoice = await _shop.QueryAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == after.ConvertedInvoiceId));
                if (invoice.Total - invoice.Tax != after.Total - after.Tax)
                {
                    lost.Add($"{round}: order {invoice.Total - invoice.Tax}, draft {after.Total - after.Tax}");
                }
            }
            else if (!staff)
            {
                paid.ShouldBe(1, "somebody can pay");
            }
        }

        lost.ShouldBeEmpty("a staff save was accepted for an order at the old price");
    }

    /// <summary>Staff corrected the region and the page was not opened again: it cannot be paid as it is.</summary>
    [Fact]
    public async Task StaffCorrectTheRegion_PageNotOpenedAgain_IsRefused()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(browser);
        await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = _shop.CreateNorthernIrishAddress());
        await _shop.DeliverToAsync(browser, _shop.CreateNorthernIrishAddress());
        await _shop.ChooseShippingAsync(browser);
        var paid = await _shop.TryPayAsync(browser);
        paid.Status.ShouldBe(HttpStatusCode.BadRequest, paid.Body);
        paid.Body.ShouldContain("reload your payment link");

        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChooseShippingAsync(browser);
        var shown = await LookAsync(browser);
        paid = await _shop.TryPayAsync(browser);
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        Page.Of(await _shop.GetInvoiceAsync(paid.Json)).ShouldBe(shown);
    }

    /// <summary>Somebody else who opens the payment link sees what staff filled in, not what the buyer typed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardedLink_ShowsOnlyWhatStaffFilledIn(bool hasUnpaidOrder)
    {
        var quote = await _shop.CreateQuoteAsync();
        using var first = site.CreateStorefrontClient();
        var basketId = await _shop.OpenLinkAsync(first, quote);
        await _shop.DeliverToAsync(first, _shop.CreateAddress("13 Secret Lane", "M1 1AE"));
        await _shop.ChooseShippingAsync(first);
        if (hasUnpaidOrder)
        {
            await _shop.PlaceUnpaidOrderAsync(first, basketId);
        }

        using var stranger = site.CreateStorefrontClient();
        (await _shop.OpenLinkAsync(stranger, quote)).ShouldNotBe(basketId);
        var state = (await _shop.GetStateAsync(stranger)).GetRawText();
        state.ShouldNotContain("Secret");
        state.ShouldContain("1 High Street");
        (await _shop.SendAsync(stranger, HttpMethod.Get, $"{Checkout}/draft/{quote.Token}")).Body.ShouldNotContain("Secret");
    }

    /// <summary>
    /// The buyer's session ended, and the basket now holds the address of another browser. Nobody knows what the page of
    /// this one shows, so it is told the total first.
    /// </summary>
    [Fact]
    public async Task SessionEnded_IsToldTheTotalFirst()
    {
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => (draft.LineItems, draft.DiscountAmount) = ([draft.LineItems[1]], 1m));
        var basketId = await _shop.OpenLinkAsync(first, quote);
        await _shop.RecoverAsync(second, await _shop.AbandonAsync(basketId));
        await SendAddressAsync(first, _shop.CreateWelshAddress());
        var shown = (await _shop.GetStateAsync(first)).GetProperty("basket").GetProperty("displayTotal").GetDecimal();
        await SendAddressAsync(second, _shop.CreateNorthernIrishAddress());
        using var firstLater = site.CreateStorefrontClient();
        firstLater.DefaultRequestHeaders.Add("Cookie", $"{Constants.Cookies.BasketId}={basketId}");

        var refused = await _shop.TryPayAsync(firstLater);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.Body.ShouldContain(TotalChanged);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
        // The page saves its address again before the next press
        await SendAddressAsync(firstLater, _shop.CreateWelshAddress());
        var invoice = await _shop.GetInvoiceAsync((await _shop.TryPayAsync(firstLater)).Json);
        (invoice.Total, invoice.ShippingAddress.PostalCode).ShouldBe((shown, "CF10 1AA"));
    }

    private Task SendAddressAsync(HttpClient browser, AddressDto address) => _shop.PostOkAsync(browser, $"{Checkout}/addresses", new
    {
        email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true
    });

    private Task<Guid> BasketIdAsync(Guid draftId) => _shop.QueryAsync(async db =>
        (await db.Baskets.AsNoTracking().Where(x => x.ProtectedExtendedDataJson!.Contains(draftId.ToString())).OrderByDescending(x => x.DateUpdated).FirstAsync()).Id);

    private async Task DeliverAsync(HttpClient client, AddressDto address, Random random)
    {
        var billing = random.Next(2) == 0 ? _shop.CreateAddress("7 Office Park", "EC1A 1BB") : null;
        await _shop.DeliverToAsync(client, address, billing);
    }

    private async Task ChooseAsync(HttpClient client, Random random)
    {
        var state = await _shop.GetStateAsync(client);
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[random.Next(group.GetProperty("shippingOptions").GetArrayLength())].GetProperty("selectionKey").GetString()!);
        selections.ShouldNotBeEmpty();
        var answer = await _shop.SendAsync(client, HttpMethod.Post, $"{Checkout}/shipping", new { selections });
        ((int)answer.Status).ShouldBeLessThan(500, answer.Body);
    }

    private async Task StaffAsync(QuoteShop.Quote quote, Random random, List<string> log)
    {
        var kind = random.Next(5);
        log.Add($"staff{kind}");
        switch (kind)
        {
            case 0: await _shop.ChangeQuoteAsync(quote, draft => draft.LineItems[0].UnitPrice += random.Next(1, 50)); break;
            case 1: await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = random.Next(2) == 0 ? _shop.CreateNorthernIrishAddress() : _shop.CreateAddress($"{random.Next(9)} Low Street", "SW1A 2BB")); break;
            case 2: await _shop.ChangeQuoteAsync(quote, draft => draft.LineItems[1].Quantity = random.Next(1, 6)); break;
            case 3: await _shop.ChangeQuoteAsync(quote, draft => draft.ShippingAmount = random.Next(500, 3000) / 100m); break;
            default: await ExpireAsync(quote.Id, DateTime.UtcNow.AddMinutes(-1)); await ExpireAsync(quote.Id, null); break;
        }
    }

    private Task<int> ExpireAsync(Guid draftId, DateTime? expires) => _shop.QueryAsync(db => db.DraftOrders.Where(x => x.Id == draftId)
        .ExecuteUpdateAsync(x => x.SetProperty(d => d.PaymentLinkExpiresAtUtc, expires ?? DateTime.UtcNow.AddDays(7))));

    /// <summary>A request whose first byte arrives at once, and the rest later.</summary>
    private sealed class SlowContent : HttpContent
    {
        private readonly byte[] _body;
        private readonly Task _until;

        public SlowContent(byte[] body, Task until)
        {
            (_body, _until) = (body, until);
            Headers.ContentType = new("application/json");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_body.AsMemory(0, 1));
            await stream.FlushAsync();
            await _until;
            await stream.WriteAsync(_body.AsMemory(1));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }

    private async Task<Page> LookAsync(HttpClient client) => Page.Of(await _shop.GetStateAsync(client));

    private sealed record Page(decimal Total, decimal Tax, decimal Shipping, string? Region, string? Postcode, string? BillingPostcode, string? Option)
    {
        public static Page Of(JsonElement state)
        {
            var basket = state.GetProperty("basket");
            var groups = state.GetProperty("shippingGroups");
            return new Page(
                basket.GetProperty("displayTotal").GetDecimal(),
                basket.GetProperty("displayTax").GetDecimal(),
                basket.GetProperty("displayShipping").GetDecimal(),
                state.GetProperty("shippingAddress").GetProperty("regionCode").GetString(),
                state.GetProperty("shippingAddress").GetProperty("postalCode").GetString(),
                state.GetProperty("billingAddress").GetProperty("postalCode").GetString(),
                groups.GetArrayLength() == 0 ? null : groups[0].GetProperty("selectedShippingOptionId").GetString());
        }

        public static Page Of(Invoice invoice) => new(
            invoice.Total,
            invoice.Tax,
            invoice.Orders!.Sum(x => x.ShippingCost),
            invoice.ShippingAddress.CountyState?.RegionCode,
            invoice.ShippingAddress.PostalCode,
            invoice.BillingAddress.PostalCode,
            SelectionKeyExtensions.ForShippingOption(invoice.Orders!.First().ShippingOptionId));
    }
}
