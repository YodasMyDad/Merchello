using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedFilterValueResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "product-filter";
    public string Description => "Resolves assigned product filter value(s) from a named filter group.";
    public string DisplayName => "Product Filter Group";
    public string? HelpText => "Returns the product's assigned filter value(s) for a specific Product Filter Group (e.g. Gender, Age Group, Season, Pattern).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Required: 'group' (filter group name). Optional: 'separator' (default ', '), 'firstOnly' ('true'|'false').";
    public string? ArgsExampleJson => """{"group": "Gender", "firstOnly": "true"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        if (!args.TryGetValue("group", out var groupName) || string.IsNullOrWhiteSpace(groupName))
        {
            return Task.FromResult<string?>(null);
        }

        var targetGroup = groupName.Trim();
        var values = context.Product.Filters
            .Where(f => !string.IsNullOrWhiteSpace(f.Name) &&
                        f.ParentGroup != null &&
                        string.Equals(f.ParentGroup.Name?.Trim(), targetGroup, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (values.Count == 0)
        {
            return Task.FromResult<string?>(null);
        }

        if (args.TryGetValue("firstOnly", out var firstOnly) &&
            string.Equals(firstOnly.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(values[0]);
        }

        var separator = args.TryGetValue("separator", out var sep) && !string.IsNullOrEmpty(sep)
            ? sep
            : ", ";

        return Task.FromResult<string?>(string.Join(separator, values));
    }
}
