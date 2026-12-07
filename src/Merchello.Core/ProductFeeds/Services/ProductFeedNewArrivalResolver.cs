using System.Globalization;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedNewArrivalResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "new-arrival";
    public string Description => "Flags recently added products created within a configurable number of days.";
    public string DisplayName => "New Arrival";
    public string? HelpText => "Tags products created within the last N days for seasonal campaigns, Google custom labels, or OpenAI ads_metadata.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'days' (default 30), 'label' (default 'new_arrival'), 'otherLabel' (optional fallback for older items).";
    public string? ArgsExampleJson => """{"days": "30", "label": "new_arrival"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var days = 30;
        if (args.TryGetValue("days", out var daysRaw) &&
            int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDays) &&
            parsedDays > 0)
        {
            days = parsedDays;
        }

        var nowUtc = context.RunContext?.GeneratedAtUtc ?? DateTime.UtcNow;
        var createdUtc = context.Product.DateCreated.Kind == DateTimeKind.Local
            ? context.Product.DateCreated.ToUniversalTime()
            : DateTime.SpecifyKind(context.Product.DateCreated, DateTimeKind.Utc);

        var isNew = (nowUtc - createdUtc).TotalDays <= days;

        var label = args.TryGetValue("label", out var lbl) && !string.IsNullOrWhiteSpace(lbl)
            ? lbl.Trim()
            : "new_arrival";
        var otherLabel = args.TryGetValue("otherLabel", out var ol) && !string.IsNullOrWhiteSpace(ol)
            ? ol.Trim()
            : null;

        return Task.FromResult<string?>(isNew ? label : otherLabel);
    }
}
