using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.DataSync.Adapters;

public class ShopifyAdminApiSourceAdapter(
    IHttpClientFactory httpClientFactory,
    ILogger<ShopifyAdminApiSourceAdapter> logger) : ShopifyCsvSourceAdapter
{
    public new const string AdapterAlias = "shopify-admin-api";
    public const string HttpClientName = "ShopifyAdminApi";
    private const string ApiVersion = "2025-10";
    internal const int MaxGraphQlResponseBytes = 10 * 1024 * 1024; // 10 MB per GraphQL page
    internal const int MaxPaginationPages = 2000;

    private static readonly JsonSerializerOptions FulfillmentsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    // Records are matched on these columns
    private static readonly HashSet<string> IdentityHeaders = ["Handle", "Variant SKU", "SKU", "Location", "Customer ID", "Email"];

    // Nullable fields that Shopify can refuse without the pull losing its meaning
    private static readonly HashSet<string> OptionalFields =
    [
        "unitCost", "inventoryQuantity", "harmonizedSystemCode", "countryCodeOfOrigin",
        "firstName", "lastName", "phone", "note", "defaultAddress", "emailMarketingConsent", "smsMarketingConsent"
    ];

    public override string Alias => AdapterAlias;
    public override string DisplayName => "Shopify Admin GraphQL API";
    public override string Description => "Connect directly to a Shopify store using a read-only Admin API token to pull Products, Inventory, Customers (all addresses), Orders (including tracking numbers & carriers), and Shipping Profiles/Zones/Rates into the staged workbench.";
    public override bool SupportsApiPull => true;
    public override bool SupportsExport => false;

    public override bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        // API adapter is selected explicitly via API pull, not CSV upload auto-detection
        detectedEntityType = null;
        confidence = 0;
        return false;
    }

    public override async Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.StoreDomain))
        {
            throw new InvalidOperationException("Shopify store domain is required (e.g. your-store.myshopify.com).");
        }

        if (string.IsNullOrWhiteSpace(request.AccessToken))
        {
            throw new InvalidOperationException("Shopify Admin API access token is required.");
        }

        var endpoint = BuildValidatedEndpoint(request.StoreDomain);
        var maxItems = request.MaxItems is > 0 ? request.MaxItems.Value : int.MaxValue;

        return request.EntityType switch
        {
            DataSyncEntityType.Products => await PullProductsAsync(endpoint, request.AccessToken, request.IncludeArchived, maxItems, cancellationToken),
            DataSyncEntityType.Inventory => await PullInventoryAsync(endpoint, request.AccessToken, maxItems, cancellationToken),
            DataSyncEntityType.Customers => await PullCustomersAsync(endpoint, request.AccessToken, maxItems, cancellationToken),
            DataSyncEntityType.Orders => await PullOrdersAsync(endpoint, request.AccessToken, maxItems, cancellationToken),
            DataSyncEntityType.Shipping => await PullShippingProfilesAsync(endpoint, request.AccessToken, maxItems, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported entity type '{request.EntityType}'.")
        };
    }

    internal static Uri BuildValidatedEndpoint(string rawDomain)
    {
        var domain = rawDomain.Trim();
        if (domain.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            domain = domain["https://".Length..];
        }
        else if (domain.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            domain = domain["http://".Length..];
        }

        var slashIdx = domain.IndexOf('/');
        if (slashIdx >= 0)
        {
            domain = domain[..slashIdx];
        }

        if (string.IsNullOrWhiteSpace(domain) ||
            domain.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            domain.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            domain.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            domain.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Invalid Shopify store domain: loopback and local hostnames are not allowed.");
        }

        if (!domain.Contains('.'))
        {
            domain += ".myshopify.com";
        }

        // Pin outbound Shopify Admin API traffic strictly to *.myshopify.com subdomains (single store label)
        const string shopifySuffix = ".myshopify.com";
        if (!domain.EndsWith(shopifySuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Invalid Shopify store domain: must be a '*.myshopify.com' domain (e.g. your-store.myshopify.com).");
        }

        var storeLabel = domain[..^shopifySuffix.Length];
        if (string.IsNullOrWhiteSpace(storeLabel) ||
            storeLabel.Contains('.') ||
            storeLabel.StartsWith('-') ||
            storeLabel.EndsWith('-') ||
            !storeLabel.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new InvalidOperationException("Invalid Shopify store domain: must be a single valid '*.myshopify.com' store subdomain.");
        }

        var url = $"https://{domain}/admin/api/{ApiVersion}/graphql.json";
        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(url, requireHttps: true, out var uri, out var error) || uri == null)
        {
            throw new InvalidOperationException($"Invalid Shopify store domain: {error}");
        }

        return uri;
    }

    /// <summary>
    /// Returns the denied fields when Shopify refused only fields that an import can do without, or null for any other error.
    /// </summary>
    private static string? GetDeniedOptionalFields(JsonElement root, JsonElement errors)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var fields = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind != JsonValueKind.Object ||
                !error.TryGetProperty("extensions", out var extensions) ||
                GetStr(extensions, "code") != "ACCESS_DENIED" ||
                !HasArray(error, "path") ||
                error.GetProperty("path").EnumerateArray().LastOrDefault() is not { ValueKind: JsonValueKind.String } field ||
                !OptionalFields.Contains(field.GetString()!))
            {
                return null;
            }

            fields.Add(field.GetString()!);
        }

        return string.Join(", ", fields);
    }

    private async Task<JsonDocument> ExecuteGraphQlAsync(
        Uri endpoint,
        string accessToken,
        string query,
        object? variables,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var payload = JsonSerializer.Serialize(new { query, variables });

        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Shopify-Access-Token", accessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await ReadBoundedResponseStringAsync(resp, MaxGraphQlResponseBytes, cancellationToken);

            var statusCode = (int)resp.StatusCode;
            if ((statusCode == 429 || statusCode is 502 or 503 or 504) && attempt < 3)
            {
                var retryDelay = ResolveRetryAfterDelay(resp, attempt);
                await Task.Delay(retryDelay, cancellationToken);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Shopify Admin API returned HTTP {statusCode}. Verify the store domain and Admin API token scopes.");
            }

            var doc = JsonDocument.Parse(body);

            // Check GraphQL-level errors across ALL error entries (not only errors[0])
            if (doc.RootElement.TryGetProperty("errors", out var errorsEl) &&
                errorsEl.ValueKind == JsonValueKind.Array &&
                errorsEl.GetArrayLength() > 0)
            {
                var firstMsg = "Unknown GraphQL error";
                var isThrottled = false;
                var idx = 0;
                foreach (var err in errorsEl.EnumerateArray())
                {
                    if (err.ValueKind != JsonValueKind.Object)
                    {
                        idx++;
                        continue;
                    }

                    var msg = err.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                        ? msgEl.GetString()
                        : null;
                    if (idx == 0 && !string.IsNullOrWhiteSpace(msg))
                    {
                        firstMsg = msg;
                    }

                    if (msg?.Contains("Throttled", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        isThrottled = true;
                    }

                    if (err.TryGetProperty("extensions", out var errExt) &&
                        errExt.ValueKind == JsonValueKind.Object &&
                        errExt.TryGetProperty("code", out var codeEl) &&
                        codeEl.ValueKind == JsonValueKind.String &&
                        string.Equals(codeEl.GetString(), "THROTTLED", StringComparison.OrdinalIgnoreCase))
                    {
                        isThrottled = true;
                    }

                    idx++;
                }

                if (isThrottled && attempt < 3)
                {
                    var throttleWait = ResolveThrottleDelay(doc.RootElement, attempt);
                    doc.Dispose();
                    await Task.Delay(throttleWait, cancellationToken);
                    continue;
                }

                if (GetDeniedOptionalFields(doc.RootElement, errorsEl) is { } deniedFields)
                {
                    logger.LogWarning("The Shopify token has no permission for {Fields}. These columns are left out of the import", deniedFields);
                    return doc;
                }

                doc.Dispose();
                throw new InvalidOperationException($"Shopify GraphQL error: {firstMsg}");
            }

            // Respect GraphQL leaky-bucket cost throttle
            if (doc.RootElement.TryGetProperty("extensions", out var ext) &&
                ext.ValueKind == JsonValueKind.Object &&
                ext.TryGetProperty("cost", out var cost) &&
                cost.ValueKind == JsonValueKind.Object &&
                cost.TryGetProperty("throttleStatus", out var throttle) &&
                throttle.ValueKind == JsonValueKind.Object &&
                throttle.TryGetProperty("currentlyAvailable", out var availEl) &&
                availEl.ValueKind == JsonValueKind.Number &&
                availEl.TryGetDouble(out var available) &&
                available < 150)
            {
                var restoreRate = throttle.TryGetProperty("restoreRate", out var rrEl) &&
                                  rrEl.ValueKind == JsonValueKind.Number &&
                                  rrEl.TryGetDouble(out var rr) && rr > 0
                    ? rr
                    : 50d;
                var neededMs = Math.Clamp((int)Math.Ceiling(((200d - available) / restoreRate) * 1000d), 500, 5000);
                logger.LogDebug("Shopify GraphQL throttle low ({Available}), pausing {DelayMs}ms", available, neededMs);
                await Task.Delay(TimeSpan.FromMilliseconds(neededMs), cancellationToken);
            }

            return doc;
        }

        throw new InvalidOperationException("Shopify Admin API request was throttled after retries.");
    }

    private async Task<DataSyncTableDocument> PullProductsAsync(
        Uri endpoint,
        string accessToken,
        bool includeArchived,
        int maxItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($cursor: String, $queryFilter: String) {
              products(first: 50, after: $cursor, query: $queryFilter) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id
                  handle
                  title
                  descriptionHtml
                  vendor
                  productType
                  status
                  tags
                  seo { title description }
                  collections(first: 10) {
                    pageInfo { hasNextPage endCursor }
                    nodes { title }
                  }
                  options(first: 3) { name }
                  media(first: 30) {
                    pageInfo { hasNextPage endCursor }
                    nodes {
                      ... on MediaImage {
                        alt
                        image { url }
                      }
                    }
                  }
                  variants(first: 100) {
                    pageInfo { hasNextPage endCursor }
                    nodes {
                      sku
                      barcode
                      price
                      compareAtPrice
                      taxable
                      inventoryQuantity
                      image { url }
                      selectedOptions { name value }
                      inventoryItem {
                        tracked
                        requiresShipping
                        harmonizedSystemCode
                        unitCost { amount }
                        measurement {
                          weight { value unit }
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        string[] headers =
        [
            "Handle", "Title", "Body (HTML)", "Vendor", "Type", "Collection", "Tags",
            "Published", "Status",
            "Option1 Name", "Option1 Value", "Option2 Name", "Option2 Value", "Option3 Name", "Option3 Value",
            "Variant SKU", "Variant Barcode", "Variant Price", "Variant Compare At Price", "Cost per item",
            "Variant Taxable", "Variant Inventory Tracker", "Variant Inventory Qty",
            "Variant Requires Shipping", "Variant Grams", "Variant Weight Unit", "HS Code",
            "Image Src", "Image Position", "Image Alt Text", "Variant Image",
            "SEO Title", "SEO Description"
        ];

        var rows = new List<DataSyncTableRow>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;
        var fetched = 0;
        var rowNum = 2;
        var queryFilter = includeArchived ? null : "status:active OR status:draft";

        while (fetched < maxItems)
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { cursor, queryFilter }, cancellationToken);
            var productsEl = doc.RootElement.GetProperty("data").GetProperty("products");
            var nodes = productsEl.GetProperty("nodes");
            var pageNodeCount = 0;

            foreach (var product in nodes.EnumerateArray())
            {
                pageNodeCount++;
                if (fetched >= maxItems)
                {
                    break;
                }

                fetched++;
                var productGid = GetStr(product, "id");
                var handle = GetStr(product, "handle") ?? string.Empty;
                var title = GetStr(product, "title") ?? string.Empty;
                var bodyHtml = GetStr(product, "descriptionHtml") ?? string.Empty;
                var vendor = GetStr(product, "vendor") ?? string.Empty;
                var productType = GetStr(product, "productType") ?? string.Empty;
                var statusRaw = GetStr(product, "status") ?? "ACTIVE";
                var status = statusRaw.ToLowerInvariant();
                var published = status == "active" ? "true" : "false";
                var tags = HasArray(product, "tags") ? JoinStringArray(product, "tags") : null;
                var seoTitle = product.TryGetProperty("seo", out var seoEl) && seoEl.ValueKind == JsonValueKind.Object ? GetStr(seoEl, "title") : null;
                var seoDesc = seoEl.ValueKind == JsonValueKind.Object ? GetStr(seoEl, "description") : null;

                var collections = new List<string>();
                if (product.TryGetProperty("collections", out var colEl) &&
                    colEl.TryGetProperty("nodes", out var colNodes))
                {
                    var initialColCount = AppendCollectionTitles(colNodes, collections);
                    if (!string.IsNullOrWhiteSpace(productGid) && HasMorePages(colEl, out var colCursor) && initialColCount > 0)
                    {
                        await FetchRemainingProductCollectionsAsync(
                            endpoint, accessToken, productGid, colCursor!, collections, cancellationToken);
                    }
                }

                var mediaList = new List<(string Url, string? Alt)>();
                if (product.TryGetProperty("media", out var mediaEl) &&
                    mediaEl.TryGetProperty("nodes", out var mediaNodes))
                {
                    var initialMediaCount = AppendMediaEntries(mediaNodes, mediaList);
                    if (!string.IsNullOrWhiteSpace(productGid) && HasMorePages(mediaEl, out var mediaCursor) && initialMediaCount > 0)
                    {
                        await FetchRemainingProductMediaAsync(
                            endpoint, accessToken, productGid, mediaCursor!, mediaList, cancellationToken);
                    }
                }

                var variants = new List<ShopifyProductVariantSnapshot>();
                if (product.TryGetProperty("variants", out var variantsEl) &&
                    variantsEl.TryGetProperty("nodes", out var variantNodes))
                {
                    var initialVariantCount = AppendVariantSnapshots(variantNodes, variants);
                    if (!string.IsNullOrWhiteSpace(productGid) && HasMorePages(variantsEl, out var variantCursor) && initialVariantCount > 0)
                    {
                        await FetchRemainingProductVariantsAsync(
                            endpoint, accessToken, productGid, variantCursor!, variants, cancellationToken);
                    }
                }

                var rowCount = Math.Max(variants.Count, mediaList.Count);
                if (rowCount == 0)
                {
                    rowCount = 1;
                }

                for (var i = 0; i < rowCount; i++)
                {
                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Handle"] = handle
                    };

                    if (i == 0)
                    {
                        values["Title"] = title;
                        values["Body (HTML)"] = bodyHtml;
                        values["Vendor"] = vendor;
                        values["Type"] = productType;
                        values["Collection"] = string.Join(", ", collections.Distinct(StringComparer.OrdinalIgnoreCase));
                        values["Tags"] = tags;
                        values["Published"] = published;
                        values["Status"] = status;
                        values["SEO Title"] = seoTitle;
                        values["SEO Description"] = seoDesc;
                    }

                    if (i < variants.Count)
                    {
                        var v = variants[i];
                        for (var o = 0; o < Math.Min(3, v.SelectedOptions.Count); o++)
                        {
                            if (i == 0)
                            {
                                values[$"Option{o + 1} Name"] = v.SelectedOptions[o].Name;
                            }

                            values[$"Option{o + 1} Value"] = v.SelectedOptions[o].Value;
                        }

                        values["Variant SKU"] = v.Sku;
                        values["Variant Barcode"] = v.Barcode;
                        values["Variant Price"] = v.Price;
                        values["Variant Compare At Price"] = v.CompareAtPrice;
                        values["Variant Taxable"] = v.Taxable;
                        values["Variant Inventory Qty"] = v.InventoryQty;
                        if (v.VariantImage != null)
                        {
                            values["Variant Image"] = v.VariantImage;
                        }

                        if (v.HasInventoryItem)
                        {
                            values["Variant Inventory Tracker"] = v.InventoryTracker;
                            values["Variant Requires Shipping"] = v.RequiresShipping;
                            values["HS Code"] = v.HsCode;
                            if (v.CostPerItem != null)
                            {
                                values["Cost per item"] = v.CostPerItem;
                            }

                            if (v.Grams != null)
                            {
                                values["Variant Grams"] = v.Grams;
                                values["Variant Weight Unit"] = "g";
                            }
                        }
                    }

                    if (i < mediaList.Count)
                    {
                        values["Image Src"] = mediaList[i].Url;
                        values["Image Position"] = (i + 1).ToString(CultureInfo.InvariantCulture);
                        values["Image Alt Text"] = mediaList[i].Alt;
                    }

                    rows.Add(new DataSyncTableRow(rowNum++, values));
                }
            }

            if (!TryAdvanceCursor(productsEl, pageNodeCount, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }

        return BuildApiDocumentWithoutUnknownColumns(headers, rows);
    }

    private async Task FetchRemainingProductCollectionsAsync(
        Uri endpoint,
        string accessToken,
        string productGid,
        string startCursor,
        List<string> collections,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              product(id: $id) {
                collections(first: 50, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes { title }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = productGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("product", out var prodEl) ||
                prodEl.ValueKind != JsonValueKind.Object ||
                !prodEl.TryGetProperty("collections", out var colEl) ||
                !colEl.TryGetProperty("nodes", out var colNodes))
            {
                break;
            }

            var count = AppendCollectionTitles(colNodes, collections);
            if (!TryAdvanceCursor(colEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private async Task FetchRemainingProductMediaAsync(
        Uri endpoint,
        string accessToken,
        string productGid,
        string startCursor,
        List<(string Url, string? Alt)> mediaList,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              product(id: $id) {
                media(first: 50, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    ... on MediaImage {
                      alt
                      image { url }
                    }
                  }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = productGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("product", out var prodEl) ||
                prodEl.ValueKind != JsonValueKind.Object ||
                !prodEl.TryGetProperty("media", out var mediaEl) ||
                !mediaEl.TryGetProperty("nodes", out var mediaNodes))
            {
                break;
            }

            var count = AppendMediaEntries(mediaNodes, mediaList);
            if (!TryAdvanceCursor(mediaEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private async Task FetchRemainingProductVariantsAsync(
        Uri endpoint,
        string accessToken,
        string productGid,
        string startCursor,
        List<ShopifyProductVariantSnapshot> variants,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              product(id: $id) {
                variants(first: 100, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    sku
                    barcode
                    price
                    compareAtPrice
                    taxable
                    inventoryQuantity
                    image { url }
                    selectedOptions { name value }
                    inventoryItem {
                      tracked
                      requiresShipping
                      harmonizedSystemCode
                      unitCost { amount }
                      measurement {
                        weight { value unit }
                      }
                    }
                  }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = productGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("product", out var prodEl) ||
                prodEl.ValueKind != JsonValueKind.Object ||
                !prodEl.TryGetProperty("variants", out var variantsEl) ||
                !variantsEl.TryGetProperty("nodes", out var variantNodes))
            {
                break;
            }

            var count = AppendVariantSnapshots(variantNodes, variants);
            if (!TryAdvanceCursor(variantsEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private static int AppendCollectionTitles(JsonElement nodesEl, List<string> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var c in nodesEl.EnumerateArray())
        {
            count++;
            var colTitle = GetStr(c, "title");
            if (!string.IsNullOrWhiteSpace(colTitle))
            {
                target.Add(colTitle);
            }
        }

        return count;
    }

    private static int AppendMediaEntries(JsonElement nodesEl, List<(string Url, string? Alt)> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var m in nodesEl.EnumerateArray())
        {
            count++;
            if (m.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.Object)
            {
                var imgUrl = GetStr(imgEl, "url");
                if (!string.IsNullOrWhiteSpace(imgUrl))
                {
                    target.Add((imgUrl, GetStr(m, "alt")));
                }
            }
        }

        return count;
    }

    private static int AppendVariantSnapshots(JsonElement nodesEl, List<ShopifyProductVariantSnapshot> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var v in nodesEl.EnumerateArray())
        {
            count++;
            var selectedOptions = new List<(string? Name, string? Value)>();
            if (v.TryGetProperty("selectedOptions", out var optEl) && optEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optEl.EnumerateArray())
                {
                    selectedOptions.Add((GetStr(opt, "name"), GetStr(opt, "value")));
                }
            }

            string? variantImage = null;
            if (v.TryGetProperty("image", out var vImgEl) && vImgEl.ValueKind == JsonValueKind.Object)
            {
                variantImage = GetStr(vImgEl, "url");
            }

            var hasInv = v.TryGetProperty("inventoryItem", out var invEl) && invEl.ValueKind == JsonValueKind.Object;
            string? inventoryTracker = null;
            string? requiresShipping = null;
            string? hsCode = null;
            string? costPerItem = null;
            string? grams = null;

            if (hasInv)
            {
                inventoryTracker = GetFlag(invEl, "tracked", "shopify", string.Empty);
                requiresShipping = GetFlag(invEl, "requiresShipping");
                hsCode = GetStr(invEl, "harmonizedSystemCode");

                if (invEl.TryGetProperty("unitCost", out var ucEl) && ucEl.ValueKind == JsonValueKind.Object)
                {
                    costPerItem = GetStr(ucEl, "amount");
                }

                if (invEl.TryGetProperty("measurement", out var mEl) &&
                    mEl.ValueKind == JsonValueKind.Object &&
                    mEl.TryGetProperty("weight", out var wEl) &&
                    wEl.ValueKind == JsonValueKind.Object)
                {
                    var wVal = TryGetJsonDecimal(wEl, "value", out var dec) ? dec : 0m;
                    var wUnit = GetStr(wEl, "unit") ?? "GRAMS";
                    grams = ConvertWeightToGrams(wVal, wUnit).ToString(CultureInfo.InvariantCulture);
                }
            }

            target.Add(new ShopifyProductVariantSnapshot(
                SelectedOptions: selectedOptions,
                Sku: GetStr(v, "sku"),
                Barcode: GetStr(v, "barcode"),
                Price: GetStr(v, "price"),
                CompareAtPrice: GetStr(v, "compareAtPrice"),
                Taxable: GetFlag(v, "taxable"),
                InventoryQty: TryGetJsonInt32(v, "inventoryQuantity", out var qty)
                    ? qty.ToString(CultureInfo.InvariantCulture)
                    : null,
                VariantImage: variantImage,
                HasInventoryItem: hasInv,
                InventoryTracker: inventoryTracker,
                RequiresShipping: requiresShipping,
                HsCode: hsCode,
                CostPerItem: costPerItem,
                Grams: grams));
        }

        return count;
    }

    private async Task<DataSyncTableDocument> PullInventoryAsync(
        Uri endpoint,
        string accessToken,
        int maxItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($cursor: String) {
              productVariants(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  sku
                  product { handle title }
                  selectedOptions { value }
                  inventoryItem {
                    id
                    harmonizedSystemCode
                    countryCodeOfOrigin
                    inventoryLevels(first: 10) {
                      pageInfo { hasNextPage endCursor }
                      nodes {
                        location { name }
                        quantities(names: ["available", "on_hand", "committed"]) { name quantity }
                      }
                    }
                  }
                }
              }
            }
            """;

        string[] headers =
        [
            "Handle", "Title", "Option1 Value", "Option2 Value", "Option3 Value",
            "SKU", "HS Code", "COO", "Location", "Available (not editable)", "On hand (current)", "Committed (not editable)"
        ];

        var rows = new List<DataSyncTableRow>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;
        var fetched = 0;
        var rowNum = 2;

        while (fetched < maxItems)
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { cursor }, cancellationToken);
            var variantsEl = doc.RootElement.GetProperty("data").GetProperty("productVariants");
            var pageNodeCount = 0;

            foreach (var v in variantsEl.GetProperty("nodes").EnumerateArray())
            {
                pageNodeCount++;
                if (fetched >= maxItems)
                {
                    break;
                }

                fetched++;
                var sku = GetStr(v, "sku");
                var prodEl = v.GetProperty("product");
                var handle = GetStr(prodEl, "handle");
                var title = GetStr(prodEl, "title");
                var opts = v.TryGetProperty("selectedOptions", out var optEl)
                    ? optEl.EnumerateArray().Select(o => GetStr(o, "value")).ToList()
                    : [];

                var invItem = v.GetProperty("inventoryItem");
                var invItemGid = GetStr(invItem, "id");
                var hsCode = GetStr(invItem, "harmonizedSystemCode");
                var coo = GetStr(invItem, "countryCodeOfOrigin");

                var levels = new List<ShopifyInventoryLevelSnapshot>();
                if (invItem.TryGetProperty("inventoryLevels", out var lvEl) &&
                    lvEl.TryGetProperty("nodes", out var lvNodes))
                {
                    var initialLevelCount = AppendInventoryLevels(lvNodes, levels);
                    if (!string.IsNullOrWhiteSpace(invItemGid) && HasMorePages(lvEl, out var levelCursor) && initialLevelCount > 0)
                    {
                        await FetchRemainingInventoryLevelsAsync(
                            endpoint, accessToken, invItemGid, levelCursor!, levels, cancellationToken);
                    }
                }

                foreach (var level in levels)
                {
                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Handle"] = handle,
                        ["Title"] = title,
                        ["Option1 Value"] = opts.Count > 0 ? opts[0] : null,
                        ["Option2 Value"] = opts.Count > 1 ? opts[1] : null,
                        ["Option3 Value"] = opts.Count > 2 ? opts[2] : null,
                        ["SKU"] = sku,
                        ["HS Code"] = hsCode,
                        ["COO"] = coo,
                        ["Location"] = level.LocationName,
                        ["Available (not editable)"] = level.Available?.ToString(CultureInfo.InvariantCulture),
                        ["On hand (current)"] = level.OnHand?.ToString(CultureInfo.InvariantCulture),
                        ["Committed (not editable)"] = level.Committed?.ToString(CultureInfo.InvariantCulture)
                    };

                    rows.Add(new DataSyncTableRow(rowNum++, values));
                }
            }

            if (!TryAdvanceCursor(variantsEl, pageNodeCount, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }

        return BuildApiDocumentWithoutUnknownColumns(headers, rows);
    }

    private async Task FetchRemainingInventoryLevelsAsync(
        Uri endpoint,
        string accessToken,
        string inventoryItemGid,
        string startCursor,
        List<ShopifyInventoryLevelSnapshot> levels,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              inventoryItem(id: $id) {
                inventoryLevels(first: 50, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    location { name }
                    quantities(names: ["available", "on_hand", "committed"]) { name quantity }
                  }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = inventoryItemGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("inventoryItem", out var invEl) ||
                invEl.ValueKind != JsonValueKind.Object ||
                !invEl.TryGetProperty("inventoryLevels", out var lvEl) ||
                !lvEl.TryGetProperty("nodes", out var lvNodes))
            {
                break;
            }

            var count = AppendInventoryLevels(lvNodes, levels);
            if (!TryAdvanceCursor(lvEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private static int AppendInventoryLevels(JsonElement nodesEl, List<ShopifyInventoryLevelSnapshot> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var level in nodesEl.EnumerateArray())
        {
            count++;
            var location = level.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object
                ? GetStr(locEl, "name")
                : null;
            var qtyMap = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
            if (level.TryGetProperty("quantities", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qArr.EnumerateArray())
                {
                    var qName = GetStr(q, "name");
                    if (!string.IsNullOrEmpty(qName) && q.TryGetProperty("quantity", out var qVal) && qVal.TryGetInt32(out var intVal))
                    {
                        qtyMap[qName] = intVal;
                    }
                }
            }

            target.Add(new ShopifyInventoryLevelSnapshot(
                LocationName: location,
                Available: qtyMap.GetValueOrDefault("available"),
                OnHand: qtyMap.GetValueOrDefault("on_hand"),
                Committed: qtyMap.GetValueOrDefault("committed")));
        }

        return count;
    }

    private async Task<DataSyncTableDocument> PullCustomersAsync(
        Uri endpoint,
        string accessToken,
        int maxItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($cursor: String) {
              customers(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id
                  firstName
                  lastName
                  email
                  phone
                  taxExempt
                  note
                  tags
                  emailMarketingConsent { marketingState }
                  smsMarketingConsent { marketingState }
                  defaultAddress {
                    company
                    address1
                    address2
                    city
                    provinceCode
                    countryCodeV2
                    zip
                    phone
                  }
                  addresses(first: 20) {
                    name
                    company
                    address1
                    address2
                    city
                    provinceCode
                    countryCodeV2
                    zip
                    phone
                  }
                }
              }
            }
            """;

        string[] headers =
        [
            "Customer ID", "First Name", "Last Name", "Email", "Phone",
            "Accepts Email Marketing", "Accepts SMS Marketing", "Tax Exempt", "Tags", "Note",
            "Default Address Company", "Default Address Address1", "Default Address Address2",
            "Default Address City", "Default Address Province Code", "Default Address Country Code",
            "Default Address Zip", "Default Address Phone", "Merchello:AdditionalAddressesJson"
        ];

        var rows = new List<DataSyncTableRow>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;
        var fetched = 0;
        var rowNum = 2;

        while (fetched < maxItems)
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { cursor }, cancellationToken);
            var customersEl = doc.RootElement.GetProperty("data").GetProperty("customers");
            var pageNodeCount = 0;

            foreach (var c in customersEl.GetProperty("nodes").EnumerateArray())
            {
                pageNodeCount++;
                if (fetched >= maxItems)
                {
                    break;
                }

                fetched++;

                var hasDefAddr = c.TryGetProperty("defaultAddress", out var defAddr) && defAddr.ValueKind == JsonValueKind.Object;

                string? additionalAddressesJson = null;
                if (c.TryGetProperty("addresses", out var addrsEl) && addrsEl.ValueKind == JsonValueKind.Array && addrsEl.GetArrayLength() > 1)
                {
                    additionalAddressesJson = addrsEl.GetRawText();
                }

                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Customer ID"] = ExtractNumericGid(GetStr(c, "id")),
                    ["First Name"] = GetStr(c, "firstName"),
                    ["Last Name"] = GetStr(c, "lastName"),
                    ["Email"] = GetStr(c, "email"),
                    ["Phone"] = GetStr(c, "phone"),
                    ["Accepts Email Marketing"] = GetConsent(c, "emailMarketingConsent"),
                    ["Accepts SMS Marketing"] = GetConsent(c, "smsMarketingConsent"),
                    ["Tax Exempt"] = GetFlag(c, "taxExempt", "yes", "no"),
                    ["Tags"] = HasArray(c, "tags") ? JoinStringArray(c, "tags") : null,
                    ["Note"] = GetStr(c, "note"),
                    ["Default Address Company"] = hasDefAddr ? GetStr(defAddr, "company") : null,
                    ["Default Address Address1"] = hasDefAddr ? GetStr(defAddr, "address1") : null,
                    ["Default Address Address2"] = hasDefAddr ? GetStr(defAddr, "address2") : null,
                    ["Default Address City"] = hasDefAddr ? GetStr(defAddr, "city") : null,
                    ["Default Address Province Code"] = hasDefAddr ? GetStr(defAddr, "provinceCode") : null,
                    ["Default Address Country Code"] = hasDefAddr ? GetStr(defAddr, "countryCodeV2") : null,
                    ["Default Address Zip"] = hasDefAddr ? GetStr(defAddr, "zip") : null,
                    ["Default Address Phone"] = hasDefAddr ? GetStr(defAddr, "phone") : null,
                    ["Merchello:AdditionalAddressesJson"] = additionalAddressesJson
                };

                rows.Add(new DataSyncTableRow(rowNum++, values));
            }

            if (!TryAdvanceCursor(customersEl, pageNodeCount, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }

        return BuildApiDocumentWithoutUnknownColumns(headers, rows);
    }

    private async Task<DataSyncTableDocument> PullOrdersAsync(
        Uri endpoint,
        string accessToken,
        int maxItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($cursor: String) {
              orders(first: 50, after: $cursor, sortKey: CREATED_AT) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id
                  name
                  email
                  phone
                  createdAt
                  cancelledAt
                  displayFinancialStatus
                  displayFulfillmentStatus
                  currencyCode
                  presentmentCurrencyCode
                  note
                  tags
                  sourceName
                  discountCodes
                  taxesIncluded
                  subtotalPriceSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalShippingPriceSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalTaxSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalDiscountsSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalPriceSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalRefundedSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  totalOutstandingSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  shippingLine { title }
                  billingAddress {
                    name company address1 address2 city provinceCode province countryCodeV2 zip phone
                  }
                  shippingAddress {
                    name company address1 address2 city provinceCode province countryCodeV2 zip phone
                  }
                  transactions(first: 50) {
                    gateway
                    kind
                    status
                    processedAt
                    authorizationCode
                  }
                  fulfillments(first: 250) {
                    id
                    createdAt
                    deliveredAt
                    status
                    displayStatus
                    trackingInfo(first: 20) {
                      number
                      company
                      url
                    }
                    fulfillmentLineItems(first: 100) {
                      pageInfo { hasNextPage endCursor }
                      nodes {
                        quantity
                        lineItem {
                          sku
                          name
                        }
                      }
                    }
                  }
                  lineItems(first: 100) {
                    pageInfo { hasNextPage endCursor }
                    nodes {
                      name
                      sku
                      quantity
                      taxable
                      requiresShipping
                      fulfillmentStatus
                      originalUnitPriceSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                      totalDiscountSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                    }
                  }
                }
              }
            }
            """;

        string[] headers =
        [
            "Name", "Id", "Email", "Phone", "Created at", "Financial Status", "Paid at",
            "Fulfillment Status", "Fulfilled at", "Cancelled at", "Source", "Currency",
            "Exchange Rate", "Shop Currency", "Shop Total",
            "Subtotal", "Shipping", "Taxes", "Taxes included", "Total", "Discount Code", "Discount Amount",
            "Refunded Amount", "Outstanding Balance", "Payment Method", "Payment Reference",
            "Shipping Method", "Tracking Number", "Tracking Company", "Tracking URL", "Merchello:FulfillmentsJson",
            "Lineitem quantity", "Lineitem name", "Lineitem price", "Lineitem sku",
            "Lineitem discount", "Lineitem taxable", "Lineitem requires shipping", "Lineitem fulfillment status",
            "Billing Name", "Billing Company", "Billing Address1", "Billing Address2", "Billing City",
            "Billing Province", "Billing Province Name", "Billing Country", "Billing Zip", "Billing Phone",
            "Shipping Name", "Shipping Company", "Shipping Address1", "Shipping Address2", "Shipping City",
            "Shipping Province", "Shipping Province Name", "Shipping Country", "Shipping Zip", "Shipping Phone",
            "Notes", "Tags"
        ];

        var rows = new List<DataSyncTableRow>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;
        var fetched = 0;
        var rowNum = 2;

        while (fetched < maxItems)
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { cursor }, cancellationToken);
            var ordersEl = doc.RootElement.GetProperty("data").GetProperty("orders");
            var pageNodeCount = 0;

            foreach (var o in ordersEl.GetProperty("nodes").EnumerateArray())
            {
                pageNodeCount++;
                if (fetched >= maxItems)
                {
                    break;
                }

                fetched++;
                var orderGid = GetStr(o, "id");
                var orderName = GetStr(o, "name") ?? string.Empty;

                var shopCurrency = (GetStr(o, "currencyCode") ?? GetMoneyCurrency(o, "totalPriceSet", preferPresentment: false))?.Trim().ToUpperInvariant();
                var presentmentCurrency = (GetStr(o, "presentmentCurrencyCode") ?? GetMoneyCurrency(o, "totalPriceSet", preferPresentment: true))?.Trim().ToUpperInvariant();
                var usePresentmentMoney = !string.IsNullOrWhiteSpace(presentmentCurrency) &&
                                          !string.IsNullOrWhiteSpace(shopCurrency) &&
                                          !string.Equals(presentmentCurrency, shopCurrency, StringComparison.OrdinalIgnoreCase);
                var effectiveCurrency = usePresentmentMoney
                    ? presentmentCurrency
                    : (presentmentCurrency ?? shopCurrency);

                var lineItems = new List<ShopifyOrderLineItemSnapshot>();
                if (o.TryGetProperty("lineItems", out var liEl) && liEl.TryGetProperty("nodes", out var liNodes))
                {
                    var initialLiCount = AppendOrderLineItems(liNodes, usePresentmentMoney, lineItems);
                    if (!string.IsNullOrWhiteSpace(orderGid) && HasMorePages(liEl, out var liCursor) && initialLiCount > 0)
                    {
                        await FetchRemainingOrderLineItemsAsync(
                            endpoint, accessToken, orderGid, liCursor!, usePresentmentMoney, lineItems, cancellationToken);
                    }
                }

                var transactions = o.TryGetProperty("transactions", out var txEl) && txEl.ValueKind == JsonValueKind.Array
                    ? txEl.EnumerateArray().ToList()
                    : [];
                var fulfillments = o.TryGetProperty("fulfillments", out var fulEl) && fulEl.ValueKind == JsonValueKind.Array
                    ? fulEl.EnumerateArray().ToList()
                    : [];

                var paidTx = transactions.FirstOrDefault(t =>
                    string.Equals(GetStr(t, "status"), "SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                    GetStr(t, "kind") is "SALE" or "CAPTURE");

                var fulfillmentEntries = new List<DataSyncFulfillmentEntry>();
                foreach (var f in fulfillments)
                {
                    var fulStatus = GetStr(f, "status");
                    if (fulStatus != null &&
                        (fulStatus.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                         fulStatus.Equals("ERROR", StringComparison.OrdinalIgnoreCase) ||
                         fulStatus.Equals("FAILURE", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var fulGid = GetStr(f, "id");
                    var fulExternalId = ExtractNumericGid(fulGid);
                    var fulCreatedAt = ParseDateTimeUtc(GetStr(f, "createdAt"));
                    var fulDeliveredAt = ParseDateTimeUtc(GetStr(f, "deliveredAt"));
                    var fulDisplayStatus = GetStr(f, "displayStatus") ?? fulStatus;

                    var fulItems = new List<DataSyncFulfillmentLineItem>();
                    if (f.TryGetProperty("fulfillmentLineItems", out var fliEl) &&
                        fliEl.TryGetProperty("nodes", out var fliNodes))
                    {
                        var initialFliCount = AppendFulfillmentLineItems(fliNodes, fulItems);
                        if (!string.IsNullOrWhiteSpace(fulGid) && HasMorePages(fliEl, out var fliCursor) && initialFliCount > 0)
                        {
                            await FetchRemainingFulfillmentLineItemsAsync(
                                endpoint, accessToken, fulGid, fliCursor!, fulItems, cancellationToken);
                        }
                    }

                    var trackingList = new List<(string? Number, string? Company, string? Url)>();
                    if (f.TryGetProperty("trackingInfo", out var tiEl) && tiEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ti in tiEl.EnumerateArray())
                        {
                            var num = GetStr(ti, "number");
                            var comp = GetStr(ti, "company");
                            var url = GetStr(ti, "url");
                            if (!string.IsNullOrWhiteSpace(num) || !string.IsNullOrWhiteSpace(comp) || !string.IsNullOrWhiteSpace(url))
                            {
                                trackingList.Add((num, comp, url));
                            }
                        }
                    }

                    if (trackingList.Count == 0)
                    {
                        fulfillmentEntries.Add(new DataSyncFulfillmentEntry
                        {
                            ExternalId = fulExternalId,
                            FulfilledAtUtc = fulCreatedAt,
                            DeliveredAtUtc = fulDeliveredAt,
                            Status = fulDisplayStatus,
                            Items = fulItems
                        });
                    }
                    else
                    {
                        for (var tIdx = 0; tIdx < trackingList.Count; tIdx++)
                        {
                            var track = trackingList[tIdx];
                            fulfillmentEntries.Add(new DataSyncFulfillmentEntry
                            {
                                ExternalId = trackingList.Count == 1 ? fulExternalId : $"{fulExternalId}:{tIdx + 1}",
                                FulfilledAtUtc = fulCreatedAt,
                                DeliveredAtUtc = fulDeliveredAt,
                                Status = fulDisplayStatus,
                                TrackingNumber = track.Number,
                                TrackingCompany = track.Company,
                                TrackingUrl = track.Url,
                                // Attach fulfillment line items to the primary parcel of this fulfillment so quantities are not duplicated across sibling tracking numbers.
                                Items = tIdx == 0 ? fulItems : []
                            });
                        }
                    }
                }

                var primaryFulfillment = fulfillmentEntries.FirstOrDefault();
                var trackingNumber = primaryFulfillment?.TrackingNumber;
                var trackingCompany = primaryFulfillment?.TrackingCompany;
                var trackingUrl = primaryFulfillment?.TrackingUrl;
                // Only use non-cancelled active fulfillments for Fulfilled at (never fall back to cancelled fulfillments[0])
                var fulfilledAt = primaryFulfillment?.FulfilledAtUtc?.ToString("O", CultureInfo.InvariantCulture);
                var fulfillmentsJson = fulfillmentEntries.Count > 0
                    ? JsonSerializer.Serialize(fulfillmentEntries, FulfillmentsJsonOptions)
                    : null;

                var shopTotalStr = TryGetExactMoney(o, "totalPriceSet", preferPresentment: false, out var _, out _)
                    ? GetExactMoneyAmount(o, "totalPriceSet", preferPresentment: false)
                    : null;
                var historicalFxRate = ComputeHistoricalExchangeRate(o, lineItems, usePresentmentMoney, shopCurrency, effectiveCurrency);

                var hasBilling = o.TryGetProperty("billingAddress", out var bill) && bill.ValueKind == JsonValueKind.Object;
                var hasShipping = o.TryGetProperty("shippingAddress", out var ship) && ship.ValueKind == JsonValueKind.Object;
                var count = Math.Max(1, lineItems.Count);

                for (var i = 0; i < count; i++)
                {
                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Name"] = orderName
                    };

                    if (i == 0)
                    {
                        values["Id"] = ExtractNumericGid(orderGid);
                        values["Email"] = GetStr(o, "email");
                        values["Phone"] = GetStr(o, "phone");
                        values["Created at"] = GetStr(o, "createdAt");
                        values["Financial Status"] = (GetStr(o, "displayFinancialStatus") ?? "pending").ToLowerInvariant();
                        values["Paid at"] = paidTx.ValueKind == JsonValueKind.Object ? GetStr(paidTx, "processedAt") : null;
                        values["Fulfillment Status"] = (GetStr(o, "displayFulfillmentStatus") ?? "unfulfilled").ToLowerInvariant();
                        values["Fulfilled at"] = fulfilledAt;
                        values["Cancelled at"] = GetStr(o, "cancelledAt");
                        values["Source"] = GetStr(o, "sourceName");
                        values["Currency"] = effectiveCurrency;
                        values["Exchange Rate"] = historicalFxRate?.ToString("0.########", CultureInfo.InvariantCulture);
                        values["Shop Currency"] = shopCurrency;
                        values["Shop Total"] = shopTotalStr;
                        values["Subtotal"] = GetMoneyAmount(o, "subtotalPriceSet", usePresentmentMoney);
                        values["Shipping"] = GetMoneyAmount(o, "totalShippingPriceSet", usePresentmentMoney);
                        values["Taxes"] = GetMoneyAmount(o, "totalTaxSet", usePresentmentMoney);
                        values["Taxes included"] = GetFlag(o, "taxesIncluded");
                        values["Total"] = GetMoneyAmount(o, "totalPriceSet", usePresentmentMoney);
                        values["Discount Code"] = JoinStringArray(o, "discountCodes");
                        values["Discount Amount"] = GetMoneyAmount(o, "totalDiscountsSet", usePresentmentMoney);
                        values["Refunded Amount"] = GetMoneyAmount(o, "totalRefundedSet", usePresentmentMoney);
                        values["Outstanding Balance"] = GetMoneyAmount(o, "totalOutstandingSet", usePresentmentMoney);
                        values["Payment Method"] = paidTx.ValueKind == JsonValueKind.Object ? GetStr(paidTx, "gateway") : null;
                        values["Payment Reference"] = paidTx.ValueKind == JsonValueKind.Object ? GetStr(paidTx, "authorizationCode") : null;
                        values["Shipping Method"] = o.TryGetProperty("shippingLine", out var slEl) && slEl.ValueKind == JsonValueKind.Object
                            ? GetStr(slEl, "title")
                            : null;
                        values["Tracking Number"] = trackingNumber;
                        values["Tracking Company"] = trackingCompany;
                        values["Tracking URL"] = trackingUrl;
                        values["Merchello:FulfillmentsJson"] = fulfillmentsJson;
                        values["Notes"] = GetStr(o, "note");
                        values["Tags"] = JoinStringArray(o, "tags");

                        if (hasBilling)
                        {
                            values["Billing Name"] = GetStr(bill, "name");
                            values["Billing Company"] = GetStr(bill, "company");
                            values["Billing Address1"] = GetStr(bill, "address1");
                            values["Billing Address2"] = GetStr(bill, "address2");
                            values["Billing City"] = GetStr(bill, "city");
                            values["Billing Province"] = GetStr(bill, "provinceCode");
                            values["Billing Province Name"] = GetStr(bill, "province");
                            values["Billing Country"] = GetStr(bill, "countryCodeV2");
                            values["Billing Zip"] = GetStr(bill, "zip");
                            values["Billing Phone"] = GetStr(bill, "phone");
                        }

                        if (hasShipping)
                        {
                            values["Shipping Name"] = GetStr(ship, "name");
                            values["Shipping Company"] = GetStr(ship, "company");
                            values["Shipping Address1"] = GetStr(ship, "address1");
                            values["Shipping Address2"] = GetStr(ship, "address2");
                            values["Shipping City"] = GetStr(ship, "city");
                            values["Shipping Province"] = GetStr(ship, "provinceCode");
                            values["Shipping Province Name"] = GetStr(ship, "province");
                            values["Shipping Country"] = GetStr(ship, "countryCodeV2");
                            values["Shipping Zip"] = GetStr(ship, "zip");
                            values["Shipping Phone"] = GetStr(ship, "phone");
                        }
                    }

                    if (i < lineItems.Count)
                    {
                        var li = lineItems[i];
                        values["Lineitem quantity"] = li.Quantity;
                        values["Lineitem name"] = li.Name;
                        values["Lineitem price"] = li.Price;
                        values["Lineitem sku"] = li.Sku;
                        values["Lineitem discount"] = li.Discount;
                        values["Lineitem taxable"] = li.Taxable;
                        values["Lineitem requires shipping"] = li.RequiresShipping;
                        values["Lineitem fulfillment status"] = li.FulfillmentStatus;
                    }

                    rows.Add(new DataSyncTableRow(rowNum++, values));
                }
            }

            if (!TryAdvanceCursor(ordersEl, pageNodeCount, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }

        return BuildApiDocument(headers, rows);
    }

    private async Task FetchRemainingOrderLineItemsAsync(
        Uri endpoint,
        string accessToken,
        string orderGid,
        string startCursor,
        bool usePresentmentMoney,
        List<ShopifyOrderLineItemSnapshot> lineItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              order(id: $id) {
                lineItems(first: 100, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    name
                    sku
                    quantity
                    taxable
                    requiresShipping
                    fulfillmentStatus
                    originalUnitPriceSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                    totalDiscountSet { shopMoney { amount currencyCode } presentmentMoney { amount currencyCode } }
                  }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = orderGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("order", out var orderEl) ||
                orderEl.ValueKind != JsonValueKind.Object ||
                !orderEl.TryGetProperty("lineItems", out var liEl) ||
                !liEl.TryGetProperty("nodes", out var liNodes))
            {
                break;
            }

            var count = AppendOrderLineItems(liNodes, usePresentmentMoney, lineItems);
            if (!TryAdvanceCursor(liEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private async Task FetchRemainingFulfillmentLineItemsAsync(
        Uri endpoint,
        string accessToken,
        string fulfillmentGid,
        string startCursor,
        List<DataSyncFulfillmentLineItem> items,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($id: ID!, $cursor: String) {
              fulfillment(id: $id) {
                fulfillmentLineItems(first: 100, after: $cursor) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    quantity
                    lineItem {
                      sku
                      name
                    }
                  }
                }
              }
            }
            """;

        string? cursor = startCursor;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal) { startCursor };
        var pageCount = 1;

        while (!string.IsNullOrWhiteSpace(cursor))
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { id = fulfillmentGid, cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("fulfillment", out var fulEl) ||
                fulEl.ValueKind != JsonValueKind.Object ||
                !fulEl.TryGetProperty("fulfillmentLineItems", out var fliEl) ||
                !fliEl.TryGetProperty("nodes", out var fliNodes))
            {
                break;
            }

            var count = AppendFulfillmentLineItems(fliNodes, items);
            if (!TryAdvanceCursor(fliEl, count, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }
    }

    private static int AppendOrderLineItems(
        JsonElement nodesEl,
        bool usePresentmentMoney,
        List<ShopifyOrderLineItemSnapshot> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var li in nodesEl.EnumerateArray())
        {
            count++;
            var qty = TryGetJsonInt32(li, "quantity", out var parsedQty)
                ? parsedQty.ToString(CultureInfo.InvariantCulture)
                : "1";
            var shopPrice = TryGetExactMoney(li, "originalUnitPriceSet", preferPresentment: false, out var shopAmt, out _) ? shopAmt : (decimal?)null;
            var presentmentPrice = TryGetExactMoney(li, "originalUnitPriceSet", preferPresentment: true, out var presAmt, out _) ? presAmt : (decimal?)null;

            target.Add(new ShopifyOrderLineItemSnapshot(
                Quantity: qty,
                Name: GetStr(li, "name"),
                Price: GetMoneyAmount(li, "originalUnitPriceSet", usePresentmentMoney),
                Sku: GetStr(li, "sku"),
                Discount: GetMoneyAmount(li, "totalDiscountSet", usePresentmentMoney),
                Taxable: li.TryGetProperty("taxable", out var txFlag) && txFlag.ValueKind == JsonValueKind.False ? "false" : "true",
                RequiresShipping: li.TryGetProperty("requiresShipping", out var rsFlag) && rsFlag.ValueKind == JsonValueKind.False ? "false" : "true",
                FulfillmentStatus: (GetStr(li, "fulfillmentStatus") ?? "unfulfilled").ToLowerInvariant(),
                ShopUnitPrice: shopPrice,
                PresentmentUnitPrice: presentmentPrice));
        }

        return count;
    }

    private static int AppendFulfillmentLineItems(JsonElement nodesEl, List<DataSyncFulfillmentLineItem> target)
    {
        var count = 0;
        if (nodesEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var node in nodesEl.EnumerateArray())
        {
            count++;
            var qty = TryGetJsonInt32(node, "quantity", out var parsed) ? Math.Max(1, parsed) : 1;
            string? sku = null;
            string? name = null;
            if (node.TryGetProperty("lineItem", out var liEl) && liEl.ValueKind == JsonValueKind.Object)
            {
                sku = GetStr(liEl, "sku");
                name = GetStr(liEl, "name");
            }

            if (!string.IsNullOrWhiteSpace(sku) || !string.IsNullOrWhiteSpace(name))
            {
                target.Add(new DataSyncFulfillmentLineItem
                {
                    Sku = sku,
                    Name = name,
                    Quantity = qty
                });
            }
        }

        return count;
    }

    private static decimal? ComputeHistoricalExchangeRate(
        JsonElement orderEl,
        List<ShopifyOrderLineItemSnapshot> lineItems,
        bool usePresentmentMoney,
        string? expectedShopCurrency,
        string? expectedPresentmentCurrency)
    {
        if (!usePresentmentMoney)
        {
            return 1m;
        }

        string[] moneyBagCandidates =
        [
            "totalPriceSet",
            "subtotalPriceSet",
            "totalShippingPriceSet",
            "totalTaxSet",
            "totalRefundedSet"
        ];

        foreach (var setName in moneyBagCandidates)
        {
            if (TryGetExactMoney(orderEl, setName, preferPresentment: false, out var shopAmt, out var shopCur) &&
                TryGetExactMoney(orderEl, setName, preferPresentment: true, out var presAmt, out var presCur) &&
                shopAmt > 0m && presAmt > 0m &&
                (string.IsNullOrWhiteSpace(expectedShopCurrency) || string.IsNullOrWhiteSpace(shopCur) ||
                 string.Equals(shopCur, expectedShopCurrency, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(expectedPresentmentCurrency) || string.IsNullOrWhiteSpace(presCur) ||
                 string.Equals(presCur, expectedPresentmentCurrency, StringComparison.OrdinalIgnoreCase)))
            {
                return Math.Round(shopAmt / presAmt, 8, MidpointRounding.AwayFromZero);
            }
        }

        foreach (var li in lineItems)
        {
            if (li.ShopUnitPrice is > 0m && li.PresentmentUnitPrice is > 0m)
            {
                return Math.Round(li.ShopUnitPrice.Value / li.PresentmentUnitPrice.Value, 8, MidpointRounding.AwayFromZero);
            }
        }

        return null;
    }

    private async Task<DataSyncTableDocument> PullShippingProfilesAsync(
        Uri endpoint,
        string accessToken,
        int maxItems,
        CancellationToken cancellationToken)
    {
        const string query = """
            query ($cursor: String) {
              deliveryProfiles(first: 25, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id
                  name
                  default
                  profileLocationGroups {
                    locationGroup {
                      id
                      locations(first: 25) {
                        nodes {
                          id
                          name
                        }
                      }
                    }
                    locationGroupZones(first: 50) {
                      nodes {
                        zone {
                          id
                          name
                          countries {
                            code {
                              countryCode
                              restOfWorld
                            }
                            provinces {
                              code
                              name
                            }
                          }
                        }
                        methodDefinitions(first: 50) {
                          nodes {
                            id
                            name
                            active
                            description
                            methodConditions {
                              field
                              operator
                              conditionCriteria {
                                __typename
                                ... on MoneyV2 {
                                  amount
                                  currencyCode
                                }
                                ... on Weight {
                                  unit
                                  value
                                }
                              }
                            }
                            rateProvider {
                              __typename
                              ... on DeliveryRateDefinition {
                                price {
                                  amount
                                  currencyCode
                                }
                              }
                              ... on DeliveryParticipant {
                                carrierService {
                                  name
                                }
                                fixedFee {
                                  amount
                                  currencyCode
                                }
                                percentageOfRateFee
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        string[] headers =
        [
            "Shipping Option", "Warehouse / Location", "Profile", "Zone", "Country Code", "State / Province Code",
            "Rate Type", "Rate", "Currency", "Rate Mode",
            "Min Order Value", "Max Order Value", "Min Weight (kg)", "Max Weight (kg)",
            "Min Quantity", "Max Quantity", "Min Delivery Days", "Max Delivery Days",
            "Next Day", "Enabled", "Provider", "Service Code", "Description"
        ];

        var rows = new List<DataSyncTableRow>();
        var rowNum = 2;
        var pulledMethods = 0;
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;

        while (pulledMethods < maxItems)
        {
            using var doc = await ExecuteGraphQlAsync(endpoint, accessToken, query, new { cursor }, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("deliveryProfiles", out var profilesEl) ||
                !profilesEl.TryGetProperty("nodes", out var nodesEl))
            {
                break;
            }

            var pageNodeCount = nodesEl.GetArrayLength();
            foreach (var profile in nodesEl.EnumerateArray())
            {
                if (pulledMethods >= maxItems)
                {
                    break;
                }

                var profileName = GetStr(profile, "name") ?? "General profile";
                if (!profile.TryGetProperty("profileLocationGroups", out var groupsEl) ||
                    groupsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var group in groupsEl.EnumerateArray())
                {
                    if (pulledMethods >= maxItems)
                    {
                        break;
                    }

                    // Resolve fulfilment location names attached to this location group
                    var locationNames = new List<string>();
                    if (group.TryGetProperty("locationGroup", out var lgEl) &&
                        lgEl.ValueKind == JsonValueKind.Object &&
                        lgEl.TryGetProperty("locations", out var locsEl) &&
                        locsEl.TryGetProperty("nodes", out var locNodes) &&
                        locNodes.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var loc in locNodes.EnumerateArray())
                        {
                            var locName = GetStr(loc, "name");
                            if (!string.IsNullOrWhiteSpace(locName))
                            {
                                locationNames.Add(locName.Trim());
                            }
                        }
                    }

                    if (locationNames.Count == 0)
                    {
                        locationNames.Add(string.Empty);
                    }

                    if (!group.TryGetProperty("locationGroupZones", out var lgzEl) ||
                        !lgzEl.TryGetProperty("nodes", out var zoneNodes) ||
                        zoneNodes.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var zoneList = zoneNodes.EnumerateArray().ToList();

                    // Count how many zones in this location group reference each country.
                    // If a country is split across multiple zones (e.g. Contiguous US vs AK/HI), emit state/province rows;
                    // otherwise emit a clean country-level row so checkout does not depend on province codes.
                    var countryZoneCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var lgz in zoneList)
                    {
                        if (!lgz.TryGetProperty("zone", out var zEl) ||
                            !zEl.TryGetProperty("countries", out var cArr) ||
                            cArr.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        var zoneCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var c in cArr.EnumerateArray())
                        {
                            if (c.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Object)
                            {
                                var cc = GetStr(codeEl, "countryCode");
                                if (!string.IsNullOrWhiteSpace(cc))
                                {
                                    zoneCountries.Add(cc.Trim().ToUpperInvariant());
                                }
                            }
                        }

                        foreach (var cc in zoneCountries)
                        {
                            countryZoneCounts[cc] = countryZoneCounts.GetValueOrDefault(cc) + 1;
                        }
                    }

                    foreach (var lgz in zoneList)
                    {
                        if (pulledMethods >= maxItems)
                        {
                            break;
                        }

                        var zoneName = string.Empty;
                        var destinations = new List<(string CountryCode, string RegionCode)>();

                        if (lgz.TryGetProperty("zone", out var zEl) && zEl.ValueKind == JsonValueKind.Object)
                        {
                            zoneName = GetStr(zEl, "name") ?? string.Empty;
                            if (zEl.TryGetProperty("countries", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var c in cArr.EnumerateArray())
                                {
                                    if (!c.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != JsonValueKind.Object)
                                    {
                                        continue;
                                    }

                                    var restOfWorld = codeEl.TryGetProperty("restOfWorld", out var rowEl) &&
                                                      rowEl.ValueKind == JsonValueKind.True;
                                    var countryCode = GetStr(codeEl, "countryCode")?.Trim().ToUpperInvariant();

                                    if (restOfWorld || string.IsNullOrWhiteSpace(countryCode))
                                    {
                                        destinations.Add(("*", string.Empty));
                                        continue;
                                    }

                                    var isSplitCountry = countryZoneCounts.GetValueOrDefault(countryCode) > 1;
                                    var provinces = new List<string>();
                                    if (isSplitCountry &&
                                        c.TryGetProperty("provinces", out var provArr) &&
                                        provArr.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var p in provArr.EnumerateArray())
                                        {
                                            var pCode = GetStr(p, "code");
                                            if (!string.IsNullOrWhiteSpace(pCode))
                                            {
                                                provinces.Add(pCode.Trim().ToUpperInvariant());
                                            }
                                        }
                                    }

                                    if (provinces.Count > 0)
                                    {
                                        foreach (var pCode in provinces)
                                        {
                                            destinations.Add((countryCode, pCode));
                                        }
                                    }
                                    else
                                    {
                                        destinations.Add((countryCode, string.Empty));
                                    }
                                }
                            }
                        }

                        if (destinations.Count == 0 ||
                            !lgz.TryGetProperty("methodDefinitions", out var mdEl) ||
                            !mdEl.TryGetProperty("nodes", out var methodNodes) ||
                            methodNodes.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var method in methodNodes.EnumerateArray())
                        {
                            if (pulledMethods >= maxItems)
                            {
                                break;
                            }

                            var optionName = GetStr(method, "name");
                            if (string.IsNullOrWhiteSpace(optionName))
                            {
                                continue;
                            }

                            pulledMethods++;
                            var isActive = !method.TryGetProperty("active", out var actEl) || actEl.ValueKind != JsonValueKind.False;
                            var description = GetStr(method, "description") ?? string.Empty;

                            // Parse rateProvider (DeliveryRateDefinition vs DeliveryParticipant)
                            var rateType = "flat";
                            var rateAmount = string.Empty;
                            var currencyCode = string.Empty;
                            var providerKey = "flat-rate";

                            if (method.TryGetProperty("rateProvider", out var rpEl) && rpEl.ValueKind == JsonValueKind.Object)
                            {
                                var rpType = GetStr(rpEl, "__typename");
                                if (string.Equals(rpType, "DeliveryParticipant", StringComparison.OrdinalIgnoreCase))
                                {
                                    rateType = "carrier_calculated";
                                    var carrierName = rpEl.TryGetProperty("carrierService", out var csEl) && csEl.ValueKind == JsonValueKind.Object
                                        ? GetStr(csEl, "name")
                                        : null;
                                    providerKey = !string.IsNullOrWhiteSpace(carrierName) ? carrierName : "carrier";
                                    if (string.IsNullOrWhiteSpace(description))
                                    {
                                        description = $"Carrier-calculated in Shopify ({providerKey}) — configure a live carrier provider in Merchello.";
                                    }
                                }
                                else if (rpEl.TryGetProperty("price", out var priceEl) && priceEl.ValueKind == JsonValueKind.Object)
                                {
                                    rateAmount = GetStr(priceEl, "amount") ?? "0.00";
                                    currencyCode = GetStr(priceEl, "currencyCode") ?? string.Empty;
                                }
                            }

                            // Parse methodConditions (TOTAL_PRICE / TOTAL_WEIGHT)
                            string minOrder = string.Empty;
                            string maxOrder = string.Empty;
                            string minWeight = string.Empty;
                            string maxWeight = string.Empty;

                            if (rateType != "carrier_calculated" &&
                                method.TryGetProperty("methodConditions", out var condArr) &&
                                condArr.ValueKind == JsonValueKind.Array &&
                                condArr.GetArrayLength() > 0)
                            {
                                foreach (var cond in condArr.EnumerateArray())
                                {
                                    var field = (GetStr(cond, "field") ?? string.Empty).ToUpperInvariant();
                                    var op = (GetStr(cond, "operator") ?? string.Empty).ToUpperInvariant();
                                    if (!cond.TryGetProperty("conditionCriteria", out var critEl) || critEl.ValueKind != JsonValueKind.Object)
                                    {
                                        continue;
                                    }

                                    if (field == "TOTAL_PRICE")
                                    {
                                        var amtStr = GetStr(critEl, "amount");
                                        if (decimal.TryParse(amtStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var amt))
                                        {
                                            rateType = "price_tier";
                                            if (op == "GREATER_THAN_OR_EQUAL_TO")
                                            {
                                                minOrder = amt.ToString("0.00", CultureInfo.InvariantCulture);
                                            }
                                            else if (op == "LESS_THAN_OR_EQUAL_TO")
                                            {
                                                // Shopify upper bounds are inclusive (e.g. <= 49.99); Merchello MaxOrderTotal is exclusive (< 50.00).
                                                maxOrder = (amt + 0.01m).ToString("0.00", CultureInfo.InvariantCulture);
                                            }
                                        }

                                        if (string.IsNullOrEmpty(currencyCode))
                                        {
                                            currencyCode = GetStr(critEl, "currencyCode") ?? string.Empty;
                                        }
                                    }
                                    else if (field == "TOTAL_WEIGHT")
                                    {
                                        if (critEl.TryGetProperty("value", out var valEl) && valEl.TryGetDecimal(out var weightVal))
                                        {
                                            var unit = GetStr(critEl, "unit") ?? "GRAMS";
                                            var kg = Math.Round(ConvertWeightToGrams(weightVal, unit) / 1000m, 4, MidpointRounding.AwayFromZero);
                                            rateType = "weight_tier";
                                            if (op == "GREATER_THAN_OR_EQUAL_TO")
                                            {
                                                minWeight = kg.ToString("0.###", CultureInfo.InvariantCulture);
                                            }
                                            else if (op == "LESS_THAN_OR_EQUAL_TO")
                                            {
                                                // Shopify upper bounds are inclusive; Merchello MaxWeightKg is exclusive (+1g avoids boundary gaps).
                                                maxWeight = (kg + 0.001m).ToString("0.###", CultureInfo.InvariantCulture);
                                            }
                                        }
                                    }
                                }

                                if (rateType == "price_tier" && string.IsNullOrEmpty(minOrder))
                                {
                                    minOrder = "0.00";
                                }

                                if (rateType == "weight_tier" && string.IsNullOrEmpty(minWeight))
                                {
                                    minWeight = "0";
                                }
                            }

                            var (daysFrom, daysTo, isNextDay) = ParseDeliveryEstimate(optionName, description);

                            foreach (var locName in locationNames)
                            {
                                foreach (var (destCountry, destRegion) in destinations)
                                {
                                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        ["Shipping Option"] = optionName.Trim(),
                                        ["Warehouse / Location"] = locName,
                                        ["Profile"] = profileName,
                                        ["Zone"] = zoneName,
                                        ["Country Code"] = destCountry,
                                        ["State / Province Code"] = destRegion,
                                        ["Rate Type"] = rateType,
                                        ["Rate"] = rateAmount,
                                        ["Currency"] = currencyCode,
                                        ["Rate Mode"] = "fixed",
                                        ["Min Order Value"] = minOrder,
                                        ["Max Order Value"] = maxOrder,
                                        ["Min Weight (kg)"] = minWeight,
                                        ["Max Weight (kg)"] = maxWeight,
                                        ["Min Quantity"] = string.Empty,
                                        ["Max Quantity"] = string.Empty,
                                        ["Min Delivery Days"] = daysFrom.ToString(CultureInfo.InvariantCulture),
                                        ["Max Delivery Days"] = daysTo.ToString(CultureInfo.InvariantCulture),
                                        ["Next Day"] = isNextDay ? "true" : "false",
                                        ["Enabled"] = isActive ? "true" : "false",
                                        ["Provider"] = providerKey,
                                        ["Service Code"] = string.Empty,
                                        ["Description"] = description
                                    };

                                    rows.Add(new DataSyncTableRow(rowNum++, values));
                                }
                            }
                        }
                    }
                }
            }

            if (!TryAdvanceCursor(profilesEl, pageNodeCount, seenCursors, ref pageCount, out cursor))
            {
                break;
            }
        }

        return BuildApiDocument(headers, rows);
    }

    private static (int DaysFrom, int DaysTo, bool IsNextDay) ParseDeliveryEstimate(string optionName, string description)
    {
        var combined = $"{optionName} {description}";
        if (combined.Contains("next day", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("next-day", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("overnight", StringComparison.OrdinalIgnoreCase))
        {
            return (1, 1, true);
        }

        var rangeMatch = Regex.Match(
            combined,
            @"(?<!\d)(\d{1,2})\s*(?:-|–|—|to)\s*(\d{1,2})\s*(?:working|business)?\s*days?\b",
            RegexOptions.IgnoreCase);
        if (rangeMatch.Success &&
            int.TryParse(rangeMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var from) &&
            int.TryParse(rangeMatch.Groups[2].Value, CultureInfo.InvariantCulture, out var to) &&
            from >= 1 && to >= from && to <= 90)
        {
            return (from, to, false);
        }

        var singleMatch = Regex.Match(
            combined,
            @"(?<!\d)(\d{1,2})\s*(?:working|business)?\s*days?\b",
            RegexOptions.IgnoreCase);
        if (singleMatch.Success &&
            int.TryParse(singleMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var days) &&
            days >= 1 && days <= 90)
        {
            return (days, days, days == 1);
        }

        return (3, 5, false);
    }

    /// <summary>
    /// Shopify returns null for a field that the token has no permission for, for example the unit cost. A column that has
    /// no value in any row is left out, because blank cells could clear the values of the store.
    /// </summary>
    private static DataSyncTableDocument BuildApiDocumentWithoutUnknownColumns(string[] headers, List<DataSyncTableRow> rows) =>
        BuildApiDocument([.. headers.Where(h => IdentityHeaders.Contains(h) || rows.Any(r => r[h] != null))], rows);

    private static DataSyncTableDocument BuildApiDocument(string[] headers, List<DataSyncTableRow> rows) =>
        new()
        {
            Headers = [.. headers],
            Rows = rows,
            FileHealth = new DataSyncFileHealthDto
            {
                DetectedEncoding = "UTF-8",
                IsValidUtf8 = true,
                DetectedDelimiter = ","
            }
        };

    private static async Task<string> ReadBoundedResponseStringAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Shopify Admin API response exceeded the maximum allowed size of {maxBytes / (1024 * 1024)} MB.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var totalBytes = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            totalBytes += read;
            if (totalBytes > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Shopify Admin API response exceeded the maximum allowed size of {maxBytes / (1024 * 1024)} MB.");
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool TryAdvanceCursor(
        JsonElement connectionEl,
        int pageNodeCount,
        HashSet<string> seenCursors,
        ref int pageCount,
        out string? cursor)
    {
        cursor = null;
        if (!connectionEl.TryGetProperty("pageInfo", out var pageInfo))
        {
            return false;
        }

        if (!pageInfo.TryGetProperty("hasNextPage", out var hasNext) || hasNext.ValueKind != JsonValueKind.True)
        {
            return false;
        }

        if (pageNodeCount == 0)
        {
            throw new InvalidOperationException(
                "Shopify Admin API returned an empty page with hasNextPage=true; aborting pagination.");
        }

        cursor = GetStr(pageInfo, "endCursor");
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        if (!seenCursors.Add(cursor))
        {
            throw new InvalidOperationException(
                "Shopify Admin API returned a repeating pagination cursor; aborting pagination.");
        }

        pageCount++;
        if (pageCount >= MaxPaginationPages)
        {
            throw new InvalidOperationException(
                $"Shopify Admin API exceeded the maximum pagination limit of {MaxPaginationPages} pages.");
        }

        return true;
    }

    private static bool HasMorePages(JsonElement connectionEl, out string? endCursor)
    {
        endCursor = null;
        if (!connectionEl.TryGetProperty("pageInfo", out var pageInfo) || pageInfo.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!pageInfo.TryGetProperty("hasNextPage", out var hasNext) || hasNext.ValueKind != JsonValueKind.True)
        {
            return false;
        }

        endCursor = GetStr(pageInfo, "endCursor");
        return !string.IsNullOrWhiteSpace(endCursor);
    }

    private static TimeSpan ResolveRetryAfterDelay(HttpResponseMessage resp, int attempt)
    {
        if (resp.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return TimeSpan.FromSeconds(Math.Clamp(delta.TotalSeconds, 1, 30));
        }

        if (resp.Headers.RetryAfter?.Date is { } retryAt)
        {
            var diff = retryAt - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero)
            {
                return TimeSpan.FromSeconds(Math.Clamp(diff.TotalSeconds, 1, 30));
            }
        }

        return TimeSpan.FromSeconds(Math.Min(15, 2 * (attempt + 1)));
    }

    private static TimeSpan ResolveThrottleDelay(JsonElement root, int attempt)
    {
        if (root.TryGetProperty("extensions", out var ext) &&
            ext.ValueKind == JsonValueKind.Object &&
            ext.TryGetProperty("cost", out var cost) &&
            cost.ValueKind == JsonValueKind.Object &&
            cost.TryGetProperty("throttleStatus", out var throttle) &&
            throttle.ValueKind == JsonValueKind.Object)
        {
            var requested = cost.TryGetProperty("requestedQueryCost", out var rcEl) &&
                            rcEl.ValueKind == JsonValueKind.Number &&
                            rcEl.TryGetDouble(out var rc) ? rc : 200d;
            var available = throttle.TryGetProperty("currentlyAvailable", out var avEl) &&
                            avEl.ValueKind == JsonValueKind.Number &&
                            avEl.TryGetDouble(out var av) ? av : 0d;
            var restoreRate = throttle.TryGetProperty("restoreRate", out var rrEl) &&
                              rrEl.ValueKind == JsonValueKind.Number &&
                              rrEl.TryGetDouble(out var rr) && rr > 0 ? rr : 50d;
            var waitSeconds = Math.Max(1d, (requested - available) / restoreRate);
            return TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 1d, 20d));
        }

        return TimeSpan.FromSeconds(Math.Min(15, 2 * (attempt + 1)));
    }

    private static bool TryGetJsonInt32(JsonElement element, string property, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt32(out value);
    }

    private static bool TryGetJsonDecimal(JsonElement element, string property, out decimal value)
    {
        value = 0m;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            return prop.TryGetDecimal(out value);
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var parsed = ParseDecimal(prop.GetString());
            if (parsed.HasValue)
            {
                value = parsed.Value;
                return true;
            }
        }

        return false;
    }

    private static string? GetExactMoneyAmount(JsonElement element, string setName, bool preferPresentment)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(setName, out var setEl) ||
            setEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var key = preferPresentment ? "presentmentMoney" : "shopMoney";
        return setEl.TryGetProperty(key, out var moneyEl) && moneyEl.ValueKind == JsonValueKind.Object
            ? GetStr(moneyEl, "amount")
            : null;
    }

    private static bool TryGetExactMoney(
        JsonElement element,
        string setName,
        bool preferPresentment,
        out decimal amount,
        out string? currencyCode)
    {
        amount = 0m;
        currencyCode = null;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(setName, out var setEl) ||
            setEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var key = preferPresentment ? "presentmentMoney" : "shopMoney";
        if (!setEl.TryGetProperty(key, out var moneyEl) || moneyEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        currencyCode = GetStr(moneyEl, "currencyCode");
        var parsed = ParseDecimal(GetStr(moneyEl, "amount"));
        if (!parsed.HasValue)
        {
            return false;
        }

        amount = parsed.Value;
        return true;
    }

    private static string? GetStr(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? GetMoneyAmount(JsonElement element, string setName, bool preferPresentment = false)
    {
        if (!element.TryGetProperty(setName, out var setEl) || setEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var primaryKey = preferPresentment ? "presentmentMoney" : "shopMoney";
        var fallbackKey = preferPresentment ? "shopMoney" : "presentmentMoney";

        if (setEl.TryGetProperty(primaryKey, out var primaryEl) && primaryEl.ValueKind == JsonValueKind.Object)
        {
            var primaryAmount = GetStr(primaryEl, "amount");
            if (!string.IsNullOrWhiteSpace(primaryAmount))
            {
                return primaryAmount;
            }
        }

        if (setEl.TryGetProperty(fallbackKey, out var fallbackEl) && fallbackEl.ValueKind == JsonValueKind.Object)
        {
            return GetStr(fallbackEl, "amount");
        }

        return null;
    }

    private static string? GetMoneyCurrency(JsonElement element, string setName, bool preferPresentment)
    {
        if (!element.TryGetProperty(setName, out var setEl) || setEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var key = preferPresentment ? "presentmentMoney" : "shopMoney";
        if (setEl.TryGetProperty(key, out var moneyEl) && moneyEl.ValueKind == JsonValueKind.Object)
        {
            return GetStr(moneyEl, "currencyCode");
        }

        return null;
    }

    private static decimal? ParseDecimal(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static DateTime? ParseDateTimeUtc(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;

    private static bool HasArray(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array;

    private static string? GetFlag(JsonElement element, string property, string whenTrue = "true", string whenFalse = "false") =>
        element.TryGetProperty(property, out var value)
            ? value.ValueKind switch { JsonValueKind.True => whenTrue, JsonValueKind.False => whenFalse, _ => null }
            : null;

    private static string? GetConsent(JsonElement customer, string property) =>
        customer.TryGetProperty(property, out var consent) && GetStr(consent, "marketingState") is { } state
            ? string.Equals(state, "SUBSCRIBED", StringComparison.OrdinalIgnoreCase) ? "yes" : "no"
            : null;

    private static string JoinStringArray(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        return string.Join(", ", arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString())
            .Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    private static string? ExtractNumericGid(string? gid)
    {
        if (string.IsNullOrWhiteSpace(gid))
        {
            return gid;
        }

        var idx = gid.LastIndexOf('/');
        return idx >= 0 && idx < gid.Length - 1 ? gid[(idx + 1)..] : gid;
    }

    private static decimal ConvertWeightToGrams(decimal value, string unit) =>
        unit.ToUpperInvariant() switch
        {
            "KILOGRAMS" => Math.Round(value * 1000m, 2, MidpointRounding.AwayFromZero),
            "POUNDS" => Math.Round(value * 453.59237m, 2, MidpointRounding.AwayFromZero),
            "OUNCES" => Math.Round(value * 28.349523m, 2, MidpointRounding.AwayFromZero),
            _ => Math.Round(value, 2, MidpointRounding.AwayFromZero)
        };

    private sealed record ShopifyProductVariantSnapshot(
        List<(string? Name, string? Value)> SelectedOptions,
        string? Sku,
        string? Barcode,
        string? Price,
        string? CompareAtPrice,
        string? Taxable,
        string? InventoryQty,
        string? VariantImage,
        bool HasInventoryItem,
        string? InventoryTracker,
        string? RequiresShipping,
        string? HsCode,
        string? CostPerItem,
        string? Grams);

    private sealed record ShopifyInventoryLevelSnapshot(
        string? LocationName,
        int? Available,
        int? OnHand,
        int? Committed);

    private sealed record ShopifyOrderLineItemSnapshot(
        string Quantity,
        string? Name,
        string? Price,
        string? Sku,
        string? Discount,
        string Taxable,
        string RequiresShipping,
        string FulfillmentStatus,
        decimal? ShopUnitPrice,
        decimal? PresentmentUnitPrice);
}
