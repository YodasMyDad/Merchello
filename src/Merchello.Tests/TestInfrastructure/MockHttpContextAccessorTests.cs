using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>Calls that a test runs side by side can have a request each, as in a shop.</summary>
public class MockHttpContextAccessorTests
{
    private readonly MockHttpContextAccessor _accessor = new();

    [Fact]
    public async Task CallsWithTheirOwnRequest_ShareTheSessionButNoItems()
    {
        var shared = _accessor.HttpContext.ShouldNotBeNull();
        shared.Items["owner"] = "test";
        var start = new StartTogether(2);

        async Task<object?> CallAsync(string name)
        {
            await Task.Yield();
            _accessor.StartOwnRequest();
            var request = _accessor.HttpContext.ShouldNotBeNull();
            request.Items["owner"].ShouldBeNull();
            request.Items["owner"] = name;
            request.Session.ShouldBeSameAs(shared.Session);
            await start.ArriveAsync();
            return _accessor.HttpContext!.Items["owner"];
        }

        (await Task.WhenAll(CallAsync("first"), CallAsync("second"))).ShouldBe(["first", "second"]);
        _accessor.HttpContext.ShouldBeSameAs(shared);
        shared.Items["owner"].ShouldBe("test");
    }
}
