using System.Globalization;
using System.Text.Json;
using Merchello.Core.Products.Dtos;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Shared.Security;

namespace Merchello.Core.ProductSync.Services;

public class ShopifyCsvImportValidator : IShopifyCsvImportValidator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public Task<ProductSyncValidationResult> ValidateAsync(
        ProductSyncCsvDocument document,
        ProductSyncProfile profile,
        int maxIssues,
        CancellationToken cancellationToken = default)
    {
        var tracker = new ValidationIssueTracker(Math.Max(1, maxIssues));

        foreach (var header in document.Headers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!ShopifyCsvSchema.IsAllowedColumn(profile, header))
            {
                tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "unsupported_column",
                    $"Column '{header}' is not supported for profile '{profile}'.", field: header);
            }
        }

        if (document.Rows.Count == 0)
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "empty_file",
                "The file does not contain any product rows.");
            return Task.FromResult(new ProductSyncValidationResult
            {
                RowCount = 0,
                DistinctHandleCount = 0,
                TotalWarningCount = tracker.TotalWarningCount,
                TotalErrorCount = tracker.TotalErrorCount,
                Issues = tracker.BuildSampleIssues()
            });
        }

        var optionNamesByHandle = BuildOptionNameLookup(document.Rows);
        var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostValidationCache = new Dictionary<string, (bool Valid, string Error)>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in document.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var handle = Normalize(row[ShopifyCsvSchema.Handle]);
            if (string.IsNullOrWhiteSpace(handle))
            {
                tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "missing_handle",
                    "Handle is required.", row.RowNumber, field: ShopifyCsvSchema.Handle);
                continue;
            }

            var isFirstHandleRow = seenHandles.Add(handle);
            if (isFirstHandleRow && string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Title])))
            {
                tracker.Add(ProductSyncIssueSeverity.Warning, ProductSyncStage.Validation, "missing_title",
                    "Title is empty on the first row for this handle.", row.RowNumber, handle: handle, field: ShopifyCsvSchema.Title);
            }

            optionNamesByHandle.TryGetValue(handle, out var handleOptionNames);
            ValidateOptionPair(tracker, row, handle, ShopifyCsvSchema.Option1Name, ShopifyCsvSchema.Option1Value, optionIndex: 1, handleOptionNames);
            ValidateOptionPair(tracker, row, handle, ShopifyCsvSchema.Option2Name, ShopifyCsvSchema.Option2Value, optionIndex: 2, handleOptionNames);
            ValidateOptionPair(tracker, row, handle, ShopifyCsvSchema.Option3Name, ShopifyCsvSchema.Option3Value, optionIndex: 3, handleOptionNames);

            ValidateDecimal(tracker, row, handle, ShopifyCsvSchema.VariantPrice);
            ValidateDecimal(tracker, row, handle, ShopifyCsvSchema.VariantCompareAtPrice);
            ValidateDecimal(tracker, row, handle, ShopifyCsvSchema.CostPerItem);

            ValidatePublished(tracker, row, handle);
            ValidateImageUrl(tracker, row, handle, ShopifyCsvSchema.ImageSrc, hostValidationCache);
            ValidateImageUrl(tracker, row, handle, ShopifyCsvSchema.VariantImage, hostValidationCache);

            if (!string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Collection])))
            {
                tracker.Add(ProductSyncIssueSeverity.Warning, ProductSyncStage.Validation, "collection_ignored",
                    "Collection values are ignored by this importer.", row.RowNumber, handle: handle, field: ShopifyCsvSchema.Collection);
            }

            if (!string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Status])))
            {
                tracker.Add(ProductSyncIssueSeverity.Warning, ProductSyncStage.Validation, "status_ignored",
                    "Status is ignored on import. Published is used instead.", row.RowNumber, handle: handle, field: ShopifyCsvSchema.Status);
            }

            if (!string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantInventoryQty])))
            {
                tracker.Add(ProductSyncIssueSeverity.Warning, ProductSyncStage.Validation, "inventory_qty_ignored",
                    "Variant Inventory Qty is ignored because imports do not assign warehouses.", row.RowNumber, handle: handle, field: ShopifyCsvSchema.VariantInventoryQty);
            }

            if (profile == ProductSyncProfile.MerchelloExtended)
            {
                ValidateAddonOptionsJson(tracker, row, handle);
                ValidateJsonObject(tracker, row, handle, ShopifyCsvSchema.ExtendedOptionTypeMapJson);
                ValidateJsonObject(tracker, row, handle, ShopifyCsvSchema.ExtendedRootExtendedDataJson);
                ValidateJsonObject(tracker, row, handle, ShopifyCsvSchema.ExtendedVariantExtendedDataJson);
            }
        }

        return Task.FromResult(new ProductSyncValidationResult
        {
            RowCount = document.Rows.Count,
            DistinctHandleCount = seenHandles.Count,
            TotalWarningCount = tracker.TotalWarningCount,
            TotalErrorCount = tracker.TotalErrorCount,
            Issues = tracker.BuildSampleIssues()
        });
    }

    private static void ValidateOptionPair(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle,
        string optionNameColumn,
        string optionValueColumn,
        int optionIndex,
        string?[]? handleOptionNames)
    {
        var optionName = Normalize(row[optionNameColumn]);
        var optionValue = Normalize(row[optionValueColumn]);

        if (string.IsNullOrWhiteSpace(optionValue))
        {
            return;
        }

        var effectiveOptionName = optionName;
        if (string.IsNullOrWhiteSpace(effectiveOptionName) &&
            handleOptionNames != null &&
            optionIndex >= 1 &&
            optionIndex <= handleOptionNames.Length)
        {
            effectiveOptionName = handleOptionNames[optionIndex - 1];
        }

        if (string.IsNullOrWhiteSpace(effectiveOptionName) &&
            optionIndex == 1 &&
            IsLegacyDefaultOptionValue(optionValue))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(effectiveOptionName))
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "missing_option_name",
                $"{optionNameColumn} is required when {optionValueColumn} is provided.",
                row.RowNumber,
                handle: handle,
                field: optionNameColumn);
        }
    }

    private static Dictionary<string, string?[]> BuildOptionNameLookup(IReadOnlyList<ProductSyncCsvRow> rows)
    {
        var lookup = new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var handle = Normalize(row[ShopifyCsvSchema.Handle]);
            if (string.IsNullOrWhiteSpace(handle))
            {
                continue;
            }

            if (!lookup.TryGetValue(handle, out var names))
            {
                names = new string?[3];
                lookup[handle] = names;
            }

            for (var optionIndex = 1; optionIndex <= 3; optionIndex++)
            {
                if (!string.IsNullOrWhiteSpace(names[optionIndex - 1]))
                {
                    continue;
                }

                var optionName = Normalize(row[$"Option{optionIndex} Name"]);
                if (!string.IsNullOrWhiteSpace(optionName))
                {
                    names[optionIndex - 1] = optionName;
                }
            }
        }

        return lookup;
    }

    private static bool IsLegacyDefaultOptionValue(string optionValue) =>
        optionValue.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
        optionValue.Equals("Default Title", StringComparison.OrdinalIgnoreCase);

    private static void ValidateDecimal(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle,
        string column)
    {
        var value = Normalize(row[column]);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_decimal",
                $"Column '{column}' value '{value}' is not a valid decimal.",
                row.RowNumber,
                handle: handle,
                field: column);
        }
        else if (parsed < 0m)
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "negative_decimal",
                $"Column '{column}' value '{value}' cannot be negative.",
                row.RowNumber,
                handle: handle,
                field: column);
        }
    }

    private static void ValidatePublished(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle)
    {
        var value = Normalize(row[ShopifyCsvSchema.Published]);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (value is "TRUE" or "FALSE")
        {
            return;
        }

        if (bool.TryParse(value, out _))
        {
            return;
        }

        if (value is "1" or "0")
        {
            return;
        }

        tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_published",
            $"Published value '{value}' is invalid. Use TRUE or FALSE.",
            row.RowNumber,
            handle: handle,
            field: ShopifyCsvSchema.Published);
    }

    private static void ValidateImageUrl(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle,
        string column,
        Dictionary<string, (bool Valid, string Error)> hostCache)
    {
        var value = Normalize(row[column]);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            (!parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_image_url",
                $"Column '{column}' URL '{value}' is invalid: URL must be an absolute HTTP/HTTPS URI.",
                row.RowNumber,
                handle: handle,
                field: column);
            return;
        }

        var host = parsed.DnsSafeHost;
        if (!hostCache.TryGetValue(host, out var cached))
        {
            var valid = UrlSecurityValidator.TryValidatePublicHttpUrl(value, requireHttps: false, out _, out var error);
            cached = (valid, error);
            hostCache[host] = cached;
        }

        if (cached.Valid)
        {
            return;
        }

        tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_image_url",
            $"Column '{column}' URL '{value}' is invalid: {cached.Error}",
            row.RowNumber,
            handle: handle,
            field: column);
    }

    private static void ValidateAddonOptionsJson(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle)
    {
        var value = Normalize(row[ShopifyCsvSchema.ExtendedAddonOptionsJson]);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_addon_options_json",
                    $"Column '{ShopifyCsvSchema.ExtendedAddonOptionsJson}' must be a JSON array of add-on options.",
                    row.RowNumber,
                    handle: handle,
                    field: ShopifyCsvSchema.ExtendedAddonOptionsJson);
                return;
            }

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_addon_options_json",
                        $"Column '{ShopifyCsvSchema.ExtendedAddonOptionsJson}' must contain option objects.",
                        row.RowNumber,
                        handle: handle,
                        field: ShopifyCsvSchema.ExtendedAddonOptionsJson);
                    return;
                }
            }

            _ = JsonSerializer.Deserialize<List<SaveProductOptionDto>>(value, JsonOptions);
        }
        catch (JsonException)
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_addon_options_json",
                $"Column '{ShopifyCsvSchema.ExtendedAddonOptionsJson}' contains invalid add-on options JSON.",
                row.RowNumber,
                handle: handle,
                field: ShopifyCsvSchema.ExtendedAddonOptionsJson);
        }
    }

    private static void ValidateJsonObject(
        ValidationIssueTracker tracker,
        ProductSyncCsvRow row,
        string handle,
        string column)
    {
        var value = Normalize(row[column]);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_json",
                    $"Column '{column}' must be a JSON object.",
                    row.RowNumber,
                    handle: handle,
                    field: column);
            }
        }
        catch (JsonException)
        {
            tracker.Add(ProductSyncIssueSeverity.Error, ProductSyncStage.Validation, "invalid_json",
                $"Column '{column}' contains invalid JSON.",
                row.RowNumber,
                handle: handle,
                field: column);
        }
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Tracks total error/warning counts independently of the returned sample list and
    /// prioritizes Error issues over Warning issues so warnings can never hide errors.
    /// </summary>
    private sealed class ValidationIssueTracker(int maxIssues)
    {
        private readonly List<ProductSyncIssue> _errors = [];
        private readonly List<ProductSyncIssue> _warnings = [];

        public int TotalErrorCount { get; private set; }
        public int TotalWarningCount { get; private set; }

        public void Add(
            ProductSyncIssueSeverity severity,
            ProductSyncStage stage,
            string code,
            string message,
            int? rowNumber = null,
            string? handle = null,
            string? sku = null,
            string? field = null)
        {
            if (severity == ProductSyncIssueSeverity.Error)
            {
                TotalErrorCount++;
                if (_errors.Count < maxIssues)
                {
                    _errors.Add(CreateIssue(severity, stage, code, message, rowNumber, handle, sku, field));
                }

                return;
            }

            TotalWarningCount++;
            if (_warnings.Count < maxIssues)
            {
                _warnings.Add(CreateIssue(severity, stage, code, message, rowNumber, handle, sku, field));
            }
        }

        public List<ProductSyncIssue> BuildSampleIssues()
        {
            var remainingBudget = Math.Max(0, maxIssues - _errors.Count);
            if (remainingBudget == 0)
            {
                return [.. _errors];
            }

            var sample = new List<ProductSyncIssue>(_errors.Count + Math.Min(remainingBudget, _warnings.Count));
            sample.AddRange(_errors);
            sample.AddRange(_warnings.Take(remainingBudget));
            return sample;
        }

        private static ProductSyncIssue CreateIssue(
            ProductSyncIssueSeverity severity,
            ProductSyncStage stage,
            string code,
            string message,
            int? rowNumber,
            string? handle,
            string? sku,
            string? field)
        {
            return new ProductSyncIssue
            {
                RunId = Guid.Empty,
                Severity = severity,
                Stage = stage,
                Code = code,
                Message = message,
                RowNumber = rowNumber,
                Handle = handle,
                Sku = sku,
                Field = field,
                DateCreatedUtc = DateTime.UtcNow
            };
        }
    }
}
