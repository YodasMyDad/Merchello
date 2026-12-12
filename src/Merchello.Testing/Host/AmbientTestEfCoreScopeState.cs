using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore.Storage;

namespace Merchello.Testing.Host;

/// <summary>
/// Shared transaction/context state for nested ambient scopes created by
/// <see cref="TestEfCoreScopeProviderProxy"/>.
/// </summary>
internal sealed class AmbientTestEfCoreScopeState(
    MerchelloDbContext dbContext,
    IDbContextTransaction transaction)
{
    private readonly Lock _gate = new();

    /// <summary>
    /// Open scopes sharing this ambient transaction, root first and innermost (ambient) last.
    /// </summary>
    private readonly List<object> _openScopes = [];

    private volatile bool _aborted;
    private volatile bool _isClosed;

    public MerchelloDbContext DbContext { get; } = dbContext;

    public IDbContextTransaction Transaction { get; } = transaction;

    public int Depth
    {
        get
        {
            lock (_gate)
            {
                return _openScopes.Count;
            }
        }
    }

    /// <summary>
    /// Set when any nested or root scope disposes without calling <c>Complete()</c>, or is disposed out of order,
    /// ensuring the shared ambient transaction rolls back atomically on root disposal.
    /// </summary>
    public bool Aborted
    {
        get => _aborted;
        set => _aborted = value;
    }

    /// <summary>
    /// Set once the root scope has been disposed and the transaction and context have been released.
    /// </summary>
    public bool IsClosed
    {
        get => _isClosed;
        set => _isClosed = value;
    }

    /// <summary>
    /// Registers a newly created scope as the innermost (ambient) scope.
    /// </summary>
    public void Push(object scope)
    {
        lock (_gate)
        {
            _openScopes.Add(scope);
        }
    }

    /// <summary>
    /// Removes a scope being disposed. Returns <c>false</c> when it was not the innermost open scope,
    /// which is the out-of-order disposal Umbraco rejects with
    /// "The Scope being disposed is not the Ambient Scope".
    /// </summary>
    public bool Pop(object scope)
    {
        lock (_gate)
        {
            for (var index = _openScopes.Count - 1; index >= 0; index--)
            {
                if (!ReferenceEquals(_openScopes[index], scope))
                {
                    continue;
                }

                var wasInnermost = index == _openScopes.Count - 1;
                _openScopes.RemoveAt(index);
                return wasInnermost;
            }

            return true;
        }
    }
}
