using System.Text.Json;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// What one request of an agent may contain. By default every agent may send requests, and each line reads the database.
/// </summary>
[Collection("Integration Tests")]
public class UcpRequestSizeTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Theory]
    [InlineData(50, true)]
    [InlineData(51, false)]
    [InlineData(101, false)]
    public async Task ANewCheckout_TakesFiftyLines(int lines, bool isAccepted)
    {
        var response = await Adapter.CreateSessionAsync(new UcpCreateSessionRequestDto { LineItems = UnknownProducts(lines) }, Agent);

        await ShouldBeAsync(response, isAccepted);
    }

    [Theory]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public async Task ANewCart_TakesFiftyLines(int lines, bool isAccepted)
    {
        var response = await Adapter.CreateCartAsync(new UcpCreateCartRequestDto { LineItems = UnknownProducts(lines) }, Agent);

        await ShouldBeAsync(response, isAccepted);
    }

    [Fact]
    public async Task ChangingACheckoutOrCart_WithMoreLines_ChangesNothing()
    {
        var product = await SeedProductAsync();
        var checkoutId = IdOf(await Adapter.CreateSessionAsync(new UcpCreateSessionRequestDto { LineItems = [Line(product, 2)] }, Agent));
        var cartId = IdOf(await Adapter.CreateCartAsync(new UcpCreateCartRequestDto { LineItems = [Line(product, 2)] }, Agent));

        ShouldBeTooLarge(await Adapter.UpdateSessionAsync(checkoutId, new UcpUpdateSessionRequestDto { LineItems = UnknownProducts(51) }, Agent));
        ShouldBeTooLarge(await Adapter.UpdateCartAsync(cartId, new UcpUpdateCartRequestDto { LineItems = UnknownProducts(51) }, Agent));

        Quantity(Json(await Adapter.GetSessionAsync(checkoutId, Agent))).ShouldBe(2);
        Quantity(Json(await Adapter.GetCartAsync(cartId, Agent))).ShouldBe(2);
    }

    /// <summary>These are stored as they were sent, and every answer repeats them.</summary>
    [Theory]
    [InlineData("attribution")]
    [InlineData("signals")]
    [InlineData("context")]
    [InlineData("buyer")]
    public async Task FreeData_IsLimited(string part)
    {
        ShouldBeTooLarge(await Adapter.CreateSessionAsync(WithFreeData(part, 9_000), Agent));
        (await CountSessionsAsync()).ShouldBe(0);

        Json(await Adapter.CreateSessionAsync(WithFreeData(part, 2_000), Agent));
        (await CountSessionsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task FreeData_IsLimitedInEveryRequest()
    {
        var product = await SeedProductAsync();
        var attribution = JsonSerializer.SerializeToElement(new { campaign = new string('x', 9_000) });
        var checkoutId = IdOf(await Adapter.CreateSessionAsync(new UcpCreateSessionRequestDto { LineItems = [Line(product)] }, Agent));
        var cartId = IdOf(await Adapter.CreateCartAsync(new UcpCreateCartRequestDto { LineItems = [Line(product)] }, Agent));

        ShouldBeTooLarge(await Adapter.UpdateSessionAsync(checkoutId, new UcpUpdateSessionRequestDto { Attribution = attribution }, Agent));
        ShouldBeTooLarge(await Adapter.CreateCartAsync(new UcpCreateCartRequestDto { Attribution = attribution }, Agent));
        ShouldBeTooLarge(await Adapter.UpdateCartAsync(cartId, new UcpUpdateCartRequestDto { Attribution = attribution }, Agent));
        ShouldBeTooLarge(await Adapter.CompleteSessionAsync(
            checkoutId,
            new UcpCompleteSessionRequestDto { Payment = Payment("plain"), Signals = new UcpCartSignalsDto { UserAgent = new string('x', 9_000) } },
            Agent));
        Charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReplacingTheLines_KeepsTheOrderOfTheMessagesAndTheProducts()
    {
        var (first, second) = await SeedTwoProductsAsync(isSecondAvailable: true);
        var checkoutId = IdOf(await Adapter.CreateSessionAsync(new UcpCreateSessionRequestDto { LineItems = [Line(first)] }, Agent));

        var session = Json(await Adapter.UpdateSessionAsync(
            checkoutId,
            new UcpUpdateSessionRequestDto { LineItems = [.. UnknownProducts(1), Line(second, 2), Line(second, 1), .. UnknownProducts(1)] },
            Agent));

        var line = session["line_items"]!.AsArray().ShouldHaveSingleItem().ShouldNotBeNull();
        line["item"]!["id"]!.GetValue<string>().ShouldBe(second.Id.ToString());
        line["quantity"]!.GetValue<int>().ShouldBe(3);
        session["messages"]!.AsArray().Select(m => m!["path"]?.GetValue<string>()).Where(p => p?.StartsWith("$.line_items") == true)
            .ShouldBe(["$.line_items[0]", "$.line_items[3]"]);
        Amount(session, "subtotal").ShouldBe(7_500);
    }

    private static List<UcpLineItemRequestDto> UnknownProducts(int count) =>
        [.. Enumerable.Range(0, count).Select(_ => Line(new Product { Id = Guid.NewGuid() }))];

    private static UcpCreateSessionRequestDto WithFreeData(string part, int length)
    {
        var text = new string('x', length);
        return part switch
        {
            "attribution" => new UcpCreateSessionRequestDto { Attribution = JsonSerializer.SerializeToElement(new { campaign = text }) },
            "signals" => new UcpCreateSessionRequestDto { Signals = new UcpCartSignalsDto { UserAgent = text } },
            "context" => new UcpCreateSessionRequestDto { Context = new UcpCartContextDto { Intent = text } },
            _ => new UcpCreateSessionRequestDto { Buyer = new UcpBuyerInfoDto { FirstName = text } }
        };
    }

    private static string IdOf(ProtocolResponse response) => Json(response)["id"]!.GetValue<string>();

    private static int Quantity(System.Text.Json.Nodes.JsonNode session) =>
        session["line_items"]!.AsArray().ShouldHaveSingleItem().ShouldNotBeNull()["quantity"]!.GetValue<int>();

    private async Task ShouldBeAsync(ProtocolResponse response, bool isAccepted)
    {
        if (isAccepted)
        {
            Json(response)["messages"]!.AsArray().Count.ShouldBeGreaterThanOrEqualTo(50);
        }
        else
        {
            ShouldBeTooLarge(response);
        }

        (await CountSessionsAsync()).ShouldBe(isAccepted ? 1 : 0);
    }

    private static void ShouldBeTooLarge(ProtocolResponse response)
    {
        response.Success.ShouldBeFalse();
        response.StatusCode.ShouldBe(400);
        response.Error.ShouldNotBeNull().Code.ShouldBe(ProtocolErrorCodes.RequestTooLarge);
    }

    private async Task<int> CountSessionsAsync()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.ProtocolSessions.CountAsync();
    }
}
