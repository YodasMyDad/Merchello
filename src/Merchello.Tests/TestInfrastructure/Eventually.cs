namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Waits for work that goes on in the background. The wait ends as soon as the condition is true. The limit is only
/// there to end a test that would otherwise wait for ever, so it is far longer than a busy computer needs.
/// </summary>
internal static class Eventually
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    /// <summary>Returns false when the condition is still not true at the limit.</summary>
    public static async Task<bool> IsTrueAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(Limit);
        while (!await condition())
        {
            if (limit.IsCancellationRequested)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return true;
    }
}
