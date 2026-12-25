using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Reading a checkout remembers what the agent saw. That must not undo what is chosen at the same moment.
/// </summary>
[Collection("Integration Tests")]
public class UcpReadDuringChangeTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task DeliveryChosenWhileTheCheckoutIsRead_StaysChosen(int readOfTheSession)
    {
        var product = await SeedProductAsync();
        await using var db = Fixture.CreateDbContext();
        var builder = Fixture.CreateDataBuilder();
        builder.CreateShippingOption("Express", await Fixture.DbContext.Warehouses.SingleAsync(), fixedCost: 12m);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        var session = await CreateAsync(product);
        var id = session["id"]!.GetValue<string>();
        var group = session["fulfillment"]!["methods"]![0]!["groups"]![0]!;
        var chosen = group["selected_option_id"]!.GetValue<string>();
        var other = group["options"]!.AsArray().Select(o => o!["id"]!.GetValue<string>()).Single(o => o != chosen);

        // The total changed since the last answer, so that reading the checkout has something to remember
        await db.ProtocolSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.StateJson, x => x.StateJson.Replace("\"shown\"", "\"shownBefore\"")));
        var reads = 0;
        var chosenTotal = 0L;
        var store = InterruptedService<IProtocolSessionStore>.CreateAfter(
            Fixture.GetService<IProtocolSessionStore>(),
            async () =>
            {
                // Every request has its own context, with what it knows of the checkout
                Fixture.MockHttpContext.ClearSession();
                await using var server = Fixture.ServiceProvider.CreateAsyncScope();
                chosenTotal = Amount(
                    Json(await server.ServiceProvider.GetRequiredService<ICommerceProtocolAdapter>()
                        .UpdateSessionAsync(id, Choose(group["id"]!.GetValue<string>(), other), Agent)),
                    "total");
            },
            nameof(IProtocolSessionStore.GetByIdAsync),
            isNow: () => ++reads == readOfTheSession);

        Fixture.MockHttpContext.ClearSession();
        await ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(Fixture.ServiceProvider, store).GetSessionAsync(id, Agent);

        Fixture.MockHttpContext.ClearSession();
        var after = Json(await Adapter.GetSessionAsync(id, Agent));
        after["fulfillment"]!["methods"]![0]!["groups"]![0]!["selected_option_id"]!.GetValue<string>().ShouldBe(other);
        Amount(after, "total").ShouldBe(chosenTotal);
        chosenTotal.ShouldNotBe(Amount(session, "total"), "control: the change happened during the read");
    }

    private static UcpUpdateSessionRequestDto Choose(string groupId, string optionId) => new()
    {
        Fulfillment = new UcpFulfillmentRequestDto
        {
            Methods =
            [
                new UcpFulfillmentMethodRequestDto
                {
                    Type = "shipping",
                    Groups = [new UcpFulfillmentGroupSelectionDto { Id = groupId, SelectedOptionId = optionId }]
                }
            ]
        }
    };
}
