using Merchello.Tests.TestInfrastructure;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Random journeys over the refunds of one order of 100, paid with 60 and 40. The gateway keeps its own books. Staff answer
/// what those books say at that moment. After every step: what can still be refunded plus what is really gone is never more
/// than what was paid. At the end the books are equal, or a note tells staff.
/// </summary>
[Collection("Integration Tests")]
public class RefundJourneyTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    public static TheoryData<int, bool> Seeds()
    {
        var data = new TheoryData<int, bool>();
        for (var seed = 1; seed <= 100; seed++)
        {
            data.Add(seed, true);
            data.Add(seed, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Journey(int seed, bool gatewayRecognisesKeys)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var journey = new RefundJourney(fixture, new Random(seed * 7919), gatewayRecognisesKeys);
        await journey.RunAsync(steps: 22);
    }

    public static TheoryData<int, bool, bool> SeedsOnTwoServers()
    {
        var data = new TheoryData<int, bool, bool>();
        foreach (var seed in Enumerable.Range(3001, 80).Concat(Enumerable.Range(4001, 40)))
        {
            data.Add(seed, true, seed % 2 == (seed < 4000 ? 0 : 1));
            data.Add(seed, false, seed % 2 == (seed < 4000 ? 1 : 0));
        }

        return data;
    }

    /// <summary>The gateway's events have IDs or not, and can reach two servers at once.</summary>
    [Theory]
    [MemberData(nameof(SeedsOnTwoServers))]
    public async Task JourneyOnTwoServers(int seed, bool gatewayRecognisesKeys, bool hasEventIds)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var journey = new RefundJourney(fixture, new Random(seed * 104729), gatewayRecognisesKeys, hasEventIds);
        await journey.RunAsync(steps: 26);
    }
}
