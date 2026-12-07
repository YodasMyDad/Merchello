using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedCollectionsResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "collections";
    public string Description => "Comma-separated product collection names.";
    public string DisplayName => "Collections";
    public string? HelpText => "Returns collection names for the product root, optionally limited or formatted with a custom separator.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional 'separator' (default ', '), 'max' count, or 'firstOnly' ('true'/'false').";
    public string? ArgsExampleJson => """{"separator": " > ", "max": "3"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var names = context.ProductRoot.Collections
            .Select(c => c.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0)
        {
            return Task.FromResult<string?>(null);
        }

        if (args.TryGetValue("firstOnly", out var firstOnly) &&
            string.Equals(firstOnly, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(names[0]);
        }

        if (args.TryGetValue("max", out var maxRaw) && int.TryParse(maxRaw, out var maxCount) && maxCount > 0)
        {
            names = names.Take(maxCount).ToList();
        }

        var separator = args.TryGetValue("separator", out var sep) && !string.IsNullOrEmpty(sep)
            ? sep
            : ", ";

        return Task.FromResult<string?>(string.Join(separator, names));
    }
}
