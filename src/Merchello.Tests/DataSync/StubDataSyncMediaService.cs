using System.Text.RegularExpressions;
using Ganss.Xss;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;

namespace Merchello.Tests.DataSync;

public partial class StubDataSyncMediaService : IDataSyncMediaService
{
    [GeneratedRegex(@"https?://cdn\.shopify\.com/[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ShopifyCdnUrlRegex();

    // The real service finds a picture that it downloaded before by its name
    private readonly Dictionary<string, Guid> _imported = [];

    public List<DataSyncImportImageParameters> Requests { get; } = [];
    public int ImportedImageCount { get; private set; }
    public int LocalizedBodyImageCount { get; private set; }

    public int EnsureProductFolder(string handle, Dictionary<string, int> folderCache)
    {
        if (folderCache.TryGetValue(handle, out var id))
        {
            return id;
        }

        id = folderCache.Count + 100;
        folderCache[handle] = id;
        return id;
    }

    public Task<Guid?> ImportImageAsync(DataSyncImportImageParameters parameters, CancellationToken cancellationToken = default)
    {
        Requests.Add(parameters);
        if (!Uri.TryCreate(parameters.ImageUrl, UriKind.Absolute, out _))
        {
            return Task.FromResult<Guid?>(null);
        }

        if (parameters.ImageUrl.Contains("not-found", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<Guid?>(null);
        }

        if (_imported.TryGetValue(parameters.ImageUrl, out var known))
        {
            return Task.FromResult<Guid?>(known);
        }

        var key = Guid.NewGuid();
        _imported[parameters.ImageUrl] = key;
        ImportedImageCount++;
        return Task.FromResult<Guid?>(key);
    }

    public Task<(string SanitizedHtml, int LocalizedCount)> SanitizeAndLocalizeHtmlAsync(
        DataSyncLocalizeHtmlParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parameters.RawHtml))
        {
            return Task.FromResult((string.Empty, 0));
        }

        var html = parameters.RawHtml;
        var localized = 0;

        if (parameters.LocalizeShopifyCdnImages)
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in ShopifyCdnUrlRegex().Matches(html))
            {
                if (!seen.ContainsKey(match.Value))
                {
                    var key = Guid.NewGuid().ToString("N");
                    seen[match.Value] = $"/media/imported/{key}.jpg";
                    localized++;
                    LocalizedBodyImageCount++;
                }
            }

            foreach (var kvp in seen)
            {
                html = html.Replace(kvp.Key, kvp.Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        var sanitizer = new HtmlSanitizer();
        return Task.FromResult((sanitizer.Sanitize(html), localized));
    }

    public string? ResolveMediaPublicUrl(string? imageReference, string? websiteBaseUrl) =>
        Guid.TryParse(imageReference, out var key) && _imported.FirstOrDefault(i => i.Value == key).Key is { } url
            ? $"{websiteBaseUrl?.TrimEnd('/')}/media/{key:N}/{DataSyncMediaService.BuildDeterministicMediaName(new Uri(url))}.jpg"
            : imageReference;
}
