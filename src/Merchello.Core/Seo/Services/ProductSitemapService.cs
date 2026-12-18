using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Seo.Services;

public class ProductSitemapService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICacheService cacheService,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICatalogLocalizationService? localizationService = null) : IProductSitemapService
{
    public const int DefaultMaxUrlsPerSitemap = 50_000;
    private const string SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private const string XhtmlNamespace = "http://www.w3.org/1999/xhtml";
    private static readonly TimeSpan SitemapCacheTtl = TimeSpan.FromMinutes(15);

    internal sealed record SitemapUrlEntry(
        string Loc,
        DateTime LastModifiedUtc,
        IReadOnlyList<(string HrefLang, string Href)> Alternates);

    internal sealed record SitemapDataset(
        List<SitemapUrlEntry> Entries,
        int IndexedProductCount,
        int ExcludedDraftOrArchivedCount,
        int ExcludedNoIndexCount,
        int ExcludedScheduledCount,
        int ExcludedMissingUrlCount,
        DateTime? LastModifiedUtc);

    public async Task<ProductSitemapResult?> GetSitemapAsync(
        GetProductSitemapParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var maxUrlsPerSitemap = Math.Clamp(parameters.MaxUrlsPerSitemap, 1, DefaultMaxUrlsPerSitemap);
        if (parameters.Page.HasValue && parameters.Page.Value < 1)
        {
            return null;
        }

        var (baseUrl, _) = await ResolveStoreBaseUrlAsync(parameters.RequestBaseUrl, cancellationToken);
        var effectiveStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        var baseUrlHash = ComputeShortHash(baseUrl);

        // Dataset is cached per-store+baseUrl so both valid requests and out-of-range page probes avoid DB hits
        // while never polluting the cache with bogus out-of-range page keys.
        var dataset = await GetCachedSitemapDatasetAsync(effectiveStoreId, baseUrl, baseUrlHash, cancellationToken);
        var totalUrls = dataset.Entries.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalUrls / (double)maxUrlsPerSitemap));

        if (parameters.Page.HasValue && parameters.Page.Value > totalPages)
        {
            return null;
        }

        var pageToken = parameters.Page.HasValue ? $"p{parameters.Page.Value}" : "root";
        var cacheKey = StoreCacheKeyHelper.BuildKey(
            effectiveStoreId,
            "sitemap",
            $"{pageToken}:m{maxUrlsPerSitemap}:b{baseUrlHash}");

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            _ =>
            {
                var result = parameters.Page.HasValue || totalUrls <= maxUrlsPerSitemap
                    ? RenderUrlSet(dataset.Entries, parameters.Page ?? 1, maxUrlsPerSitemap, totalPages, dataset.LastModifiedUtc)
                    : RenderSitemapIndex(baseUrl, dataset.Entries, maxUrlsPerSitemap, totalPages, dataset.LastModifiedUtc);

                return Task.FromResult(result);
            },
            ttl: SitemapCacheTtl,
            tags: [Constants.CacheTags.Sitemap],
            cancellationToken: cancellationToken);
    }

    public async Task<ProductSitemapSummaryDto> GetSitemapSummaryAsync(
        string? requestBaseUrl = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, storePathPrefix) = await ResolveStoreBaseUrlAsync(requestBaseUrl, cancellationToken);
        var effectiveStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        var dataset = await GetCachedSitemapDatasetAsync(effectiveStoreId, baseUrl, ComputeShortHash(baseUrl), cancellationToken);
        var totalUrls = dataset.Entries.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(totalUrls / (double)DefaultMaxUrlsPerSitemap));
        var relativeSitemapPath = string.IsNullOrEmpty(storePathPrefix)
            ? "/sitemap-products.xml"
            : $"{storePathPrefix}/sitemap-products.xml";

        var sitemapUrl = !string.IsNullOrEmpty(baseUrl)
            ? $"{baseUrl.TrimEnd('/')}/sitemap-products.xml"
            : relativeSitemapPath;

        return new ProductSitemapSummaryDto
        {
            SitemapUrl = sitemapUrl,
            StorePathPrefix = storePathPrefix,
            IndexedProductCount = dataset.IndexedProductCount,
            TotalUrlCount = totalUrls,
            ExcludedDraftOrArchivedCount = dataset.ExcludedDraftOrArchivedCount,
            ExcludedNoIndexCount = dataset.ExcludedNoIndexCount,
            ExcludedScheduledCount = dataset.ExcludedScheduledCount,
            ExcludedMissingUrlCount = dataset.ExcludedMissingUrlCount,
            PageCount = pageCount,
            MaxUrlsPerSitemap = DefaultMaxUrlsPerSitemap,
            IsIndexPaginated = totalUrls > DefaultMaxUrlsPerSitemap,
            LastModifiedUtc = dataset.LastModifiedUtc
        };
    }

    private async Task<SitemapDataset> GetCachedSitemapDatasetAsync(
        Guid effectiveStoreId,
        string baseUrl,
        string baseUrlHash,
        CancellationToken cancellationToken)
    {
        var datasetCacheKey = StoreCacheKeyHelper.BuildKey(effectiveStoreId, "sitemap", $"dataset:b{baseUrlHash}");
        var cached = await cacheService.GetOrCreateAsync(
            datasetCacheKey,
            ct => BuildSitemapDatasetAsync(baseUrl, ct),
            ttl: SitemapCacheTtl,
            tags: [Constants.CacheTags.Sitemap],
            cancellationToken: cancellationToken);

        return cached ?? new SitemapDataset([], 0, 0, 0, 0, 0, null);
    }

    private async Task<SitemapDataset> BuildSitemapDatasetAsync(
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new SitemapDataset([], 0, 0, 0, 0, 0, null);
        }

        var defaultCulture = "en-US";
        if (localizationService != null)
        {
            var overview = await localizationService.GetConfiguredLanguagesAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(overview.DefaultCulture))
            {
                defaultCulture = overview.DefaultCulture;
            }
        }

        var nowUtc = DateTime.UtcNow;

        // Read minimal columns in one short read scope; aggregate Max(DateUpdated) in memory (SQLite-safe)
        List<(Guid Id, string? RootUrl, ProductStatus Status, bool NoIndex, DateTime? PublishAtUtc, DateTime? UnpublishAtUtc)> allRoots;
        Dictionary<Guid, DateTime> variantMaxUpdatedByRoot = [];
        Dictionary<Guid, List<(string Culture, string RootUrl, DateTime DateUpdatedUtc)>> translationsByRoot = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (allRoots, variantMaxUpdatedByRoot, translationsByRoot) = await scope.ExecuteWithContextAsync(async db =>
            {
                IQueryable<ProductRoot> rootQuery = db.RootProducts.AsNoTracking();
                if (allowedProductRootIds != null)
                {
                    var allowedList = allowedProductRootIds.ToList();
                    rootQuery = rootQuery.Where(pr => allowedList.Contains(pr.Id));
                }

                var roots = await rootQuery
                    .Select(pr => new
                    {
                        pr.Id,
                        pr.RootUrl,
                        pr.Status,
                        pr.NoIndex,
                        pr.PublishAtUtc,
                        pr.UnpublishAtUtc
                    })
                    .ToListAsync(cancellationToken);

                var rootTuples = roots
                    .Select(r => (r.Id, r.RootUrl, r.Status, r.NoIndex, r.PublishAtUtc, r.UnpublishAtUtc))
                    .ToList();

                var candidateIds = roots
                    .Where(r => r.Status == ProductStatus.Active &&
                                !r.NoIndex &&
                                !string.IsNullOrWhiteSpace(r.RootUrl) &&
                                (!r.PublishAtUtc.HasValue || r.PublishAtUtc.Value <= nowUtc) &&
                                (!r.UnpublishAtUtc.HasValue || r.UnpublishAtUtc.Value > nowUtc))
                    .Select(r => r.Id)
                    .ToList();

                var variantMap = new Dictionary<Guid, DateTime>();
                var transMap = new Dictionary<Guid, List<(string Culture, string RootUrl, DateTime DateUpdatedUtc)>>();

                if (candidateIds.Count > 0)
                {
                    var variantRows = await db.Products
                        .AsNoTracking()
                        .Where(p => candidateIds.Contains(p.ProductRootId))
                        .Select(p => new { p.ProductRootId, p.DateUpdated })
                        .ToListAsync(cancellationToken);

                    foreach (var v in variantRows)
                    {
                        var utc = NormalizeUtc(v.DateUpdated);
                        if (!variantMap.TryGetValue(v.ProductRootId, out var current) || utc > current)
                        {
                            variantMap[v.ProductRootId] = utc;
                        }
                    }

                    var translationRows = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => candidateIds.Contains(t.ProductRootId) &&
                                    t.RootUrl != null &&
                                    t.RootUrl != string.Empty)
                        .Select(t => new { t.ProductRootId, t.Culture, RootUrl = t.RootUrl!, t.DateUpdatedUtc })
                        .ToListAsync(cancellationToken);

                    foreach (var t in translationRows)
                    {
                        if (!transMap.TryGetValue(t.ProductRootId, out var list))
                        {
                            list = [];
                            transMap[t.ProductRootId] = list;
                        }

                        list.Add((t.Culture, t.RootUrl, NormalizeUtc(t.DateUpdatedUtc)));
                    }
                }

                return (rootTuples, variantMap, transMap);
            });
            scope.Complete();
        }

        var indexedProducts = 0;
        var excludedDraftOrArchived = 0;
        var excludedNoIndex = 0;
        var excludedScheduled = 0;
        var excludedMissingUrl = 0;

        var eligibleRoots = new List<(Guid Id, string NormalizedRootPath, DateTime LastModifiedUtc)>();

        foreach (var root in allRoots)
        {
            if (root.Status != ProductStatus.Active)
            {
                excludedDraftOrArchived++;
                continue;
            }

            if ((root.PublishAtUtc.HasValue && root.PublishAtUtc.Value > nowUtc) ||
                (root.UnpublishAtUtc.HasValue && root.UnpublishAtUtc.Value <= nowUtc))
            {
                excludedScheduled++;
                continue;
            }

            if (root.NoIndex)
            {
                excludedNoIndex++;
                continue;
            }

            var normalizedPath = UrlRedirectPathHelper.NormalizeSlugPath(root.RootUrl);
            if (string.IsNullOrEmpty(normalizedPath))
            {
                excludedMissingUrl++;
                continue;
            }

            // ProductContentFinder requires at least one variant to render
            if (!variantMaxUpdatedByRoot.TryGetValue(root.Id, out var lastModUtc))
            {
                excludedMissingUrl++;
                continue;
            }

            if (root.PublishAtUtc.HasValue && root.PublishAtUtc.Value > lastModUtc)
            {
                lastModUtc = NormalizeUtc(root.PublishAtUtc.Value);
            }

            indexedProducts++;
            eligibleRoots.Add((root.Id, normalizedPath, lastModUtc));
        }

        // Deterministic ordering so multi-page sitemap slices are stable across requests
        eligibleRoots.Sort((a, b) =>
        {
            var cmp = string.Compare(a.NormalizedRootPath, b.NormalizedRootPath, StringComparison.Ordinal);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });

        var entries = new List<SitemapUrlEntry>(eligibleRoots.Count);
        var seenLocs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime? overallLastMod = null;

        foreach (var root in eligibleRoots)
        {
            var defaultLoc = BuildAbsoluteProductUrl(baseUrl, root.NormalizedRootPath);
            var productLastMod = root.LastModifiedUtc;

            var cultureUrls = new List<(string Culture, string Loc, DateTime LastMod)>
            {
                (defaultCulture, defaultLoc, productLastMod)
            };

            if (translationsByRoot.TryGetValue(root.Id, out var translations) && translations.Count > 0)
            {
                foreach (var trans in translations.OrderBy(t => t.Culture, StringComparer.OrdinalIgnoreCase))
                {
                    var normalizedTransPath = UrlRedirectPathHelper.NormalizeSlugPath(trans.RootUrl);
                    if (string.IsNullOrEmpty(normalizedTransPath))
                    {
                        continue;
                    }

                    if (cultureUrls.Any(c => string.Equals(c.Culture, trans.Culture, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var langPrefix = trans.Culture.Split('-')[0].ToLowerInvariant();
                    var fullCulturePrefix = trans.Culture.ToLowerInvariant();
                    var alreadyPrefixed =
                        normalizedTransPath.Equals($"/{langPrefix}", StringComparison.Ordinal) ||
                        normalizedTransPath.StartsWith($"/{langPrefix}/", StringComparison.Ordinal) ||
                        normalizedTransPath.Equals($"/{fullCulturePrefix}", StringComparison.Ordinal) ||
                        normalizedTransPath.StartsWith($"/{fullCulturePrefix}/", StringComparison.Ordinal);
                    var localizedPath = string.Equals(trans.Culture, defaultCulture, StringComparison.OrdinalIgnoreCase) || alreadyPrefixed
                        ? normalizedTransPath
                        : $"/{langPrefix}{normalizedTransPath}";

                    var localizedLoc = BuildAbsoluteProductUrl(baseUrl, localizedPath);
                    var transLastMod = trans.DateUpdatedUtc > productLastMod ? trans.DateUpdatedUtc : productLastMod;
                    cultureUrls.Add((trans.Culture, localizedLoc, transLastMod));
                }
            }

            // Build hreflang alternate set only when multi-language URLs exist (plus x-default)
            IReadOnlyList<(string HrefLang, string Href)> alternates = [];
            if (cultureUrls.Count > 1)
            {
                var altList = new List<(string HrefLang, string Href)>(cultureUrls.Count + 1);
                foreach (var c in cultureUrls)
                {
                    altList.Add((c.Culture, c.Loc));
                }

                altList.Add(("x-default", cultureUrls[0].Loc));
                alternates = altList;
            }

            foreach (var item in cultureUrls)
            {
                if (!seenLocs.Add(item.Loc))
                {
                    continue;
                }

                entries.Add(new SitemapUrlEntry(item.Loc, item.LastMod, alternates));
                if (!overallLastMod.HasValue || item.LastMod > overallLastMod.Value)
                {
                    overallLastMod = item.LastMod;
                }
            }
        }

        return new SitemapDataset(
            entries,
            indexedProducts,
            excludedDraftOrArchived,
            excludedNoIndex,
            excludedScheduled,
            excludedMissingUrl,
            overallLastMod);
    }

    private async Task<(string BaseUrl, string StorePathPrefix)> ResolveStoreBaseUrlAsync(
        string? requestBaseUrl,
        CancellationToken cancellationToken)
    {
        // In multi-store setups, prefer the active store's primary domain/path-prefix binding when configured
        if (multiStoreService != null && storeContext != null && storeContext.CurrentStoreId != Guid.Empty)
        {
            var store = await multiStoreService.GetStoreByIdAsync(storeContext.CurrentStoreId, cancellationToken);
            var primaryDomain = store?.Domains?
                .OrderByDescending(d => d.IsPrimary)
                .ThenBy(d => d.Id)
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Hostname) || !string.IsNullOrWhiteSpace(d.PathPrefix));

            if (primaryDomain != null)
            {
                var domainPrefix = NormalizePathPrefix(primaryDomain.PathPrefix);
                var origin = BuildOriginFromDomainOrRequest(primaryDomain.Hostname, requestBaseUrl);
                if (!string.IsNullOrEmpty(origin))
                {
                    var baseUrl = string.IsNullOrEmpty(domainPrefix) ? origin : $"{origin}{domainPrefix}";
                    return (baseUrl, domainPrefix);
                }
            }
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var configuredWebsiteUrl = runtimeSettings.Merchello.Store.WebsiteUrl;

        var normalizedConfigured = StoreUrlHelper.NormalizeStoreBaseUrl(configuredWebsiteUrl);
        if (!string.IsNullOrEmpty(normalizedConfigured))
        {
            return (normalizedConfigured, StoreUrlHelper.ExtractPathPrefix(normalizedConfigured));
        }

        var normalizedRequest = StoreUrlHelper.NormalizeStoreBaseUrl(requestBaseUrl);
        if (!string.IsNullOrEmpty(normalizedRequest))
        {
            return (normalizedRequest, StoreUrlHelper.ExtractPathPrefix(normalizedRequest));
        }

        return (string.Empty, string.Empty);
    }

    private static string NormalizePathPrefix(string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            return string.Empty;
        }

        var trimmed = pathPrefix.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    private static string? BuildOriginFromDomainOrRequest(string? hostname, string? requestBaseUrl)
    {
        var scheme = "https";
        if (Uri.TryCreate(requestBaseUrl?.Trim(), UriKind.Absolute, out var reqUri) &&
            (reqUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             reqUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            scheme = reqUri.Scheme;
        }

        if (!string.IsNullOrWhiteSpace(hostname))
        {
            var trimmedHost = hostname.Trim();
            if (trimmedHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmedHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return StoreUrlHelper.NormalizeOriginRoot(trimmedHost);
            }

            return StoreUrlHelper.NormalizeOriginRoot($"{scheme}://{trimmedHost.TrimEnd('/')}");
        }

        return StoreUrlHelper.NormalizeOriginRoot(requestBaseUrl);
    }

    private static string BuildAbsoluteProductUrl(string baseUrl, string normalizedPath)
    {
        var escapedPath = UrlRedirectPathHelper.EscapePathPreservingSlashes(normalizedPath);
        if (string.IsNullOrEmpty(baseUrl))
        {
            return escapedPath;
        }

        return $"{baseUrl.TrimEnd('/')}{escapedPath}";
    }

    private static ProductSitemapResult RenderUrlSet(
        List<SitemapUrlEntry> allEntries,
        int page,
        int maxUrlsPerSitemap,
        int totalPages,
        DateTime? overallLastMod)
    {
        var skip = (page - 1) * maxUrlsPerSitemap;
        var slice = allEntries.Skip(skip).Take(maxUrlsPerSitemap).ToList();
        var hasAlternates = slice.Any(e => e.Alternates.Count > 1);
        var pageLastMod = slice.Count > 0
            ? slice.Max(e => e.LastModifiedUtc)
            : (overallLastMod ?? DateTime.UtcNow);

        var sb = new StringBuilder(Math.Max(512, slice.Count * 160));
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            OmitXmlDeclaration = false
        };

        using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("urlset", SitemapNamespace);
            if (hasAlternates)
            {
                writer.WriteAttributeString("xmlns", "xhtml", null, XhtmlNamespace);
            }

            foreach (var entry in slice)
            {
                writer.WriteStartElement("url", SitemapNamespace);
                writer.WriteElementString("loc", SitemapNamespace, entry.Loc);
                writer.WriteElementString("lastmod", SitemapNamespace, entry.LastModifiedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));

                if (entry.Alternates.Count > 1)
                {
                    foreach (var (hrefLang, href) in entry.Alternates)
                    {
                        writer.WriteStartElement("xhtml", "link", XhtmlNamespace);
                        writer.WriteAttributeString("rel", "alternate");
                        writer.WriteAttributeString("hreflang", hrefLang);
                        writer.WriteAttributeString("href", href);
                        writer.WriteEndElement();
                    }
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        var xml = sb.ToString();
        return new ProductSitemapResult
        {
            Xml = xml,
            ETag = ComputeETag(xml),
            LastModifiedUtc = pageLastMod,
            IsSitemapIndex = false,
            UrlCount = slice.Count,
            TotalPages = totalPages
        };
    }

    private static ProductSitemapResult RenderSitemapIndex(
        string baseUrl,
        List<SitemapUrlEntry> allEntries,
        int maxUrlsPerSitemap,
        int totalPages,
        DateTime? overallLastMod)
    {
        var sb = new StringBuilder(512 + totalPages * 160);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            OmitXmlDeclaration = false
        };

        var indexLastMod = overallLastMod ?? DateTime.UtcNow;

        using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("sitemapindex", SitemapNamespace);

            for (var p = 1; p <= totalPages; p++)
            {
                var skip = (p - 1) * maxUrlsPerSitemap;
                var pageLastMod = indexLastMod;
                var hasAny = false;
                for (var i = skip; i < Math.Min(allEntries.Count, skip + maxUrlsPerSitemap); i++)
                {
                    var ts = allEntries[i].LastModifiedUtc;
                    if (!hasAny || ts > pageLastMod)
                    {
                        pageLastMod = ts;
                        hasAny = true;
                    }
                }

                var childPath = $"/sitemap-products-{p}.xml";
                var childLoc = string.IsNullOrEmpty(baseUrl)
                    ? childPath
                    : $"{baseUrl.TrimEnd('/')}{childPath}";

                writer.WriteStartElement("sitemap", SitemapNamespace);
                writer.WriteElementString("loc", SitemapNamespace, childLoc);
                writer.WriteElementString("lastmod", SitemapNamespace, pageLastMod.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        var xml = sb.ToString();
        return new ProductSitemapResult
        {
            Xml = xml,
            ETag = ComputeETag(xml),
            LastModifiedUtc = indexLastMod,
            IsSitemapIndex = true,
            UrlCount = allEntries.Count,
            TotalPages = totalPages
        };
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string ComputeETag(string xml)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(xml));
        return $"\"{Convert.ToHexString(hash)[..24].ToLowerInvariant()}\"";
    }

    private static string ComputeShortHash(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "rel";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private sealed class Utf8StringWriter(StringBuilder sb) : StringWriter(sb)
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
