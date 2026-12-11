using Merchello.Core.Search.Providers.Interfaces;

namespace Merchello.Core.Search.Providers.Models;

/// <summary>
/// Reference-counted lease over an active <see cref="ISearchProvider"/> snapshot so concurrent
/// searches and index updates never observe premature disposal during cache refreshes or settings saves.
/// </summary>
public sealed class SearchProviderLease(ISearchProvider provider, Action? release = null) : IDisposable
{
    private Action? _release = release;

    public ISearchProvider Provider { get; } = provider;

    public void Dispose()
    {
        Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
