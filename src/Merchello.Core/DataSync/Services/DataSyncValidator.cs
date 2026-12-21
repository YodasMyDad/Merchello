using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

public class DataSyncValidator(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ITaxService taxService,
    ICurrencyService currencyService,
    IMerchelloStoreSettingsService storeSettingsService,
    IOptions<DataSyncSettings> options,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncValidator
{
    private readonly DataSyncSettings _settings = options.Value;

    public async Task<DataSyncValidationResultDto> ValidateAsync(
        DataSyncEntityType entityType,
        DataSyncTableDocument document,
        IReadOnlyList<DataSyncColumnMappingDto> mappings,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<DataSyncIssueDto>();
        var targetToSource = DataSyncMappedRow.BuildTargetMap(mappings);
        var mappedRows = document.Rows.Select(r => new DataSyncMappedRow(r, targetToSource)).ToList();

        // 1. Structural & file hygiene checks
        AddFileHealthIssues(document.FileHealth, issues);

        // 2. Check required mapped fields
        var schema = DataSyncTargetSchema.GetFields(entityType);
        foreach (var reqField in schema.Where(f => f.Required))
        {
            if (!targetToSource.ContainsKey(reqField.Key))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Mapping, "required_field_unmapped",
                    $"Required field '{reqField.Label}' ({reqField.Key}) is not mapped to any CSV column.",
                    field: reqField.Key);
            }
        }

        if (mappedRows.Count == 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.FileHealth, "empty_csv",
                "No data rows were found in the file.");
        }

        // 3. Entity-specific deep validation
        var distinctEntities = 0;
        switch (entityType)
        {
            case DataSyncEntityType.Products:
                distinctEntities = ValidateProducts(document, mappedRows, importOptions, issues);
                break;
            case DataSyncEntityType.Inventory:
                distinctEntities = await ValidateInventoryAsync(mappedRows, issues, cancellationToken);
                break;
            case DataSyncEntityType.Customers:
                distinctEntities = ValidateCustomers(mappedRows, importOptions, issues);
                break;
            case DataSyncEntityType.Orders:
                distinctEntities = ValidateOrders(mappedRows, importOptions, issues);
                break;
            case DataSyncEntityType.Shipping:
                distinctEntities = await ValidateShippingAsync(mappedRows, importOptions, issues, cancellationToken);
                break;
            case DataSyncEntityType.Reviews:
                distinctEntities = ValidateReviews(mappedRows, issues);
                break;
        }

        var errorRows = issues
            .Where(i => i.Severity == DataSyncIssueSeverity.Error && i.RowNumber.HasValue)
            .Select(i => i.RowNumber!.Value)
            .ToHashSet();

        var groups = issues
            .GroupBy(i => (i.Code, i.Severity, i.Stage, i.Field ?? string.Empty))
            .OrderByDescending(g => g.Key.Severity)
            .ThenByDescending(g => g.Count())
            .Select(g =>
            {
                var first = g.First();
                return new DataSyncIssueGroupDto
                {
                    Code = g.Key.Code,
                    Severity = g.Key.Severity,
                    SeverityLabel = DataSyncHelpers.GetSeverityLabel(g.Key.Severity),
                    SeverityCssClass = DataSyncHelpers.GetSeverityCssClass(g.Key.Severity),
                    Stage = g.Key.Stage,
                    Field = first.Field,
                    Count = g.Count(),
                    SampleMessage = first.Message,
                    AutoFixCode = first.AutoFixCode,
                    AutoFixLabel = GetAutoFixLabel(first.AutoFixCode),
                    SampleRowNumbers = g.Where(x => x.RowNumber.HasValue).Select(x => x.RowNumber!.Value).Distinct().Take(10).ToList()
                };
            })
            .ToList();

        var maxReturned = Math.Max(50, _settings.MaxValidationIssuesReturned);
        var errorCount = issues.Count(i => i.Severity == DataSyncIssueSeverity.Error);
        var warningCount = issues.Count(i => i.Severity == DataSyncIssueSeverity.Warning);
        var infoCount = issues.Count(i => i.Severity == DataSyncIssueSeverity.Info);

        return new DataSyncValidationResultDto
        {
            IsValid = errorCount == 0,
            TotalRows = mappedRows.Count,
            DistinctEntityCount = distinctEntities,
            ValidRowCount = Math.Max(0, mappedRows.Count - errorRows.Count),
            ErrorCount = errorCount,
            WarningCount = warningCount,
            InfoCount = infoCount,
            Groups = groups,
            Issues = issues.Take(maxReturned).ToList()
        };
    }

    public async Task<DataSyncDryRunPreviewDto> BuildDryRunPreviewAsync(
        DataSyncEntityType entityType,
        DataSyncTableDocument document,
        IReadOnlyList<DataSyncColumnMappingDto> mappings,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken = default)
    {
        var targetToSource = DataSyncMappedRow.BuildTargetMap(mappings);
        var mappedRows = document.Rows.Select(r => new DataSyncMappedRow(r, targetToSource)).ToList();

        return entityType switch
        {
            DataSyncEntityType.Products => await BuildProductsPreviewAsync(mappedRows, document.FileHealth, importOptions, cancellationToken),
            DataSyncEntityType.Inventory => await BuildInventoryPreviewAsync(mappedRows, importOptions, cancellationToken),
            DataSyncEntityType.Customers => await BuildCustomersPreviewAsync(mappedRows, importOptions, cancellationToken),
            DataSyncEntityType.Orders => await BuildOrdersPreviewAsync(mappedRows, importOptions, cancellationToken),
            DataSyncEntityType.Shipping => await BuildShippingPreviewAsync(mappedRows, importOptions, cancellationToken),
            DataSyncEntityType.Reviews => await BuildReviewsPreviewAsync(mappedRows, importOptions, cancellationToken),
            _ => new DataSyncDryRunPreviewDto { EntityType = entityType }
        };
    }

    private static void AddFileHealthIssues(DataSyncFileHealthDto health, List<DataSyncIssueDto> issues)
    {
        if (health.UnclosedQuoteDetected)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.FileHealth, "unclosed_quote",
                "An unclosed quotation mark was detected before end-of-file. This usually corrupts the last record(s).");
        }

        if (health.WidthMismatchRowCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.FileHealth, "row_width_mismatch",
                $"{health.WidthMismatchRowCount} row(s) have a different column count than the header row.");
        }

        if (health.DuplicateHeaders.Count > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.FileHealth, "duplicate_headers",
                $"Duplicate column headers detected: {string.Join(", ", health.DuplicateHeaders)}.");
        }

        if (health.MojibakeHitCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.FileHealth, "mojibake_detected",
                $"{health.MojibakeHitCount} double-encoded UTF-8 (mojibake) sequence(s) detected (e.g. CafÃ© or â€™).",
                autoFixCode: DataSyncAutoFixCodes.RepairMojibake);
        }

        if (health.ScientificNotationCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.FileHealth, "scientific_notation_identifier",
                $"{health.ScientificNotationCount} identifier/barcode cell(s) appear formatted in Excel scientific notation (e.g. 5.06E+12). Re-export raw CSV from Shopify without opening in Excel.");
        }

        if (health.EmbeddedShopifyCdnImageCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Images, "embedded_shopify_cdn_images",
                $"{health.EmbeddedShopifyCdnImageCount} Shopify CDN image URL(s) found inside HTML descriptions. Enable HTML image localization to re-host them in Umbraco Media before closing Shopify.",
                autoFixCode: DataSyncAutoFixCodes.LocalizeBodyHtmlImages);
        }
    }

    private int ValidateProducts(
        DataSyncTableDocument document,
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        List<DataSyncIssueDto> issues)
    {
        var enabledFixes = new HashSet<string>(importOptions.EnabledAutoFixes ?? [], StringComparer.OrdinalIgnoreCase);
        var truncateEnabled = enabledFixes.Contains(DataSyncAutoFixCodes.TruncateMaxLength);
        var marketPriceCols = ProductDataSyncProcessor.DetectMarketPriceColumns(document.Headers);
        var seenHandles = new Dictionary<string, List<DataSyncMappedRow>>(StringComparer.OrdinalIgnoreCase);
        var seenSkus = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hostValidationCache = new Dictionary<string, (bool Valid, string Error)>(StringComparer.OrdinalIgnoreCase);
        var slugOptionCount = 0;

        foreach (var row in rows)
        {
            var handle = row.Get("Handle");
            if (string.IsNullOrWhiteSpace(handle))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "missing_handle",
                    "Product Handle is required on every row.", rowNumber: row.RowNumber, field: "Handle");
                continue;
            }

            if (!seenHandles.TryGetValue(handle, out var handleRows))
            {
                handleRows = [];
                seenHandles[handle] = handleRows;
            }

            handleRows.Add(row);

            var rawStatus = row.Get("Status")?.Trim();
            if (!string.IsNullOrWhiteSpace(rawStatus) &&
                rawStatus.ToLowerInvariant() is not ("active" or "draft" or "archived" or "published" or "unpublished"))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "unrecognized_product_status",
                    $"Unrecognized product Status '{rawStatus}' on handle '{handle}'. Expected active, draft, or archived.",
                    rowNumber: row.RowNumber, entityKey: handle, field: "Status", rawValue: rawStatus);
            }

            // Check SKU uniqueness
            var sku = row.Get("VariantSku");
            if (!string.IsNullOrWhiteSpace(sku))
            {
                if (seenSkus.TryGetValue(sku, out var firstRow))
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "duplicate_sku",
                        $"Duplicate SKU '{sku}' (first seen on row {firstRow}).",
                        rowNumber: row.RowNumber, entityKey: handle, field: "VariantSku", rawValue: sku);
                }
                else
                {
                    seenSkus[sku] = row.RowNumber;
                }
            }

            // Numeric checks
            ValidateNonNegativeDecimal(row, handle, "VariantPrice", issues);
            ValidateNonNegativeDecimal(row, handle, "VariantCompareAtPrice", issues);
            ValidateNonNegativeDecimal(row, handle, "CostPerItem", issues);
            ValidateNonNegativeDecimal(row, handle, "VariantGrams", issues);

            foreach (var (_, priceHeader, compareAtHeader) in marketPriceCols)
            {
                ValidateRawNonNegativeDecimal(row, handle, priceHeader, issues);
                if (!string.IsNullOrWhiteSpace(compareAtHeader))
                {
                    ValidateRawNonNegativeDecimal(row, handle, compareAtHeader, issues);
                }
            }

            var price = row.GetDecimal("VariantPrice");
            var compareAt = row.GetDecimal("VariantCompareAtPrice");
            if (price.HasValue && compareAt.HasValue && compareAt.Value <= price.Value)
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "compare_at_not_higher",
                    $"Compare At Price ({compareAt.Value}) is not higher than Variant Price ({price.Value}); variant will not be marked On Sale.",
                    rowNumber: row.RowNumber, entityKey: handle, field: "VariantCompareAtPrice");
            }

            // Max-length checks
            ValidateMaxLength(row, handle, "SeoTitle", 100, truncateEnabled, issues);
            ValidateMaxLength(row, handle, "SeoDescription", 200, truncateEnabled, issues);
            ValidateMaxLength(row, handle, "HsCode", 10, truncateEnabled, issues);
            ValidateMaxLength(row, handle, "VariantSku", 150, truncateEnabled, issues);
            ValidateMaxLength(row, handle, "VariantBarcode", 150, truncateEnabled, issues);

            // Cached host URL validation (eliminates per-row DNS storms!)
            ValidateImageUrlCached(row, handle, "ImageSrc", hostValidationCache, importOptions.ContinueOnImageFailure, issues);
            ValidateImageUrlCached(row, handle, "VariantImage", hostValidationCache, importOptions.ContinueOnImageFailure, issues);

            // Detect slugified option values (e.g. "a-1", "white")
            for (var o = 1; o <= 3; o++)
            {
                var optVal = row.Get($"Option{o}Value");
                if (DataSyncHelpers.IsSlugLikeOptionValue(optVal))
                {
                    slugOptionCount++;
                }
            }
        }

        // Per-handle checks
        foreach (var (handle, handleRows) in seenHandles)
        {
            var firstTitle = handleRows.Select(r => r.Get("Title")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (string.IsNullOrWhiteSpace(firstTitle))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "missing_title",
                    $"Handle '{handle}' has no Title; handle will be used as product name.",
                    rowNumber: handleRows[0].RowNumber, entityKey: handle, field: "Title");
            }

            // Check mixed Variant Taxable within same product root
            var taxableValues = handleRows
                .Select(r => r.GetBool("VariantTaxable"))
                .Where(b => b.HasValue)
                .Select(b => b!.Value)
                .Distinct()
                .ToList();

            if (taxableValues.Count > 1)
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "mixed_variant_taxable",
                    $"Product '{handle}' has mixed Variant Taxable flags (both true and false across variants). Merchello applies TaxGroup at the product root level; taxable variants will govern the root tax group.",
                    rowNumber: handleRows[0].RowNumber, entityKey: handle, field: "VariantTaxable");
            }

            var variantHandleRows = handleRows.Where(ProductDataSyncProcessor.IsVariantRow).ToList();
            if (variantHandleRows.Count == 0)
            {
                variantHandleRows = [handleRows[0]];
            }

            if (variantHandleRows.All(r => r.GetBool("VariantRequiresShipping") == false) &&
                ProductDataSyncProcessor.HasIncomingVariantOptions(handleRows))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "digital_product_with_variants_imported_as_standard",
                    $"Product '{handle}' has Variant Requires Shipping = false with multiple variants and will be imported as a standard product so all variants are preserved.",
                    rowNumber: handleRows[0].RowNumber, entityKey: handle, field: "VariantRequiresShipping", rawValue: "false");
            }
        }

        if (slugOptionCount > 0 && !importOptions.NormalizeOptionValues)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.FileHealth, "slugified_option_values",
                $"Detected {slugOptionCount} lowercase/hyphenated option value(s) (e.g. 'a-1', 'white'). Enable Option Value Normalization to convert them to clean labels ('A1', 'White') without changing product URLs.",
                autoFixCode: DataSyncAutoFixCodes.NormalizeOptionValues);
        }

        return seenHandles.Count;
    }

    private async Task<int> ValidateInventoryAsync(
        List<DataSyncMappedRow> rows,
        List<DataSyncIssueDto> issues,
        CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);
        HashSet<string> existingSkus;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingSkus = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Products
                    .AsNoTracking()
                    .Where(p => p.Sku != null && p.Sku != "");
                if (allowedProductRootIds != null)
                {
                    query = allowedProductRootIds.Count == 0
                        ? query.Where(_ => false)
                        : query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                var skus = await query
                    .Select(p => p.Sku!)
                    .ToListAsync(cancellationToken);
                return new HashSet<string>(skus, StringComparer.OrdinalIgnoreCase);
            });
            scope.Complete();
        }

        var distinctSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var committedDeltaCount = 0;

        foreach (var row in rows)
        {
            var sku = row.Get("Sku");
            if (string.IsNullOrWhiteSpace(sku))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "missing_sku",
                    "Variant SKU is required for inventory rows.", rowNumber: row.RowNumber, field: "Sku");
                continue;
            }

            distinctSkus.Add(sku);

            if (!existingSkus.Contains(sku))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "sku_not_found_in_catalog",
                    $"SKU '{sku}' does not exist in Merchello yet. Import Products before Inventory so stock levels link automatically.",
                    rowNumber: row.RowNumber, entityKey: sku, field: "Sku", rawValue: sku);
            }

            var available = row.GetInt("Available");
            var onHand = row.GetInt("OnHand");
            if (available.HasValue && onHand.HasValue && available.Value != onHand.Value)
            {
                committedDeltaCount++;
            }
        }

        if (committedDeltaCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Validation, "inventory_committed_delta",
                $"{committedDeltaCount} SKU(s) have a difference between 'Available' and 'On Hand' stock (open committed orders). Check the Stock Source option (Available vs On Hand).");
        }

        return distinctSkus.Count;
    }

    private static int ValidateCustomers(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        List<DataSyncIssueDto> issues)
    {
        var enabledFixes = new HashSet<string>(importOptions.EnabledAutoFixes ?? [], StringComparer.OrdinalIgnoreCase);
        var truncateEnabled = enabledFixes.Contains(DataSyncAutoFixCodes.TruncateMaxLength);
        var seenEmails = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var distinctCustomers = 0;

        foreach (var row in rows)
        {
            distinctCustomers++;
            var email = row.Get("Email");
            var externalId = row.Get("ExternalId") ?? $"Row {row.RowNumber}";

            if (string.IsNullOrWhiteSpace(email))
            {
                var severity = importOptions.MissingEmailPolicy == DataSyncMissingEmailPolicy.FlagForReview
                    ? DataSyncIssueSeverity.Error
                    : DataSyncIssueSeverity.Warning;
                var msg = importOptions.MissingEmailPolicy switch
                {
                    DataSyncMissingEmailPolicy.SynthesizePlaceholder => "Customer has no email address. A deterministic placeholder email will be synthesized so order linkage is preserved.",
                    DataSyncMissingEmailPolicy.Skip => "Customer has no email address and will be skipped.",
                    _ => "Customer has no email address. Edit inline or switch Missing Email Policy to Synthesize Placeholder."
                };

                AddIssue(issues, severity, DataSyncStage.Validation, "missing_customer_email", msg,
                    rowNumber: row.RowNumber, entityKey: externalId, field: "Email",
                    autoFixCode: DataSyncAutoFixCodes.SynthesizeMissingEmails);
            }
            else if (!DataSyncHelpers.IsValidEmail(email))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_email",
                    $"Email '{email}' is not a valid email address.",
                    rowNumber: row.RowNumber, entityKey: externalId, field: "Email", rawValue: email);
            }
            else if (seenEmails.TryGetValue(email, out var firstRow))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "duplicate_customer_email",
                    $"Duplicate customer email '{email}' (first seen on row {firstRow}); later row will update the same customer.",
                    rowNumber: row.RowNumber, entityKey: email, field: "Email", rawValue: email);
            }
            else
            {
                seenEmails[email] = row.RowNumber;
            }

            ValidateMaxLength(row, externalId, "Email", 254, truncateEnabled, issues);
            ValidateMaxLength(row, externalId, "Phone", 50, truncateEnabled, issues);
            ValidateMaxLength(row, externalId, "Notes", 2000, truncateEnabled, issues);
        }

        return distinctCustomers;
    }

    private static int ValidateOrders(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        List<DataSyncIssueDto> issues)
    {
        var ordersByNumber = new Dictionary<string, List<DataSyncMappedRow>>(StringComparer.OrdinalIgnoreCase);
        var blankLocationCount = 0;
        var fxDriftCount = 0;
        var openPaidCount = 0;

        foreach (var row in rows)
        {
            var orderNumber = row.Get("OrderNumber");
            if (string.IsNullOrWhiteSpace(orderNumber))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "missing_order_number",
                    "Order Number / Name is required on every order row.", rowNumber: row.RowNumber, field: "OrderNumber");
                continue;
            }

            if (!ordersByNumber.TryGetValue(orderNumber, out var group))
            {
                group = [];
                ordersByNumber[orderNumber] = group;
            }

            group.Add(row);

            var qty = row.GetInt("LineitemQuantity");
            if (qty.HasValue && qty.Value <= 0)
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_lineitem_quantity",
                    $"Line item quantity must be greater than 0 (found {qty.Value}).",
                    rowNumber: row.RowNumber, entityKey: orderNumber, field: "LineitemQuantity");
            }

            ValidateNonNegativeDecimal(row, orderNumber, "LineitemPrice", issues);
            ValidateNonNegativeDecimal(row, orderNumber, "StoreTotal", issues);

            var rawFx = row.Get("ExchangeRate");
            if (!string.IsNullOrWhiteSpace(rawFx))
            {
                var parsedFx = row.GetDecimal("ExchangeRate");
                if (!parsedFx.HasValue || parsedFx.Value <= 0m)
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_exchange_rate",
                        $"Field 'ExchangeRate' has invalid value '{rawFx}' (must be a positive decimal).",
                        rowNumber: row.RowNumber, entityKey: orderNumber, field: "ExchangeRate", rawValue: rawFx);
                }
            }
        }

        foreach (var (orderNumber, orderRows) in ordersByNumber)
        {
            var primary = orderRows[0];
            if (string.IsNullOrWhiteSpace(primary.Get("Location")))
            {
                blankLocationCount++;
            }

            var financial = (primary.Get("FinancialStatus") ?? string.Empty).Trim().ToLowerInvariant();
            var fulfillment = (primary.Get("FulfillmentStatus") ?? string.Empty).Trim().ToLowerInvariant();
            var total = primary.GetDecimal("Total") ?? 0m;
            var outstanding = primary.GetDecimal("OutstandingBalance") ?? 0m;
            var refunded = primary.GetDecimal("RefundedAmount") ?? 0m;

            if (financial == "paid" && Math.Abs(outstanding) >= 0.01m)
            {
                fxDriftCount++;
            }
            else if (financial == "refunded" && total > 0m && Math.Abs(refunded - total) >= 0.01m)
            {
                fxDriftCount++;
            }

            if (financial == "paid" && string.IsNullOrWhiteSpace(primary.Get("CancelledAt")) &&
                (string.IsNullOrWhiteSpace(fulfillment) || fulfillment == "unfulfilled"))
            {
                openPaidCount++;
            }
        }

        if (blankLocationCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Validation, "blank_order_location",
                $"{blankLocationCount} order(s) have a blank Location column and will be assigned to the selected Default Warehouse.");
        }

        if (fxDriftCount > 0)
        {
            var policyNote = importOptions.PaymentReconciliationMode == DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus
                ? "Trust Source Financial Status mode is active: Merchello will match Shopify's Paid/Refunded status 1:1 and log raw FX delta in ExtendedData."
                : "Strict Source Amounts mode is active: these orders may show PartiallyPaid/PartiallyRefunded in Merchello.";

            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Validation, "shopify_fx_rounding_drift",
                $"{fxDriftCount} order(s) have multi-currency FX rounding drift between Total, Outstanding Balance, or Refunded Amount. {policyNote}");
        }

        if (openPaidCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "open_unfulfilled_paid_orders",
                $"{openPaidCount} paid order(s) are currently unfulfilled and will import as ReadyToFulfill so you can dispatch them after cutover.");
        }

        return ordersByNumber.Count;
    }

    private async Task<int> ValidateShippingAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        List<DataSyncIssueDto> issues,
        CancellationToken cancellationToken)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);

        int existingWarehouseCount;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingWarehouseCount = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Warehouses.AsNoTracking();
                if (allowedWarehouseIds != null)
                {
                    query = allowedWarehouseIds.Count == 0
                        ? query.Where(_ => false)
                        : query.Where(w => allowedWarehouseIds.Contains(w.Id));
                }

                return await query.CountAsync(cancellationToken);
            });
            scope.Complete();
        }

        if (existingWarehouseCount == 0 && !importOptions.CreateMissingWarehouses)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "missing_warehouse",
                "No warehouse exists in this store. Create a warehouse first or enable 'Auto-create missing warehouses' in Step 3.");
        }

        var distinctOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinctProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foreignCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var carrierCalculatedRows = 0;

        foreach (var row in rows)
        {
            var optionName = row.Get("OptionName")?.Trim();
            if (string.IsNullOrWhiteSpace(optionName))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "missing_shipping_option_name",
                    "Shipping Option Name is required.", row.RowNumber, field: "OptionName");
                continue;
            }

            var location = row.Get("Location")?.Trim() ?? string.Empty;
            var optionKey = row.Get("OptionKey")?.Trim();
            var transitSig = ShippingDataSyncProcessor.ExtractExplicitTransitSignature(row);
            var distinctKey = !string.IsNullOrWhiteSpace(optionKey)
                ? $"{location}||key:{optionKey}"
                : transitSig.HasValue
                    ? $"{location}||{optionName}||{transitSig.Value.DaysFrom}-{transitSig.Value.DaysTo}-{transitSig.Value.IsNextDay}"
                    : $"{location}||{optionName}";
            distinctOptions.Add(distinctKey);

            var profile = row.Get("ProfileName")?.Trim();
            if (!string.IsNullOrWhiteSpace(profile))
            {
                distinctProfiles.Add(profile);
            }

            var countryRaw = row.Get("CountryCode");
            var country = ShippingDataSyncProcessor.NormalizeCountry(countryRaw);
            if (string.IsNullOrEmpty(country) || (country != "*" && (country.Length != 2 || !country.All(char.IsAsciiLetter))))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_country_code",
                    $"Row {row.RowNumber}: Country Code '{countryRaw}' must be a 2-letter ISO code (e.g. GB, US) or '*' for Rest of World.",
                    row.RowNumber, optionName, "CountryCode", countryRaw);
            }

            var rateType = ShippingDataSyncProcessor.NormalizeRateType(row.Get("RateType"));
            if (rateType is not ("flat" or "price_tier" or "weight_tier" or "quantity_tier" or "exclude" or "carrier_calculated"))
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_rate_type",
                    $"Row {row.RowNumber}: Unsupported Rate Type '{row.Get("RateType")}'. Use flat, price_tier, weight_tier, quantity_tier, exclude, or carrier_calculated.",
                    row.RowNumber, optionName, "RateType", row.Get("RateType"));
                continue;
            }

            if (rateType == "carrier_calculated")
            {
                carrierCalculatedRows++;
                continue;
            }

            if (rateType != "exclude")
            {
                var cost = row.GetDecimal("Cost");
                if (cost.HasValue && cost.Value < 0m)
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "negative_shipping_cost",
                        $"Row {row.RowNumber}: Shipping rate cannot be negative.",
                        row.RowNumber, optionName, "Cost", row.Get("Cost"));
                }

                var rowCurrency = row.Get("Currency")?.Trim().ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(rowCurrency) &&
                    rowCurrency.Length == 3 &&
                    !string.Equals(rowCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    foreignCurrencies.Add(rowCurrency);
                }
            }

            if (rateType == "price_tier")
            {
                var minOrder = row.GetDecimal("MinOrderTotal") ?? 0m;
                var maxOrder = row.GetDecimal("MaxOrderTotal");
                if (minOrder < 0m || (maxOrder.HasValue && maxOrder.Value <= minOrder))
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_tier_range",
                        $"Row {row.RowNumber}: Price tier Max Order Value must be greater than Min Order Value.",
                        row.RowNumber, optionName, "MaxOrderTotal", row.Get("MaxOrderTotal"));
                }
            }
            else if (rateType == "weight_tier")
            {
                var minKg = row.GetDecimal("MinWeightKg") ?? 0m;
                var maxKg = row.GetDecimal("MaxWeightKg");
                if (minKg < 0m || (maxKg.HasValue && maxKg.Value <= minKg))
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_tier_range",
                        $"Row {row.RowNumber}: Weight tier Max Weight (kg) must be greater than Min Weight (kg).",
                        row.RowNumber, optionName, "MaxWeightKg", row.Get("MaxWeightKg"));
                }
            }
            else if (rateType == "quantity_tier")
            {
                var minQty = row.GetInt("MinQuantity") ?? 1;
                var maxQty = row.GetInt("MaxQuantity");
                if (minQty < 1 || (maxQty.HasValue && maxQty.Value <= minQty))
                {
                    AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_tier_range",
                        $"Row {row.RowNumber}: Quantity tier Max Quantity must be greater than Min Quantity.",
                        row.RowNumber, optionName, "MaxQuantity", row.Get("MaxQuantity"));
                }
            }
        }

        if (carrierCalculatedRows > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "carrier_calculated_rates_present",
                $"{carrierCalculatedRows} row(s) are live carrier-calculated rates and will be skipped. Configure live carriers (FedEx, UPS, DHL, EasyPost, Shipmondo) under Shipping Providers.");
        }

        if (foreignCurrencies.Count > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "shipping_currency_mismatch",
                $"Detected shipping rates in {string.Join(", ", foreignCurrencies.OrderBy(c => c))}, while this store uses {storeCurrency}. Review imported rate amounts before going live.");
        }

        if (distinctProfiles.Count > 1)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Validation, "multiple_shipping_profiles",
                $"Detected {distinctProfiles.Count} shipping profiles ({string.Join(", ", distinctProfiles.OrderBy(p => p))}). Merchello imports these as warehouse shipping options; review product-specific warehouse assignments if needed.");
        }

        return distinctOptions.Count;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildProductsPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncFileHealthDto health,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto
        {
            EntityType = DataSyncEntityType.Products,
            BodyHtmlImagesToLocalizeCount = importOptions.LocalizeBodyHtmlImages ? health.EmbeddedShopifyCdnImageCount : 0
        };

        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;
        var taxGroups = await taxService.GetTaxGroups(cancellationToken);

        var defaultTaxRate = importOptions.SourceTaxRatePercent ??
            (importOptions.DefaultTaxGroupId.HasValue
                ? taxGroups.FirstOrDefault(t => t.Id == importOptions.DefaultTaxGroupId.Value)?.TaxPercentage ?? 0m
                : taxGroups.FirstOrDefault()?.TaxPercentage ?? 0m);

        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);
        HashSet<string> existingUrls;
        HashSet<string> existingHandles;
        HashSet<string> existingTypes;
        HashSet<string> existingCollections;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (existingUrls, existingHandles, existingTypes, existingCollections) = await scope.ExecuteWithContextAsync(async db =>
            {
                var rootQuery = db.RootProducts.AsNoTracking();
                if (allowedProductRootIds != null)
                {
                    rootQuery = allowedProductRootIds.Count == 0
                        ? rootQuery.Where(_ => false)
                        : rootQuery.Where(r => allowedProductRootIds.Contains(r.Id));
                }

                var roots = await rootQuery.Select(r => new { r.RootUrl, r.ExtendedData }).ToListAsync(cancellationToken);
                var urls = new HashSet<string>(roots.Where(r => !string.IsNullOrWhiteSpace(r.RootUrl)).Select(r => r.RootUrl!), StringComparer.OrdinalIgnoreCase);
                var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in roots)
                {
                    if (r.ExtendedData.TryGetValue("Shopify:Handle", out var hObj))
                    {
                        var h = hObj.UnwrapJsonElement()?.ToString();
                        if (!string.IsNullOrWhiteSpace(h))
                        {
                            handles.Add(h);
                        }
                    }
                }

                var types = new HashSet<string>(
                    await db.ProductTypes.AsNoTracking().Where(t => t.Name != null).Select(t => t.Name!).ToListAsync(cancellationToken),
                    StringComparer.OrdinalIgnoreCase);
                var collections = new HashSet<string>(
                    await db.ProductCollections.AsNoTracking().Where(c => c.Name != null).Select(c => c.Name!).ToListAsync(cancellationToken),
                    StringComparer.OrdinalIgnoreCase);

                return (urls, handles, types, collections);
            });
            scope.Complete();
        }

        var grouped = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("Handle")))
            .GroupBy(r => r.Get("Handle")!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var distinctImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newCollections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var handle = group.Key;
            var targetUrl = DataSyncHelpers.BuildTargetProductUrl(handle, importOptions);
            var exists = existingHandles.Contains(handle) || existingUrls.Contains(targetUrl) || existingUrls.Contains(handle);

            if (exists)
            {
                if (importOptions.UpdateMode == DataSyncUpdateMode.CreateOnly)
                {
                    preview.WillSkipCount++;
                }
                else
                {
                    preview.WillUpdateCount++;
                }
            }
            else
            {
                preview.WillCreateCount++;
            }

            if (preview.SampleUrlPreviews.Count < 10)
            {
                preview.SampleUrlPreviews.Add(new DataSyncUrlPreviewDto
                {
                    Handle = handle,
                    SourceUrl = $"/products/{handle}",
                    TargetUrl = $"/{targetUrl}"
                });
            }

            foreach (var row in group)
            {
                if (!string.IsNullOrWhiteSpace(row.Get("VariantSku")) || row.GetDecimal("VariantPrice").HasValue)
                {
                    preview.VariantCount++;

                    if (preview.SamplePricePreviews.Count < 8 && row.GetDecimal("VariantPrice") is decimal srcPrice)
                    {
                        var net = DataSyncHelpers.ConvertPriceToNetIfNeeded(srcPrice, defaultTaxRate, importOptions, currencyService, storeCurrency);
                        preview.SamplePricePreviews.Add(new DataSyncPricePreviewDto
                        {
                            Sku = row.Get("VariantSku") ?? handle,
                            SourcePrice = srcPrice,
                            StoredNetPrice = net,
                            TaxRatePercent = importOptions.TaxPriceMode == DataSyncTaxPriceMode.GrossIncludingTax ? defaultTaxRate : 0m
                        });
                    }
                }

                if (row.Get("ImageSrc") is string img && !string.IsNullOrWhiteSpace(img))
                {
                    distinctImages.Add(img);
                }

                if (row.Get("VariantImage") is string vImg && !string.IsNullOrWhiteSpace(vImg))
                {
                    distinctImages.Add(vImg);
                }

                if (row.Get("Type") is string type && !string.IsNullOrWhiteSpace(type) && !existingTypes.Contains(type))
                {
                    newTypes.Add(type);
                }

                if (row.Get("Collection") is string colStr && !string.IsNullOrWhiteSpace(colStr))
                {
                    foreach (var col in colStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!existingCollections.Contains(col))
                        {
                            newCollections.Add(col);
                        }
                    }
                }
            }
        }

        preview.ImagesToDownloadCount = distinctImages.Count;
        preview.NewProductTypes = [.. newTypes.OrderBy(x => x)];
        preview.NewCollections = [.. newCollections.OrderBy(x => x)];
        return preview;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildInventoryPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto { EntityType = DataSyncEntityType.Inventory };
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);
        HashSet<string> existingSkus;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingSkus = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Products.AsNoTracking()
                    .Where(p => p.Sku != null && p.Sku != "");
                if (allowedProductRootIds != null)
                {
                    query = allowedProductRootIds.Count == 0
                        ? query.Where(_ => false)
                        : query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                var skus = await query
                    .Select(p => p.Sku!)
                    .ToListAsync(cancellationToken);
                return new HashSet<string>(skus, StringComparer.OrdinalIgnoreCase);
            });
            scope.Complete();
        }

        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var sku = row.Get("Sku");
            if (row.Get("Location") is string loc && !string.IsNullOrWhiteSpace(loc))
            {
                locations.Add(loc);
            }

            if (!string.IsNullOrWhiteSpace(sku) && existingSkus.Contains(sku))
            {
                preview.WillUpdateCount++;
            }
            else
            {
                preview.WillSkipCount++;
            }
        }

        preview.DetectedLocations = [.. locations.OrderBy(x => x)];
        return preview;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildCustomersPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto { EntityType = DataSyncEntityType.Customers };
        HashSet<string> existingEmails;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingEmails = await scope.ExecuteWithContextAsync(async db =>
            {
                var emails = await db.Customers.AsNoTracking()
                    .Where(c => !string.IsNullOrWhiteSpace(c.Email))
                    .Select(c => c.Email)
                    .ToListAsync(cancellationToken);
                return new HashSet<string>(emails, StringComparer.OrdinalIgnoreCase);
            });
            scope.Complete();
        }

        var batchSeenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var email = row.Get("Email");
            if (string.IsNullOrWhiteSpace(email))
            {
                preview.BlankEmailCustomerCount++;
                if (importOptions.MissingEmailPolicy == DataSyncMissingEmailPolicy.SynthesizePlaceholder)
                {
                    email = DataSyncHelpers.SynthesizeMissingEmail(
                        row.Get("ExternalId"), row.Get("Phone"), row.Get("FirstName"), row.Get("LastName"), row.RowNumber);
                }
                else
                {
                    preview.WillSkipCount++;
                    continue;
                }
            }

            if (existingEmails.Contains(email) || !batchSeenEmails.Add(email))
            {
                if (importOptions.UpdateMode == DataSyncUpdateMode.CreateOnly)
                {
                    preview.WillSkipCount++;
                }
                else
                {
                    preview.WillUpdateCount++;
                }
            }
            else
            {
                preview.WillCreateCount++;
            }
        }

        preview.HistoricalSafetyGuarantees.Add("Customer import is notification-free (zero welcome emails or webhooks triggered).");
        return preview;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildOrdersPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto { EntityType = DataSyncEntityType.Orders };
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);

        Dictionary<string, ExistingOrderSyncSnapshot> existingInvoices;
        HashSet<string> existingCustomerEmails;
        HashSet<string> existingSkus;
        Dictionary<string, Guid> catalogTitleLookup;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (existingInvoices, existingCustomerEmails, existingSkus, catalogTitleLookup) = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoiceSnapshots = new Dictionary<string, ExistingOrderSyncSnapshot>(StringComparer.OrdinalIgnoreCase);

                var rawInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .AsSplitQuery()
                    .Select(i => new
                    {
                        i.Id,
                        i.InvoiceNumber,
                        i.Source,
                        i.IsCancelled,
                        i.Total,
                        Orders = i.Orders!.Select(o => new
                        {
                            o.Status,
                            Shipments = o.Shipments!.Select(s => new
                            {
                                s.Status,
                                s.TrackingNumber,
                                s.TrackingUrl,
                                s.Carrier,
                                s.ExtendedData
                            }).ToList()
                        }).ToList(),
                        Payments = i.Payments!.Select(p => new
                        {
                            p.PaymentSuccess,
                            p.PaymentType,
                            p.Amount
                        }).ToList()
                    })
                    .ToListAsync(cancellationToken);

                foreach (var inv in rawInvoices)
                {
                    if (string.IsNullOrWhiteSpace(inv.InvoiceNumber))
                    {
                        continue;
                    }

                    var firstOrder = inv.Orders.FirstOrDefault();
                    var firstShipment = firstOrder?.Shipments.FirstOrDefault();
                    var trackingNumbers = firstOrder?.Shipments
                        .Where(s => !string.IsNullOrWhiteSpace(s.TrackingNumber))
                        .Select(s => s.TrackingNumber!.Trim())
                        .ToList();
                    var hasUndeliveredShipments = firstOrder?.Shipments.Any(s => s.Status != ShipmentStatus.Delivered) ?? false;
                    var externalFulfillmentIds = firstOrder?.Shipments
                        .Select(s => s.ExtendedData != null &&
                                     s.ExtendedData.TryGetValue(OrderDataSyncProcessor.ExternalFulfillmentIdExtendedDataKey, out var extIdObj)
                            ? extIdObj.UnwrapJsonElement()?.ToString()?.Trim()
                            : null)
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Select(id => id!)
                        .ToList();
                    var paidTotal = inv.Payments
                        .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                        .Sum(p => p.Amount);
                    var refundedTotal = inv.Payments
                        .Where(p => p.PaymentSuccess && p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                        .Sum(p => Math.Abs(p.Amount));
                    var hasSuccessfulPayment = inv.Payments.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment);

                    invoiceSnapshots.TryAdd(
                        inv.InvoiceNumber,
                        new ExistingOrderSyncSnapshot(
                            InvoiceId: inv.Id,
                            InvoiceNumber: inv.InvoiceNumber,
                            IsImported: string.Equals(inv.Source?.Type, Constants.InvoiceSources.Import, StringComparison.OrdinalIgnoreCase),
                            IsCancelled: inv.IsCancelled,
                            Total: inv.Total,
                            PrimaryOrderStatus: firstOrder?.Status,
                            HasOrders: inv.Orders.Count > 0,
                            HasShipments: (firstOrder?.Shipments.Count ?? 0) > 0,
                            PrimaryShipmentStatus: firstShipment?.Status,
                            PrimaryTrackingNumber: firstShipment?.TrackingNumber,
                            PrimaryTrackingUrl: firstShipment?.TrackingUrl,
                            PrimaryCarrier: firstShipment?.Carrier,
                            ExistingPaidTotal: paidTotal,
                            ExistingRefundedTotal: refundedTotal,
                            HasSuccessfulPayment: hasSuccessfulPayment,
                            ExistingTrackingNumbers: trackingNumbers,
                            ExistingShipmentCount: firstOrder?.Shipments.Count ?? 0,
                            HasUndeliveredShipments: hasUndeliveredShipments,
                            ExistingExternalFulfillmentIds: externalFulfillmentIds));
                }

                var emails = new HashSet<string>(
                    await db.Customers.AsNoTracking().Select(c => c.Email).ToListAsync(cancellationToken),
                    StringComparer.OrdinalIgnoreCase);

                var productQuery = db.Products.AsNoTracking().Include(p => p.ProductRoot).AsQueryable();
                if (allowedProductRootIds != null)
                {
                    productQuery = allowedProductRootIds.Count == 0
                        ? productQuery.Where(_ => false)
                        : productQuery.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                var products = await productQuery
                    .Select(p => new { p.Id, p.Sku, p.Name, RootName = p.ProductRoot.RootName })
                    .ToListAsync(cancellationToken);

                var skus = new HashSet<string>(
                    products.Where(p => !string.IsNullOrWhiteSpace(p.Sku)).Select(p => p.Sku!),
                    StringComparer.OrdinalIgnoreCase);

                var titleLookup = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in products)
                {
                    var key1 = DataSyncHelpers.NormalizeCatalogLookupKey($"{p.RootName} {p.Name}");
                    if (!string.IsNullOrEmpty(key1))
                    {
                        titleLookup.TryAdd(key1, p.Id);
                    }

                    var key2 = DataSyncHelpers.NormalizeCatalogLookupKey(p.Name);
                    if (!string.IsNullOrEmpty(key2))
                    {
                        titleLookup.TryAdd(key2, p.Id);
                    }
                }

                return (invoiceSnapshots, emails, skus, titleLookup);
            });
            scope.Complete();
        }

        var grouped = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("OrderNumber")))
            .GroupBy(r => r.Get("OrderNumber")!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (grouped.Count > 0)
        {
            var orderedNums = grouped.Select(g => g.Key).ToList();
            preview.OrderNumberRange = orderedNums.Count == 1
                ? orderedNums[0]
                : $"{orderedNums[^1]} .. {orderedNums[0]}";
        }

        var linkedCustomers = 0;
        var autoCreateCustomers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalLineItems = 0;
        var anyNonZeroTax = false;
        var anyTaxableLine = false;
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var rawOrderNumber = group.Key.Trim();
            var orderNumber = OrderDataSyncResyncHelper.ResolveInvoiceNumber(rawOrderNumber, importOptions);
            var groupRows = group.ToList();
            var primary = groupRows[0];

            if (existingInvoices.TryGetValue(orderNumber, out var existingSnapshot))
            {
                if (OrderDataSyncResyncHelper.HasPendingResyncChanges(existingSnapshot, groupRows, importOptions))
                {
                    preview.WillUpdateCount++;
                }
                else
                {
                    preview.WillSkipCount++;
                }
            }
            else
            {
                preview.WillCreateCount++;
            }

            if (primary.Get("Location") is string loc && !string.IsNullOrWhiteSpace(loc))
            {
                locations.Add(loc);
            }

            var email = primary.Get("Email");
            if (!string.IsNullOrWhiteSpace(email) && existingCustomerEmails.Contains(email))
            {
                linkedCustomers++;
            }
            else
            {
                var syntheticKey = email ?? $"phone:{primary.Get("Phone") ?? orderNumber}";
                autoCreateCustomers.Add(syntheticKey);
            }

            var taxes = primary.GetDecimal("Taxes") ?? 0m;
            if (taxes > 0m)
            {
                anyNonZeroTax = true;
            }

            var financial = (primary.Get("FinancialStatus") ?? string.Empty).Trim().ToLowerInvariant();
            var fulfillment = (primary.Get("FulfillmentStatus") ?? string.Empty).Trim().ToLowerInvariant();
            var total = primary.GetDecimal("Total") ?? 0m;
            var outstanding = primary.GetDecimal("OutstandingBalance") ?? 0m;
            var refunded = primary.GetDecimal("RefundedAmount") ?? 0m;

            if ((financial == "paid" && Math.Abs(outstanding) >= 0.01m) ||
                (financial == "refunded" && total > 0m && Math.Abs(refunded - total) >= 0.01m))
            {
                preview.FxDriftOrderCount++;
            }

            if (financial == "paid" &&
                string.IsNullOrWhiteSpace(primary.Get("CancelledAt")) &&
                (string.IsNullOrWhiteSpace(fulfillment) || fulfillment == "unfulfilled"))
            {
                if (preview.OpenUnfulfilledPaidOrders.Count < 20)
                {
                    preview.OpenUnfulfilledPaidOrders.Add(orderNumber);
                }
            }

            foreach (var lineRow in group)
            {
                var lineName = lineRow.Get("LineitemName");
                if (string.IsNullOrWhiteSpace(lineName))
                {
                    continue;
                }

                totalLineItems++;
                if (lineRow.GetBool("LineitemTaxable") == true)
                {
                    anyTaxableLine = true;
                }

                var sku = lineRow.Get("LineitemSku");
                if (!string.IsNullOrWhiteSpace(sku) && existingSkus.Contains(sku))
                {
                    preview.SkuMatchedLineItemCount++;
                }
                else if (TryMatchByNormalizedTitle(lineName, catalogTitleLookup, out _))
                {
                    preview.LegacyTitleMatchedLineItemCount++;
                }
                else
                {
                    preview.UnmatchedHistoricalLineItemCount++;
                }
            }
        }

        preview.DetectedLocations = [.. locations.OrderBy(x => x)];
        preview.AutoCreateCustomerCount = autoCreateCustomers.Count;
        preview.CustomerLinkRatePercent = grouped.Count > 0
            ? Math.Round((decimal)linkedCustomers / grouped.Count * 100m, 1)
            : 100m;

        var totalMatchedLines = preview.SkuMatchedLineItemCount + preview.LegacyTitleMatchedLineItemCount;
        preview.ProductLineItemLinkRatePercent = totalLineItems > 0
            ? Math.Round((decimal)totalMatchedLines / totalLineItems * 100m, 1)
            : 100m;

        preview.DetectedOrderTaxMode = anyNonZeroTax
            ? "Tax-Exclusive (separate tax amounts detected)"
            : anyTaxableLine
                ? "Tax-Inclusive / Zero-Tax (Taxes = 0.00 across taxable items)"
                : "Zero-Tax";

        preview.HistoricalSafetyGuarantees.Add("Zero customer emails, webhooks, or 3PL fulfilment submissions will fire.");
        preview.HistoricalSafetyGuarantees.Add("Zero warehouse stock mutations (historical orders do not decrement live inventory).");
        preview.HistoricalSafetyGuarantees.Add("Unpaid expiration & invoice reminder jobs will ignore all imported invoices (BasketId = null, DueDate = null).");
        preview.HistoricalSafetyGuarantees.Add("Re-importing orders syncs forward lifecycle updates (status, shipments, tracking, payments, refunds, cancellations) on previously imported orders only; live checkout orders and line-item totals are never altered.");
        preview.HistoricalSafetyGuarantees.Add("Full run rollback ('Revert Run') is recorded for every newly imported invoice.");

        return preview;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildShippingPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto { EntityType = DataSyncEntityType.Shipping };
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);

        Dictionary<string, Guid> warehousesByName;
        HashSet<Guid> allowedWarehouseIdSet;
        Guid defaultWarehouseId;
        HashSet<(Guid WarehouseId, string OptionKey)> existingOptionKeys;
        List<(Guid Id, Guid WarehouseId, string Name, int DaysFrom, int DaysTo, bool IsNextDay)> existingOptionDetails;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (warehousesByName, allowedWarehouseIdSet, defaultWarehouseId, existingOptionKeys, existingOptionDetails) = await scope.ExecuteWithContextAsync(async db =>
            {
                var whQuery = db.Warehouses.AsNoTracking();
                if (allowedWarehouseIds != null)
                {
                    whQuery = allowedWarehouseIds.Count == 0
                        ? whQuery.Where(_ => false)
                        : whQuery.Where(w => allowedWarehouseIds.Contains(w.Id));
                }

                var whs = await whQuery
                    .OrderBy(w => w.Name)
                    .Select(w => new { w.Id, w.Name })
                    .ToListAsync(cancellationToken);

                var whIdSet = whs.Select(w => w.Id).ToHashSet();
                var byName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                foreach (var w in whs)
                {
                    if (!string.IsNullOrWhiteSpace(w.Name))
                    {
                        byName.TryAdd(w.Name.Trim(), w.Id);
                    }
                }

                var defWhId = importOptions.DefaultWarehouseId.HasValue && whIdSet.Contains(importOptions.DefaultWarehouseId.Value)
                    ? importOptions.DefaultWarehouseId.Value
                    : whs.FirstOrDefault()?.Id ?? Guid.Empty;

                var existingOpts = await db.ShippingOptions.AsNoTracking()
                    .Where(o => whIdSet.Contains(o.WarehouseId) && o.Name != null)
                    .Select(o => new { o.Id, o.WarehouseId, o.Name, o.DaysFrom, o.DaysTo, o.IsNextDay })
                    .ToListAsync(cancellationToken);

                var optSet = existingOpts
                    .Select(o => (o.WarehouseId, o.Name!.Trim().ToUpperInvariant()))
                    .ToHashSet();

                var optDetails = existingOpts
                    .Select(o => (o.Id, o.WarehouseId, o.Name!, o.DaysFrom, o.DaysTo, o.IsNextDay))
                    .ToList();

                return (byName, whIdSet, defWhId, optSet, optDetails);
            });
            scope.Complete();
        }

        var existingByIdSet = existingOptionDetails
            .Select(o => (o.WarehouseId, o.Id))
            .ToHashSet();
        var existingByNameAndTransit = existingOptionDetails
            .Select(o => (o.WarehouseId, o.Name!.Trim().ToUpperInvariant(), o.IsNextDay ? 1 : o.DaysFrom, o.IsNextDay ? 1 : o.DaysTo, o.IsNextDay))
            .ToHashSet();

        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var carrierOnlyCount = 0;

        var rowsWithWh = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("OptionName")))
            .Select(r =>
            {
                var loc = r.Get("Location")?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(loc))
                {
                    locations.Add(loc);
                }

                Guid resolvedWhId;
                if (!string.IsNullOrEmpty(loc) &&
                    importOptions.LocationWarehouseMap.TryGetValue(loc, out var mappedId) &&
                    allowedWarehouseIdSet.Contains(mappedId))
                {
                    resolvedWhId = mappedId;
                }
                else if (!string.IsNullOrEmpty(loc) && warehousesByName.TryGetValue(loc, out var exactId))
                {
                    resolvedWhId = exactId;
                }
                else if (!string.IsNullOrEmpty(loc) && importOptions.CreateMissingWarehouses)
                {
                    resolvedWhId = Guid.Empty;
                }
                else
                {
                    resolvedWhId = defaultWarehouseId;
                }

                var optKey = r.Get("OptionKey")?.Trim();
                return (
                    WarehouseId: resolvedWhId,
                    OptionName: DataSyncHelpers.Truncate(r.Get("OptionName")!.Trim(), 200)!,
                    OptionKey: string.IsNullOrWhiteSpace(optKey) ? null : optKey,
                    Row: r);
            })
            .ToList();

        var grouped = ShippingDataSyncProcessor.BuildOptionGroups(rowsWithWh);
        var incomingCountByName = grouped
            .GroupBy(g => (g.WarehouseId, g.OptionName.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Count());

        foreach (var group in grouped)
        {
            var actionable = group.Rows
                .Where(r => ShippingDataSyncProcessor.NormalizeRateType(r.Get("RateType")) != "carrier_calculated")
                .ToList();
            if (actionable.Count == 0)
            {
                carrierOnlyCount++;
                preview.WillSkipCount++;
                continue;
            }

            if (group.WarehouseId == Guid.Empty && !importOptions.CreateMissingWarehouses)
            {
                preview.WillSkipCount++;
                continue;
            }

            var firstActionable = actionable.FirstOrDefault(r => ShippingDataSyncProcessor.NormalizeRateType(r.Get("RateType")) != "exclude")
                ?? actionable[0];
            var isNextDay = firstActionable.GetBool("IsNextDay") ?? false;
            var rawDaysFrom = firstActionable.GetInt("DaysFrom");
            var rawDaysTo = firstActionable.GetInt("DaysTo");
            var daysFrom = isNextDay ? 1 : (rawDaysFrom is > 0 ? rawDaysFrom.Value : 3);
            var daysTo = isNextDay ? 1 : (rawDaysTo is > 0 ? Math.Max(daysFrom, rawDaysTo.Value) : Math.Max(daysFrom, 5));
            var normalizedName = group.OptionName.ToUpperInvariant();

            var isExisting = group.WarehouseId != Guid.Empty && (
                (!string.IsNullOrWhiteSpace(group.OptionKey) && Guid.TryParse(group.OptionKey, out var parsedId) && existingByIdSet.Contains((group.WarehouseId, parsedId))) ||
                existingByNameAndTransit.Contains((group.WarehouseId, normalizedName, daysFrom, daysTo, isNextDay)) ||
                (incomingCountByName.GetValueOrDefault((group.WarehouseId, normalizedName), 1) == 1 && existingOptionKeys.Contains((group.WarehouseId, normalizedName))));

            if (isExisting)
            {
                if (importOptions.UpdateMode == DataSyncUpdateMode.CreateOnly)
                {
                    preview.WillSkipCount++;
                }
                else
                {
                    preview.WillUpdateCount++;
                }
            }
            else
            {
                preview.WillCreateCount++;
            }
        }

        preview.DetectedLocations = [.. locations.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];

        if (carrierOnlyCount > 0)
        {
            preview.Warnings.Add($"{carrierOnlyCount} carrier-calculated shipping option(s) will be skipped — configure live carriers under Settings > Shipping Providers.");
        }

        preview.HistoricalSafetyGuarantees.Add("Existing postcode rules and delivery-date schedules on updated shipping options are preserved.");
        preview.HistoricalSafetyGuarantees.Add("Shipping quote cache is invalidated automatically after import so checkout rates update immediately.");
        preview.HistoricalSafetyGuarantees.Add("Full run rollback ('Revert Run') removes newly created shipping options (skipping any already used by orders).");

        return preview;
    }

    private static int ValidateReviews(
        List<DataSyncMappedRow> rows,
        List<DataSyncIssueDto> issues)
    {
        var validCount = 0;
        var missingProductRefCount = 0;
        var spamOrHiddenCount = 0;

        foreach (var row in rows)
        {
            var rating = row.GetInt("Rating");
            if (!rating.HasValue || rating.Value is < 1 or > 5)
            {
                AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_review_rating",
                    "Rating must be an integer between 1 and 5.",
                    rowNumber: row.RowNumber, field: "Rating", rawValue: row.Get("Rating"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.Get("Body")) && string.IsNullOrWhiteSpace(row.Get("Title")))
            {
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "empty_review_body",
                    "Review row has no body or title and will be skipped.",
                    rowNumber: row.RowNumber, field: "Body");
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.Get("ProductHandle")) &&
                string.IsNullOrWhiteSpace(row.Get("ProductSku")) &&
                string.IsNullOrWhiteSpace(row.Get("ExternalProductId")))
            {
                missingProductRefCount++;
                AddIssue(issues, DataSyncIssueSeverity.Warning, DataSyncStage.Validation, "missing_review_product_identifier",
                    "Row has no ProductHandle, ProductSku, or ExternalProductId and cannot be linked to a product.",
                    rowNumber: row.RowNumber, field: "ProductHandle");
                continue;
            }

            var status = Processors.ReviewDataSyncProcessor.ResolveReviewStatus(row.Get("Curated"), row.Get("Status"));
            if (status is Reviews.Models.ReviewStatus.Spam or Reviews.Models.ReviewStatus.Rejected)
            {
                spamOrHiddenCount++;
            }

            validCount++;
        }

        if (spamOrHiddenCount > 0)
        {
            AddIssue(issues, DataSyncIssueSeverity.Info, DataSyncStage.Validation, "quarantined_reviews_detected",
                $"{spamOrHiddenCount} spam, hidden, or archived review(s) will be imported as quarantined (never auto-published).");
        }

        return validCount;
    }

    private async Task<DataSyncDryRunPreviewDto> BuildReviewsPreviewAsync(
        List<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto importOptions,
        CancellationToken cancellationToken)
    {
        var preview = new DataSyncDryRunPreviewDto
        {
            EntityType = DataSyncEntityType.Reviews
        };

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);

        HashSet<string> knownHandles = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> knownSkus = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> existingExternalIds = new(StringComparer.OrdinalIgnoreCase);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                var rootQuery = db.RootProducts.AsNoTracking();
                if (allowedProductRootIds != null)
                {
                    rootQuery = allowedProductRootIds.Count == 0
                        ? rootQuery.Where(_ => false)
                        : rootQuery.Where(r => allowedProductRootIds.Contains(r.Id));
                }

                var roots = await rootQuery
                    .Select(r => new
                    {
                        r.RootUrl,
                        r.ExtendedData,
                        Skus = r.Products.Select(p => p.Sku).ToList()
                    })
                    .ToListAsync(cancellationToken);

                foreach (var root in roots)
                {
                    if (!string.IsNullOrWhiteSpace(root.RootUrl))
                    {
                        knownHandles.Add(Processors.ReviewDataSyncProcessor.NormalizeHandle(root.RootUrl));
                    }

                    if (root.ExtendedData != null &&
                        root.ExtendedData.TryGetValue("Shopify:Handle", out var sh))
                    {
                        var val = sh?.UnwrapJsonElement()?.ToString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            knownHandles.Add(Processors.ReviewDataSyncProcessor.NormalizeHandle(val));
                        }
                    }

                    foreach (var sku in root.Skus)
                    {
                        if (!string.IsNullOrWhiteSpace(sku))
                        {
                            knownSkus.Add(sku.Trim());
                        }
                    }
                }

                var extIds = await db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.ExternalReviewId != null)
                    .Select(r => r.ExternalReviewId!)
                    .ToListAsync(cancellationToken);

                foreach (var id in extIds)
                {
                    existingExternalIds.Add(id);
                }

                return true;
            });
            scope.Complete();
        }

        var unmatchedProducts = 0;
        var photoUrlCount = 0;
        var spamCount = 0;

        foreach (var row in rows)
        {
            var rating = row.GetInt("Rating");
            if (!rating.HasValue || rating.Value is < 1 or > 5)
            {
                preview.WillSkipCount++;
                continue;
            }

            var handle = Processors.ReviewDataSyncProcessor.NormalizeHandle(row.Get("ProductHandle"));
            var sku = row.Get("ProductSku")?.Trim();
            var matched = (!string.IsNullOrEmpty(handle) && knownHandles.Contains(handle)) ||
                          (!string.IsNullOrEmpty(sku) && knownSkus.Contains(sku));

            if (!matched)
            {
                unmatchedProducts++;
                preview.WillSkipCount++;
                continue;
            }

            photoUrlCount += Processors.ReviewDataSyncProcessor.SplitPictureUrls(row.Get("PictureUrls")).Count;

            var status = Processors.ReviewDataSyncProcessor.ResolveReviewStatus(row.Get("Curated"), row.Get("Status"));
            if (status is Reviews.Models.ReviewStatus.Spam or Reviews.Models.ReviewStatus.Rejected)
            {
                spamCount++;
            }

            var extId = row.Get("ExternalReviewId")?.Trim();
            if (!string.IsNullOrWhiteSpace(extId) && existingExternalIds.Contains(extId))
            {
                if (importOptions.UpdateMode == DataSyncUpdateMode.CreateOnly)
                {
                    preview.WillSkipCount++;
                }
                else
                {
                    preview.WillUpdateCount++;
                }
            }
            else
            {
                preview.WillCreateCount++;
            }
        }

        if (unmatchedProducts > 0)
        {
            preview.Warnings.Add($"{unmatchedProducts} review(s) did not match any existing product handle or SKU and will be skipped.");
        }

        if (spamCount > 0)
        {
            preview.Warnings.Add($"{spamCount} spam/hidden/archived review(s) will be quarantined and never published on the storefront.");
        }

        if (photoUrlCount > 0)
        {
            preview.HistoricalSafetyGuarantees.Add(
                importOptions.LocalizeReviewPhotos
                    ? $"{photoUrlCount} customer review photo(s) will be downloaded & localized into Umbraco Media (SSRF-validated)."
                    : $"{photoUrlCount} customer review photo URL(s) will be referenced externally (enable photo localization to copy off third-party CDNs).");
        }

        preview.HistoricalSafetyGuarantees.Add("IP address columns (such as Judge.me ip_address) are explicitly ignored and never stored.");
        preview.HistoricalSafetyGuarantees.Add("Reviewer emails are cross-matched against imported Merchello orders to preserve Verified Buyer badges.");
        preview.HistoricalSafetyGuarantees.Add("Full run rollback ('Revert Run') cleanly removes newly imported reviews and refreshes storefront rating caches.");

        return preview;
    }

    internal static bool TryMatchByNormalizedTitle(
        string lineItemName,
        IReadOnlyDictionary<string, Guid> catalogTitleLookup,
        out Guid productId)
    {
        var fullKey = DataSyncHelpers.NormalizeCatalogLookupKey(lineItemName);
        if (!string.IsNullOrEmpty(fullKey) && catalogTitleLookup.TryGetValue(fullKey, out productId))
        {
            return true;
        }

        // Shopify joins "Product Title - Option1 / Option2" or "Product Title - Size"
        // Try matching after stripping " - " punctuation differences
        var dashIdx = lineItemName.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            var titlePart = lineItemName[..dashIdx];
            var variantPart = lineItemName[(dashIdx + 3)..];
            var combined = DataSyncHelpers.NormalizeCatalogLookupKey($"{titlePart} {variantPart}");
            if (!string.IsNullOrEmpty(combined) && catalogTitleLookup.TryGetValue(combined, out productId))
            {
                return true;
            }

            // Also handle reversed option order "Brown / A2" vs "A2 / Brown"
            if (variantPart.Contains('/'))
            {
                var parts = variantPart.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2)
                {
                    var swapped = DataSyncHelpers.NormalizeCatalogLookupKey($"{titlePart} {parts[1]} {parts[0]}");
                    if (!string.IsNullOrEmpty(swapped) && catalogTitleLookup.TryGetValue(swapped, out productId))
                    {
                        return true;
                    }
                }
            }
        }

        productId = Guid.Empty;
        return false;
    }

    private static void ValidateNonNegativeDecimal(
        DataSyncMappedRow row,
        string entityKey,
        string field,
        List<DataSyncIssueDto> issues)
    {
        var raw = row.Get(field);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var parsed = row.GetDecimal(field);
        if (!parsed.HasValue)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_decimal",
                $"Field '{field}' value '{raw}' is not a valid decimal number.",
                rowNumber: row.RowNumber, entityKey: entityKey, field: field, rawValue: raw,
                autoFixCode: DataSyncAutoFixCodes.StripCurrencySymbols);
        }
        else if (parsed.Value < 0m)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "negative_decimal",
                $"Field '{field}' cannot be negative ({parsed.Value}).",
                rowNumber: row.RowNumber, entityKey: entityKey, field: field, rawValue: raw);
        }
    }

    private static void ValidateRawNonNegativeDecimal(
        DataSyncMappedRow row,
        string entityKey,
        string rawHeader,
        List<DataSyncIssueDto> issues)
    {
        var raw = row.RawRow[rawHeader]?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "invalid_decimal",
                $"Column '{rawHeader}' value '{raw}' is not a valid decimal number.",
                rowNumber: row.RowNumber, entityKey: entityKey, field: rawHeader, rawValue: raw,
                autoFixCode: DataSyncAutoFixCodes.StripCurrencySymbols);
        }
        else if (parsed < 0m)
        {
            AddIssue(issues, DataSyncIssueSeverity.Error, DataSyncStage.Validation, "negative_decimal",
                $"Column '{rawHeader}' cannot be negative ({parsed}).",
                rowNumber: row.RowNumber, entityKey: entityKey, field: rawHeader, rawValue: raw);
        }
    }

    private static void ValidateMaxLength(
        DataSyncMappedRow row,
        string entityKey,
        string field,
        int maxLength,
        bool truncateEnabled,
        List<DataSyncIssueDto> issues)
    {
        var val = row.Get(field);
        if (string.IsNullOrEmpty(val) || val.Length <= maxLength)
        {
            return;
        }

        var severity = truncateEnabled ? DataSyncIssueSeverity.Info : DataSyncIssueSeverity.Warning;
        AddIssue(issues, severity, DataSyncStage.Validation, "max_length_exceeded",
            $"Field '{field}' length ({val.Length}) exceeds column max length ({maxLength}).",
            rowNumber: row.RowNumber, entityKey: entityKey, field: field,
            rawValue: val.Length > 60 ? val[..57] + "..." : val,
            suggestedValue: val[..maxLength],
            autoFixCode: DataSyncAutoFixCodes.TruncateMaxLength);
    }

    private static void ValidateImageUrlCached(
        DataSyncMappedRow row,
        string handle,
        string field,
        Dictionary<string, (bool Valid, string Error)> hostCache,
        bool continueOnFailure,
        List<DataSyncIssueDto> issues)
    {
        var url = row.Get(field);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (!parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            AddIssue(issues, continueOnFailure ? DataSyncIssueSeverity.Warning : DataSyncIssueSeverity.Error,
                DataSyncStage.Images, "invalid_image_url",
                $"Invalid image URL '{url}'. Must be an absolute HTTP/HTTPS URL.",
                rowNumber: row.RowNumber, entityKey: handle, field: field, rawValue: url);
            return;
        }

        var host = parsed.DnsSafeHost;
        if (!hostCache.TryGetValue(host, out var cached))
        {
            var valid = UrlSecurityValidator.TryValidatePublicHttpUrl(url, requireHttps: false, out _, out var err);
            cached = (valid, err);
            hostCache[host] = cached;
        }

        if (!cached.Valid)
        {
            AddIssue(issues, continueOnFailure ? DataSyncIssueSeverity.Warning : DataSyncIssueSeverity.Error,
                DataSyncStage.Images, "blocked_image_host",
                $"Image host '{host}' rejected: {cached.Error}",
                rowNumber: row.RowNumber, entityKey: handle, field: field, rawValue: url);
        }
    }

    private static void AddIssue(
        List<DataSyncIssueDto> issues,
        DataSyncIssueSeverity severity,
        DataSyncStage stage,
        string code,
        string message,
        int? rowNumber = null,
        string? entityKey = null,
        string? field = null,
        string? rawValue = null,
        string? suggestedValue = null,
        string? autoFixCode = null)
    {
        issues.Add(new DataSyncIssueDto
        {
            Id = Guid.NewGuid(),
            Severity = severity,
            SeverityLabel = DataSyncHelpers.GetSeverityLabel(severity),
            SeverityCssClass = DataSyncHelpers.GetSeverityCssClass(severity),
            Stage = stage,
            Code = code,
            Message = message,
            RowNumber = rowNumber,
            EntityKey = entityKey,
            Field = field,
            RawValue = rawValue,
            SuggestedValue = suggestedValue,
            AutoFixCode = autoFixCode,
            DateCreatedUtc = DateTime.UtcNow
        });
    }

    private static string? GetAutoFixLabel(string? code) =>
        code switch
        {
            DataSyncAutoFixCodes.RepairMojibake => "Repair mojibake",
            DataSyncAutoFixCodes.CleanInvisibleUnicode => "Clean invisible spaces",
            DataSyncAutoFixCodes.StripLeadingApostrophes => "Strip leading apostrophes",
            DataSyncAutoFixCodes.StripCurrencySymbols => "Strip currency symbols",
            DataSyncAutoFixCodes.TruncateMaxLength => "Auto-truncate to max length",
            DataSyncAutoFixCodes.NormalizeOptionValues => "Normalize option labels",
            DataSyncAutoFixCodes.SynthesizeMissingEmails => "Synthesize placeholder emails",
            DataSyncAutoFixCodes.LocalizeBodyHtmlImages => "Localize HTML images",
            _ => null
        };

    private Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(CancellationToken cancellationToken) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
}
