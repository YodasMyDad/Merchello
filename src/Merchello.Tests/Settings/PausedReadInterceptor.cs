using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Settings;

/// <summary>
/// Holds one query on a table after the database answered it, so a test can change the data in between.
/// </summary>
internal sealed class PausedReadInterceptor(string table) : DbCommandInterceptor
{
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pauseNext;

    public Task Paused => _paused.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public void PauseNext() => Volatile.Write(ref _pauseNext, 1);

    public void Resume() => _resumed.TrySetResult();

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase) &&
            Interlocked.Exchange(ref _pauseNext, 0) == 1)
        {
            _paused.TrySetResult();
            await _resumed.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }

        return result;
    }
}
