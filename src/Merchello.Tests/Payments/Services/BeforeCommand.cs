using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Lets another server do something just before a command of this one: at the first command that has both texts.
/// </summary>
internal sealed class BeforeCommand(string text, Func<Task> action, string verb = "UPDATE") : DbCommandInterceptor
{
    public int Runs { get; private set; }
    public Task Other { get; private set; } = Task.CompletedTask;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await RunAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RunAsync(command);
        return result;
    }

    private async Task RunAsync(DbCommand command)
    {
        if (Runs == 0 && command.CommandText.Contains(verb, StringComparison.Ordinal) && command.CommandText.Contains(text, StringComparison.Ordinal))
        {
            Runs++;
            Other = OtherServer.RunAsync(action);
            await Task.WhenAny(Other, Task.Delay(1500)); // it may have to wait for this scope
        }
    }
}
