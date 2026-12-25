using System.Net.Http.Json;
using Merchello.Core;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>An agent cannot open, change or pay the basket of a quote.</summary>
[Collection(HttpTestCollection.Name)]
public class AgentAndQuoteHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private static readonly AgentIdentity Agent = new()
    {
        AgentId = "https://agent.example.com/profile",
        ProfileUri = "https://agent.example.com/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = [UcpCapabilityNames.Checkout, UcpExtensionNames.Fulfillment]
    };

    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task AgentWhoKnowsTheIdOfAQuote_CannotUseIt()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var id = basketId.ToString();
        var before = await _shop.GetBasketAsync(basketId);
        var lines = new List<UcpLineItemRequestDto> { new() { Item = new UcpItemInfoDto { Id = _shop.Machine.Id.ToString() }, Quantity = 1 } };
        var pay = new UcpCompleteSessionRequestDto
        {
            IdempotencyKey = Guid.NewGuid().ToString(),
            Payment = new UcpPaymentRequestDto
            {
                Instruments =
                [
                    new UcpPaymentInstrumentDto
                    {
                        Id = "instrument", Type = "manual", Selected = true,
                        HandlerId = $"{Constants.PaymentProviders.Aliases.Manual}:{Constants.PaymentProviders.Aliases.PurchaseOrder}",
                        Credential = new UcpPaymentCredentialDto { Type = "form" }
                    }
                ]
            }
        };

        var calls = new Dictionary<string, Func<ICommerceProtocolAdapter, Task<ProtocolResponse>>>
        {
            ["get"] = x => x.GetSessionAsync(id, Agent),
            ["update"] = x => x.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = lines }, Agent),
            ["complete"] = x => x.CompleteSessionAsync(id, pay, Agent),
            ["cancel"] = x => x.CancelSessionAsync(id, Agent),
            ["get cart"] = x => x.GetCartAsync(id, Agent),
            ["update cart"] = x => x.UpdateCartAsync(id, new UcpUpdateCartRequestDto { LineItems = lines }, Agent),
            ["cancel cart"] = x => x.CancelCartAsync(id, Agent),
            ["create from cart"] = x => x.CreateSessionAsync(new UcpCreateSessionRequestDto { CartId = id }, Agent)
        };
        List<string> wrong = [];
        foreach (var (name, call) in calls)
        {
            var answer = await RunAsync(call);
            // The cart calls answer 400 while carts are off for agents, which is the default
            if (answer.Success || answer.StatusCode != (name.EndsWith(" cart") && name != "create from cart" ? 400 : 404))
            {
                wrong.Add($"{name}: {answer.StatusCode}");
            }
        }

        wrong.ShouldBeEmpty();
        (await _shop.QueryAsync(db => db.ProtocolSessions.CountAsync(x => x.Id == basketId))).ShouldBe(0);
        var after = await _shop.GetBasketAsync(basketId);
        after.ConcurrencyStamp.ShouldBe(before.ConcurrencyStamp);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    [Fact]
    public async Task AgentLinkOfAQuote_OpensNothing_AndTheQuoteIsNoAgentCheckout()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);

        // Only the shop can make such a link; even a valid one opens nothing
        var path = UcpCheckoutLink.CreatePath(
            site.Services.GetRequiredService<IDataProtectionProvider>(), basketId, DateTimeOffset.UtcNow.AddHours(1));
        using var stranger = site.CreateStorefrontClient();
        using var opened = await stranger.GetAsync(path);
        ((int)opened.StatusCode).ShouldBeGreaterThanOrEqualTo(400);
        opened.Headers.TryGetValues("Set-Cookie", out var cookies);
        string.Join(";", cookies ?? []).ShouldNotContain(basketId.ToString());

        using var start = await browser.PostAsJsonAsync("/api/merchello/checkout/payment-session/start", new { });
        (await _shop.QueryAsync(db => db.ProtocolSessions.CountAsync(x => x.Id == basketId))).ShouldBe(0);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    private async Task<ProtocolResponse> RunAsync(Func<ICommerceProtocolAdapter, Task<ProtocolResponse>> run)
    {
        await using var services = site.Services.CreateAsyncScope();
        var manager = services.ServiceProvider.GetRequiredService<ICommerceProtocolManager>();
        await manager.GetAdaptersAsync();
        return await run(manager.GetAdapter(ProtocolAliases.Ucp)!);
    }
}
