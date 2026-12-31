using Merchello.Core.Caching.Services.Interfaces;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A cache that keeps nothing.
/// </summary>
public sealed class PassThroughCacheService : ICacheService
{
    public Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        IEnumerable<string>? tags = null,
        CancellationToken cancellationToken = default) => factory(cancellationToken);

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
