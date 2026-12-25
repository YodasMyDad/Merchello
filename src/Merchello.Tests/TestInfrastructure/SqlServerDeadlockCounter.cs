using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Counts the deadlocks of this process, also those that a retry hides. Only for a collection that runs by itself.
/// </summary>
internal sealed class SqlServerDeadlockCounter : IDisposable
{
    private readonly ConcurrentDictionary<SqlException, byte> _deadlocks = new(ReferenceEqualityComparer.Instance);

    public SqlServerDeadlockCounter() => AppDomain.CurrentDomain.FirstChanceException += OnException;

    public int Count => _deadlocks.Count;

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= OnException;

    private void OnException(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (args.Exception is SqlException { Number: 1205 } deadlock)
        {
            _deadlocks.TryAdd(deadlock, 0);
        }
    }
}
