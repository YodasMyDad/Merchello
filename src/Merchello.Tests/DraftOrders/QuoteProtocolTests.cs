using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A shopping agent that knows the id of a quote's basket can do nothing with it.
/// </summary>
[Collection("Integration Tests")]
public class QuoteProtocolTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public QuoteProtocolTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData("get")]
    [InlineData("update")]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("get cart")]
    [InlineData("update cart")]
    [InlineData("cancel cart")]
    [InlineData("session from cart")]
    public async Task Agent_CannotReadChangeOrPayAQuote(string action)
    {
        var basket = await _store.OpenLinkAsync(await _store.CreateQuoteAsync(false, false, "GBP", "typed rate"));
        var id = basket.Id.ToString();
        var before = await GetStoredAsync(basket.Id);
        var agents = _fixture.GetService<ICommerceProtocolAdapter>();
        var agent = new AgentIdentity
        {
            AgentId = "other-agent", Protocol = ProtocolAliases.Ucp, ProfileUri = "https://agent.example.com/profile",
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
            Capabilities = [UcpCapabilityNames.Checkout, UcpCapabilityNames.Order, UcpExtensionNames.Fulfillment]
        };
        var line = new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = _store.ProductId.ToString(), Title = "Machine", Price = 1 }, Quantity = 1 };

        var response = action switch
        {
            "get" => await agents.GetSessionAsync(id, agent),
            "update" => await agents.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [line] }, agent),
            "complete" => await agents.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { IdempotencyKey = "k" }, agent),
            "cancel" => await agents.CancelSessionAsync(id, agent),
            "get cart" => await agents.GetCartAsync(id, agent),
            "update cart" => await agents.UpdateCartAsync(id, new UcpUpdateCartRequestDto { LineItems = [line] }, agent),
            "cancel cart" => await agents.CancelCartAsync(id, agent),
            _ => await agents.CreateSessionAsync(new UcpCreateSessionRequestDto { CartId = id, LineItems = [line] }, agent)
        };

        response.Success.ShouldBeFalse($"{response.StatusCode}");
        (await GetStoredAsync(basket.Id)).ShouldBe(before);
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);
    }

    private async Task<string> GetStoredAsync(Guid basketId)
    {
        await using var db = _fixture.CreateDbContext();
        var basket = await db.Baskets.AsNoTracking().SingleAsync(x => x.Id == basketId);
        return $"{basket.ProtectedExtendedDataJson}|{basket.Total}|{basket.Tax}|{basket.Shipping}|{basket.LineItems.Count}";
    }
}
