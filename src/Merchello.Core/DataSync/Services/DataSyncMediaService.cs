using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ganss.Xss;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Reviews.Helpers;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Extensions;

namespace Merchello.Core.DataSync.Services;

public partial class DataSyncMediaService(
    IMediaService mediaService,
    MediaFileManager mediaFileManager,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IShortStringHelper shortStringHelper,
    IContentTypeBaseServiceProvider contentTypeBaseServiceProvider,
    IHttpClientFactory httpClientFactory,
    DataSyncIssueFactory issueFactory,
    IOptions<DataSyncSettings> options) : IDataSyncMediaService
{
    public const string HttpClientName = "DataSyncMedia";

    private const string ImageMediaTypeAlias = "Image";
    private const string ImagePropertyAlias = "umbracoFile";
    private const string FolderMediaTypeAlias = "Folder";
    private const string RootProductsFolderName = "Products";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif" };

    private static readonly string[] TemporaryParameterPrefixes = ["x-amz-", "x-goog-", "utm_"];

    private static readonly HashSet<string> TemporaryParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "expires", "signature", "key-pair-id", "policy", "awsaccesskeyid", "googleaccessid"
    };

    private static readonly HashSet<string> AzureSignatureParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "sig", "sv", "ss", "srt", "sp", "st", "se", "spr", "sr", "sip", "si", "skoid", "sktid", "skt", "ske", "sks", "skv"
    };

    private readonly DataSyncSettings _settings = options.Value;

    [GeneratedRegex(@"<img\b([^>]*?)\bsrc\s*=\s*([""'])(?<url>https?://cdn\.shopify\.com/[^""']+)\2([^>]*?)>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ShopifyCdnImgTagRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9._-]+", RegexOptions.Compiled)]
    private static partial Regex UnsafeFileNameCharsRegex();

    public int EnsureProductFolder(string handle, Dictionary<string, int> folderCache)
    {
        var rootFolderId = EnsureChildFolder(-1, RootProductsFolderName, folderCache);
        var safeHandle = string.IsNullOrWhiteSpace(handle) ? "imported" : SanitizeFolderName(handle);
        return EnsureChildFolder(rootFolderId, safeHandle, folderCache);
    }

    public async Task<Guid?> ImportImageAsync(
        DataSyncImportImageParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (string.IsNullOrWhiteSpace(parameters.ImageUrl))
        {
            return null;
        }

        var normalizedUrl = parameters.ImageUrl.Trim();
        if (parameters.SessionCache.TryGetValue(normalizedUrl, out var cached))
        {
            return cached;
        }

        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(normalizedUrl, requireHttps: false, out var safeUri, out var validationError) ||
            safeUri == null)
        {
            AddImageIssue(parameters.RunId, parameters.Handle, parameters.RowNumber, parameters.Field, "invalid_image_url",
                $"Image URL '{normalizedUrl}' was rejected: {validationError}", parameters.ContinueOnFailure, parameters.Issues);
            parameters.SessionCache[normalizedUrl] = null;
            return null;
        }

        var dedupeMediaName = BuildDeterministicMediaName(safeUri);
        var existingMedia = FindExistingChildMedia(parameters.ParentMediaId, dedupeMediaName, GetEarlierMediaName(safeUri));
        if (existingMedia != null)
        {
            parameters.SessionCache[normalizedUrl] = existingMedia.Key;
            return existingMedia.Key;
        }

        try
        {
            var maxImageBytes = Math.Max(1024, _settings.MaxImageBytes);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _settings.ImageDownloadTimeoutSeconds)));
            var token = timeoutCts.Token;

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await SendFollowingSafeRedirectsAsync(client, safeUri, token);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode} while downloading image.");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Content type '{mediaType}' is not an image.");
            }

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxImageBytes)
            {
                throw new InvalidOperationException($"Image exceeded max size ({contentLength} bytes > {maxImageBytes} bytes).");
            }

            await using var sourceStream = await response.Content.ReadAsStreamAsync(token);
            var bytes = await ReadWithLimitAsync(sourceStream, maxImageBytes, token)
                ?? throw new InvalidOperationException($"Image exceeded max size ({maxImageBytes} bytes).");

            if (!TryDetectImageExtension(bytes, out var extension))
            {
                throw new InvalidOperationException("Downloaded bytes are not a supported image format (JPEG, PNG, GIF, WebP, AVIF).");
            }

            if (parameters.RemoveHiddenData && extension is ".jpg" or ".png" or ".webp")
            {
                bytes = PhotoMetadata.Remove(bytes, extension) ?? throw new InvalidOperationException("The downloaded file has no picture in it.");
            }

            var fileName = $"{dedupeMediaName}{extension}";
            var media = mediaService.CreateMedia(dedupeMediaName, parameters.ParentMediaId, ImageMediaTypeAlias);

            await using var buffer = new MemoryStream(bytes, writable: false);
            media.SetValue(
                mediaFileManager,
                mediaUrlGenerators,
                shortStringHelper,
                contentTypeBaseServiceProvider,
                ImagePropertyAlias,
                fileName,
                buffer,
                null,
                null);

            if (!string.IsNullOrWhiteSpace(parameters.AltText))
            {
                TrySetAltTextProperty(media, parameters.AltText.Trim());
            }

            mediaService.Save(media);
            parameters.SessionCache[normalizedUrl] = media.Key;
            return media.Key;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddImageIssue(parameters.RunId, parameters.Handle, parameters.RowNumber, parameters.Field, "image_import_failed",
                $"Failed to import image '{normalizedUrl}': {ex.Message}", parameters.ContinueOnFailure, parameters.Issues);
            parameters.SessionCache[normalizedUrl] = null;
            return null;
        }
    }

    public async Task<(string SanitizedHtml, int LocalizedCount)> SanitizeAndLocalizeHtmlAsync(
        DataSyncLocalizeHtmlParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (string.IsNullOrWhiteSpace(parameters.RawHtml))
        {
            return (string.Empty, 0);
        }

        var workingHtml = parameters.RawHtml;
        var localizedCount = 0;

        if (parameters.LocalizeShopifyCdnImages && workingHtml.Contains("cdn.shopify.com", StringComparison.OrdinalIgnoreCase))
        {
            var matches = ShopifyCdnImgTagRegex().Matches(workingHtml);
            if (matches.Count > 0)
            {
                var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (Match match in matches)
                {
                    var url = match.Groups["url"].Value;
                    if (string.IsNullOrWhiteSpace(url) || replacements.ContainsKey(url))
                    {
                        continue;
                    }

                    var mediaKey = await ImportImageAsync(
                        new DataSyncImportImageParameters
                        {
                            RunId = parameters.RunId,
                            Handle = parameters.Handle,
                            Field = "BodyHtml",
                            ImageUrl = url,
                            ParentMediaId = parameters.ParentMediaId,
                            ContinueOnFailure = parameters.ContinueOnFailure,
                            Issues = parameters.Issues,
                            SessionCache = parameters.SessionCache
                        },
                        cancellationToken);

                    if (mediaKey.HasValue)
                    {
                        var localPath = ResolveMediaPath(mediaKey.Value);
                        if (!string.IsNullOrWhiteSpace(localPath))
                        {
                            replacements[url] = localPath;
                            localizedCount++;
                        }
                    }
                }

                foreach (var kvp in replacements)
                {
                    workingHtml = workingHtml.Replace(kvp.Key, kvp.Value, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        var sanitizer = CreateHtmlSanitizer();
        var sanitized = sanitizer.Sanitize(workingHtml);
        return (sanitized, localizedCount);
    }

    public string? ResolveMediaPublicUrl(string? imageReference, string? websiteBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(imageReference))
        {
            return null;
        }

        var trimmed = imageReference.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        string? path = null;
        if (Guid.TryParse(trimmed, out var mediaKey))
        {
            path = ResolveMediaPath(mediaKey);
        }
        else if (trimmed.StartsWith('/'))
        {
            path = trimmed;
        }
        else
        {
            return trimmed;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(websiteBaseUrl) &&
            Uri.TryCreate(websiteBaseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) &&
            Uri.TryCreate(baseUri, path.TrimStart('/'), out var combined))
        {
            return combined.ToString();
        }

        return path;
    }

    private string? ResolveMediaPath(Guid mediaKey)
    {
        var media = mediaService.GetById(mediaKey);
        if (media == null)
        {
            return null;
        }

        if (media.TryGetMediaPath(ImagePropertyAlias, mediaUrlGenerators, out var mediaPath) &&
            !string.IsNullOrWhiteSpace(mediaPath))
        {
            return mediaPath;
        }

        return null;
    }

    private int EnsureChildFolder(int parentId, string name, Dictionary<string, int> folderCache)
    {
        var cacheKey = $"{parentId}:{name}";
        if (folderCache.TryGetValue(cacheKey, out var cachedId))
        {
            return cachedId;
        }

        const int pageSize = 500;
        long total;
        var pageIndex = 0L;

        do
        {
            var children = mediaService.GetPagedChildren(parentId, pageIndex, pageSize, out total);
            var existing = children.FirstOrDefault(m =>
                m.ContentType.Alias == FolderMediaTypeAlias &&
                string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                folderCache[cacheKey] = existing.Id;
                return existing.Id;
            }

            pageIndex++;
        } while (pageIndex * pageSize < total);

        var created = mediaService.CreateMediaWithIdentity(name, parentId, FolderMediaTypeAlias);
        folderCache[cacheKey] = created.Id;
        return created.Id;
    }

    private IMedia? FindExistingChildMedia(int parentMediaId, string mediaName, string? earlierMediaName)
    {
        const int pageSize = 500;
        long total;
        var pageIndex = 0L;
        IMedia? earlierMedia = null;

        do
        {
            var children = mediaService.GetPagedChildren(parentMediaId, pageIndex, pageSize, out total);
            foreach (var media in children.Where(m => m.ContentType.Alias == ImageMediaTypeAlias))
            {
                if (string.Equals(media.Name, mediaName, StringComparison.OrdinalIgnoreCase))
                {
                    return media;
                }

                if (earlierMediaName != null && string.Equals(media.Name, earlierMediaName, StringComparison.OrdinalIgnoreCase))
                {
                    earlierMedia ??= media;
                }
            }

            pageIndex++;
        } while (pageIndex * pageSize < total);

        return earlierMedia;
    }

    /// <summary>
    /// True when an earlier import downloaded this media file from the given address. The stored file name ends with a hash
    /// of the address, so a file that is imported again does not look like it has new pictures.
    /// </summary>
    internal static bool IsImportedFrom(string? mediaUrl, string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl) ||
            !Uri.TryCreate(sourceUrl?.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(mediaUrl.Split('?')[0]);
        return HasHashOf(BuildDeterministicMediaName(uri)) || HasHashOf(GetEarlierMediaName(uri));

        bool HasHashOf(string? name) =>
            name != null && fileName.EndsWith(name[name.LastIndexOf('-')..], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The name differs for each picture, also when only the query tells them apart (<c>image.php?id=1</c>). Signatures and
    /// tracking values do not count: they change with every export.
    /// </summary>
    internal static string BuildDeterministicMediaName(Uri uri)
    {
        var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var isAzureSignature = parameters.Any(p => GetParameterName(p).Equals("sig", StringComparison.OrdinalIgnoreCase));
        var query = string.Join('&', parameters.Where(p => !IsTemporaryParameter(GetParameterName(p), isAzureSignature)));
        return BuildMediaName(uri, $"{uri.Host.ToLowerInvariant()}{uri.AbsolutePath}{(query.Length > 0 ? $"?{query}" : string.Empty)}");
    }

    /// <summary>
    /// The name that earlier releases gave this picture, or <c>null</c> when they gave other pictures the same one.
    /// </summary>
    private static string? GetEarlierMediaName(Uri uri) =>
        string.IsNullOrEmpty(uri.Query) || ImageExtensions.Contains(Path.GetExtension(uri.AbsolutePath))
            ? BuildMediaName(uri, uri.AbsolutePath.ToLowerInvariant())
            : null;

    private static string GetParameterName(string parameter) => parameter.Split('=', 2)[0];

    private static bool IsTemporaryParameter(string name, bool isAzureSignature) =>
        TemporaryParameterPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
        TemporaryParameters.Contains(name) ||
        (isAzureSignature && AzureSignatureParameters.Contains(name));

    private static string BuildMediaName(Uri uri, string identity)
    {
        var rawFileName = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        var safeStem = UnsafeFileNameCharsRegex().Replace(rawFileName ?? string.Empty, "-").Trim('-', '.');
        if (safeStem.Length > 48)
        {
            safeStem = safeStem[..48].TrimEnd('-');
        }

        if (string.IsNullOrWhiteSpace(safeStem))
        {
            safeStem = "image";
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..8].ToLowerInvariant();
        return $"{safeStem}-{hash}";
    }

    private static string SanitizeFolderName(string handle)
    {
        var safe = UnsafeFileNameCharsRegex().Replace(handle.Trim(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(safe) ? "imported" : safe[..Math.Min(safe.Length, 80)];
    }

    private static void TrySetAltTextProperty(IMedia media, string altText)
    {
        if (media.HasProperty("altText"))
        {
            media.SetValue("altText", altText);
        }
        else if (media.HasProperty("umbracoAltText"))
        {
            media.SetValue("umbracoAltText", altText);
        }
    }

    private async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        CancellationToken cancellationToken)
    {
        var maxRedirects = Math.Max(0, _settings.MaxImageRedirects);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { initialUri.AbsoluteUri };
        var currentUri = initialUri;

        for (var hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

            var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
            {
                return response;
            }

            if (hop >= maxRedirects)
            {
                response.Dispose();
                throw new InvalidOperationException($"Image download exceeded max redirects ({maxRedirects}).");
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location == null)
            {
                throw new InvalidOperationException("Redirect response missing Location header.");
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!UrlSecurityValidator.TryValidatePublicHttpUrl(nextUri.ToString(), requireHttps: false, out var safeNext, out var err) || safeNext == null)
            {
                throw new InvalidOperationException($"Redirect target rejected: {err}");
            }

            if (!visited.Add(safeNext.AbsoluteUri))
            {
                throw new InvalidOperationException("Image download encountered a redirect loop.");
            }

            currentUri = safeNext;
        }
    }

    private static async Task<byte[]?> ReadWithLimitAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        await using var ms = new MemoryStream();
        var buffer = new byte[65536];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            await ms.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return ms.ToArray();
    }

    private static bool TryDetectImageExtension(byte[] bytes, out string extension)
    {
        extension = ".jpg";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            extension = ".jpg";
            return true;
        }

        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            extension = ".png";
            return true;
        }

        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
        {
            extension = ".gif";
            return true;
        }

        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            extension = ".webp";
            return true;
        }

        if (bytes.Length >= 12 &&
            bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70 &&
            bytes[8] == 0x61 && bytes[9] == 0x76 && bytes[10] == 0x69 && bytes[11] == 0x66)
        {
            extension = ".avif";
            return true;
        }

        return false;
    }

    private static HtmlSanitizer CreateHtmlSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedAttributes.Add("class");
        sanitizer.AllowedAttributes.Add("loading");
        sanitizer.AllowedAttributes.Add("width");
        sanitizer.AllowedAttributes.Add("height");
        sanitizer.AllowedSchemes.Add("https");
        sanitizer.AllowedSchemes.Add("http");
        sanitizer.AllowedSchemes.Add("mailto");
        return sanitizer;
    }

    private void AddImageIssue(
        Guid runId,
        string handle,
        int? rowNumber,
        string field,
        string code,
        string message,
        bool continueOnFailure,
        List<DataSyncIssue> issues)
    {
        issues.Add(issueFactory.Create(
            runId,
            continueOnFailure ? DataSyncIssueSeverity.Warning : DataSyncIssueSeverity.Error,
            DataSyncStage.Images,
            code,
            message,
            rowNumber,
            handle,
            field: field));
    }
}
