namespace Merchello.Tests.Http;

/// <summary>
/// Runs work on the test site one piece at a time, with a time limit. SQLite has one writer: when something else writes
/// between a read and a write of the same transaction, Umbraco keeps retrying a write that can never succeed. Without
/// this class such a hang would stop the whole test run instead of failing one test.
/// </summary>
internal sealed class OneAtATime(TimeSpan timeLimit) : IDisposable
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile string? _hangingWork;

    public async Task<T> RunAsync<T>(string name, Func<Task<T>> work)
    {
        if (_hangingWork is null && !await _turn.WaitAsync(timeLimit))
        {
            throw new TimeoutException($"'{name}' waited longer than {timeLimit} for other work on the test site.");
        }

        if (_hangingWork is { } hanging)
        {
            throw new TimeoutException($"'{name}' cannot run: '{hanging}' never finished, so the test site is not usable any more.");
        }

        try
        {
            // Umbraco blocks the thread while it waits for the database, so awaiting it directly would never time out.
            return await Task.Run(work).WaitAsync(timeLimit);
        }
        catch (TimeoutException ex)
        {
            _hangingWork = name;
            throw new TimeoutException($"'{name}' did not finish within {timeLimit}. If it waited for the site's SQLite database, something else was writing to it.", ex);
        }
        finally
        {
            _turn.Release();
        }
    }

    public Task RunAsync(string name, Func<Task> work) => RunAsync(name, async () =>
    {
        await work();
        return true;
    });

    public void Dispose() => _turn.Dispose();
}
