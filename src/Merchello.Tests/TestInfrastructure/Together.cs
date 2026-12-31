using Shouldly;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Work that must be able to go on at the same moment. The limit is shorter than the time after which Merchello gives up
/// on a lock by itself, so a test fails when two requests wait for each other, also if that ends later.
/// </summary>
public static class Together
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>Starts work of another request: it does not share anything with the caller.</summary>
    public static Task<T> StartRequest<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    public static async Task ShouldFinishAsync(params (string Name, Task Work)[] requests)
    {
        var all = Task.WhenAll(requests.Select(r => r.Work));
        await Task.WhenAny(all, Task.Delay(Limit));
        requests.Where(r => !r.Work.IsCompleted).Select(r => r.Name)
            .ShouldBeEmpty($"still waiting after {Limit.TotalSeconds} seconds");
        await all;
    }
}
