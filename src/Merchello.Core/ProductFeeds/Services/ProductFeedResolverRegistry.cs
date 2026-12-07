using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedResolverRegistry(
    ExtensionManager extensionManager,
    IServiceProvider serviceProvider,
    ILogger<ProductFeedResolverRegistry>? logger = null) : IProductFeedResolverRegistry
{
    private List<IProductFeedValueResolver>? _cachedResolvers;
    private Dictionary<string, IProductFeedValueResolver>? _cachedByAlias;

    public IReadOnlyCollection<IProductFeedValueResolver> GetResolvers()
    {
        EnsureLoaded();
        return _cachedResolvers!;
    }

    public IProductFeedValueResolver? GetResolver(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        EnsureLoaded();
        return _cachedByAlias!.GetValueOrDefault(alias.Trim());
    }

    private void EnsureLoaded()
    {
        if (_cachedResolvers != null && _cachedByAlias != null)
        {
            return;
        }

        var instances = extensionManager.GetInstances<IProductFeedValueResolver>(
                predicate: null,
                useCaching: true,
                serviceProvider: serviceProvider)
            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Alias))
            .Cast<IProductFeedValueResolver>()
            .ToList();

        var byAlias = new Dictionary<string, IProductFeedValueResolver>(StringComparer.OrdinalIgnoreCase);
        foreach (var resolver in instances)
        {
            var alias = resolver.Alias.Trim();
            if (!byAlias.TryAdd(alias, resolver))
            {
                logger?.LogWarning(
                    "Duplicate product feed resolver alias '{Alias}' ignored ({DuplicateType}); keeping {ExistingType}.",
                    alias,
                    resolver.GetType().FullName,
                    byAlias[alias].GetType().FullName);
            }
        }

        _cachedByAlias = byAlias;
        _cachedResolvers = byAlias.Values
            .OrderBy(r => r.Alias, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
