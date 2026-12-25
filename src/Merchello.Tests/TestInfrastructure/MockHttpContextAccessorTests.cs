using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

public class MockHttpContextAccessorTests
{
    /// <summary>Calls that run side by side share the one request of the fixture, so it must stand that.</summary>
    [Fact]
    public async Task CallsSideBySide_CanAllUseTheRequest()
    {
        const int calls = 8;
        const int keys = 2_000;
        var accessor = new MockHttpContextAccessor();
        using var start = new Barrier(calls);

        await Task.WhenAll(Enumerable.Range(0, calls).Select(call => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            var context = accessor.HttpContext!;
            for (var i = 0; i < keys; i++)
            {
                context.Items[(call, i)] = i;
                context.Items.Remove((call, i - 1));
                context.Items.TryGetValue("not there", out _).ShouldBeFalse();
                context.Items["not there"].ShouldBeNull();
                context.Session.Set($"{call}-{i}", [1]);
                context.Session.TryGetValue($"{call}-{i}", out _).ShouldBeTrue();
            }
        }, TaskCreationOptions.LongRunning)));

        accessor.HttpContext!.Items.Count.ShouldBe(calls);
        accessor.Session.Keys.Count().ShouldBe(calls * keys);
        accessor.ClearSession();
        accessor.HttpContext.Items.ShouldBeEmpty();
    }
}
