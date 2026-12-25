using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.StarterSite;

/// <summary>
/// Records the database commands of the current test, with the number of different ids that each one was sent. EF sends a list
/// of ids as one parameter per id, repeating the last one to round the list up, or as one JSON parameter.
/// </summary>
internal sealed class CommandRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private static readonly AsyncLocal<CommandRecorder?> Current = new();
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly ConcurrentQueue<(string Sql, int IdCount)> _commands = [];

    public CommandRecorder()
    {
        Current.Value = this;
        _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
    }

    public IReadOnlyCollection<(string Sql, int IdCount)> All => _commands;

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == DbLoggerCategory.Name)
        {
            _subscriptions.Add(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        // Other tests run at the same time and share the listener
        if (Current.Value == this && value.Value is CommandExecutedEventData e)
        {
            _commands.Enqueue((e.Command.CommandText, e.Command.Parameters.Cast<DbParameter>().SelectMany(ReadIds).Distinct().Count()));
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    private static IEnumerable<Guid> ReadIds(DbParameter parameter) => parameter.Value switch
    {
        Guid id => [id],
        string text => Regex.Matches(text, "[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}").Select(m => Guid.Parse(m.Value)),
        _ => []
    };
}
