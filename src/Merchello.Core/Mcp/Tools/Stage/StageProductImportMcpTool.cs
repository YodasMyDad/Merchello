using System.Text;
using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageProductImportMcpTool(
    IDataSyncService dataSyncService,
    IWarehouseService warehouseService,
    IMerchelloStoreSettingsService storeSettingsService,
    IMcpAuditService auditService,
    IOptionsMonitor<McpOptions> mcpOptions) : IMcpTool
{
    public string Name => "stage_product_import";

    public string Description =>
        "Stages a product or inventory import into an uncommitted DataSyncSession (never commits live catalog data). Accepts either structured JSON products[] or raw csvText (max 500 rows / 5 MB), runs full DataSync validation, and returns sessionId, validation counts, top 20 issues, valuesToClear, recordsToRemove, autoFixCodes, and the Backoffice Import & Export reviewUrl where the merchant reviews and starts the import. For existing products, only send the fields to change: a field that is left out stays as it is. Null or \"\" asks to clear the value, and leaving out a variant or picture of a product asks to remove it. The merchant must confirm both.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"entityType":{"type":"string","enum":["Products","Inventory"],"default":"Products"},"fileName":{"type":"string","description":"Optional filename label (defaults to mcp-products-import.csv)."},"sourceAdapterAlias":{"type":"string","description":"Optional source adapter alias (e.g. shopify-csv, merchello-extended-csv)."},"defaultWarehouseId":{"type":"string"},"warehouseCode":{"type":"string","description":"Optional warehouse code resolved to defaultWarehouseId."},"defaultTaxGroupId":{"type":"string"},"products":{"type":"array","description":"Structured JSON product definitions (converted deterministically to Merchello CSV). For existing products, leave out every field that must stay as it is; null or an empty string asks to clear it.","items":{"type":"object","properties":{"title":{"type":"string"},"handle":{"type":"string"},"description":{"type":"string"},"vendor":{"type":"string"},"productType":{"type":"string"},"collections":{"type":"array","items":{"type":"string"}},"tags":{"type":"array","items":{"type":"string"}},"taxGroup":{"type":"string"},"sku":{"type":"string"},"price":{"type":"number"},"compareAtPrice":{"type":"number"},"cost":{"type":"number"},"stock":{"type":"integer"},"weightKg":{"type":"number"},"hsCode":{"type":"string"},"imageUrls":{"type":"array","items":{"type":"string"}},"optionNames":{"type":"array","items":{"type":"string"}},"variants":{"type":"array","items":{"type":"object"}}}}},"csvText":{"type":"string","description":"Raw UTF-8 CSV content (max 500 rows / 5 MB). Mutually exclusive with products."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["message", "sampleMessage", "entityReference", "originalFileName", "column", "previewWarnings"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (!McpProposalService.IsWriteProposalAllowed(opts, runtime, context.Auth.CredentialKind))
        {
            return McpToolResult.Error("mcp_disabled", "AI write proposals and import staging are currently disabled.");
        }

        var rawArgs = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText();
        if (McpOutputFilter.ContainsSensitiveKeyOrSecret(arguments) || McpOutputFilter.ContainsSecretPattern(rawArgs))
        {
            return McpToolResult.Error(
                "secret_rejected",
                "Never pass API keys, passwords, or secrets through MCP import payloads.");
        }

        // Only allow Products or Inventory via catalog:stage (never Customers PII or Orders!)
        var entityTypeStr = McpToolJsonHelper.GetOptionalString(arguments, "entityType") ?? "Products";
        if (!Enum.TryParse<DataSyncEntityType>(entityTypeStr, ignoreCase: true, out var entityType) ||
            (entityType != DataSyncEntityType.Products && entityType != DataSyncEntityType.Inventory))
        {
            return McpToolResult.Error(
                "forbidden_entity_type",
                "stage_product_import only supports entityType 'Products' or 'Inventory'. Customer PII and Order imports cannot be staged via catalog:stage.");
        }

        JsonElement productsEl = default;
        var hasProducts = arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("products", out productsEl) &&
            productsEl.ValueKind == JsonValueKind.Array;
        var csvText = McpToolJsonHelper.GetOptionalString(arguments, "csvText");
        var hasCsv = !string.IsNullOrWhiteSpace(csvText);

        if (hasProducts == hasCsv)
        {
            return McpToolResult.Error(
                "invalid_params",
                "Provide either 'products' (JSON array) OR 'csvText' (raw CSV string), not both or neither.");
        }

        byte[] csvBytes;
        int rowCount;
        if (hasProducts)
        {
            var built = McpDataSyncCsvBuilder.BuildProductsCsv(productsEl);
            if (!built.Success)
            {
                return McpToolResult.Error("invalid_import_payload", built.ErrorMessage ?? "Invalid structured products payload.");
            }

            csvBytes = built.CsvBytes;
            rowCount = built.RowCount;
        }
        else
        {
            csvBytes = Encoding.UTF8.GetBytes(csvText!);
            if (csvBytes.Length > McpDataSyncCsvBuilder.MaxImportCsvBytes)
            {
                return McpToolResult.Error(
                    "import_too_large",
                    $"CSV exceeds maximum MCP import size of {McpDataSyncCsvBuilder.MaxImportCsvBytes / (1024 * 1024)} MB. Upload directly in Backoffice.");
            }

            rowCount = McpDataSyncCsvBuilder.CountCsvDataRows(csvText!);
            if (rowCount <= 0)
            {
                return McpToolResult.Error("empty_csv", "CSV contains no data rows.");
            }

            if (rowCount > McpDataSyncCsvBuilder.MaxRowsPerMcpImport)
            {
                return McpToolResult.Error(
                    "row_cap_exceeded",
                    $"CSV contains {rowCount} rows, exceeding the MCP batch limit of {McpDataSyncCsvBuilder.MaxRowsPerMcpImport} rows. Split into smaller batches or upload directly in Backoffice.");
            }
        }

        var fileName = McpToolJsonHelper.GetOptionalString(arguments, "fileName")
            ?? (entityType == DataSyncEntityType.Inventory ? "mcp-inventory-import.csv" : "mcp-products-import.csv");
        if (!fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".csv";
        }

        var sourceAdapterAlias = McpToolJsonHelper.GetOptionalString(arguments, "sourceAdapterAlias");
        if (string.Equals(sourceAdapterAlias, "shopify", StringComparison.OrdinalIgnoreCase))
        {
            sourceAdapterAlias = "shopify-csv";
        }
        else if (string.Equals(sourceAdapterAlias, "merchello", StringComparison.OrdinalIgnoreCase))
        {
            sourceAdapterAlias = "merchello-extended-csv";
        }

        await using var stream = new MemoryStream(csvBytes);
        var uploadResult = await dataSyncService.CreateSessionFromUploadAsync(
            new CreateDataSyncUploadSessionParameters
            {
                Content = stream,
                FileName = fileName,
                EntityType = entityType,
                SourceAdapterAlias = sourceAdapterAlias,
                RequestedByUserId = context.Auth.UserKey.ToString("D"),
                RequestedByUserName = context.Auth.UserName
            },
            ct);

        if (!uploadResult.Success || uploadResult.ResultObject == null)
        {
            var err = uploadResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to create DataSync staging session.";
            return McpToolResult.Error("datasync_stage_failed", err);
        }

        var session = uploadResult.ResultObject;

        // Optionally bind defaultWarehouseId / warehouseCode / defaultTaxGroupId on the uncommitted session
        var defaultWarehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "defaultWarehouseId");
        var warehouseCode = McpToolJsonHelper.GetOptionalString(arguments, "warehouseCode");
        if (!defaultWarehouseId.HasValue && !string.IsNullOrWhiteSpace(warehouseCode))
        {
            var warehouses = await warehouseService.GetWarehouses(ct);
            defaultWarehouseId = warehouses.FirstOrDefault(w =>
                string.Equals(w.Code, warehouseCode, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.Name, warehouseCode, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var defaultTaxGroupId = McpToolJsonHelper.GetOptionalGuid(arguments, "defaultTaxGroupId");
        if (defaultWarehouseId.HasValue || defaultTaxGroupId.HasValue)
        {
            var options = session.Options ?? new DataSyncImportOptionsDto();
            if (defaultWarehouseId.HasValue)
            {
                options.DefaultWarehouseId = defaultWarehouseId;
            }

            if (defaultTaxGroupId.HasValue)
            {
                options.DefaultTaxGroupId = defaultTaxGroupId;
            }

            var updated = await dataSyncService.UpdateSessionAsync(
                session.Id,
                new UpdateDataSyncSessionDto { Options = options },
                ct);
            if (updated.Success && updated.ResultObject != null)
            {
                session = updated.ResultObject;
            }
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = session.Id,
            EntityReference = $"DataSync:{entityType}",
            Action = AuditAction.Created,
            ActionDescription = "mcp.datasync.staged",
            UserId = context.Auth.UserKey,
            UserName = context.Auth.UserName,
            ExtendedData = new Dictionary<string, object>
            {
                ["sessionId"] = session.Id.ToString("D"),
                ["entityType"] = entityType.ToString(),
                ["totalRows"] = session.TotalRows,
                ["errorCount"] = session.Validation?.ErrorCount ?? 0,
                ["credentialKind"] = context.Auth.CredentialKind,
                ["credentialId"] = context.Auth.CredentialId
            }
        }, ct);

        return BuildSessionSummaryResult(session, context.BaseUrl);
    }

    /// <summary>
    /// Tells the assistant what it asks the merchant to approve.
    /// </summary>
    public static string DescribeLosses(DataSyncLossSummary losses) =>
        $"This import would clear or remove {losses.Describe()}. " +
        "Tell the merchant this. They must confirm it in step 4 (Dry-Run Diff Preview), or everything stays as it is. Revert cannot restore what is cleared or removed.";

    private static string DescribeRevert(DataSyncEntityType entityType) => entityType == DataSyncEntityType.Inventory
        ? "Revert can restore the previous stock figures after the import."
        : "Revert removes the products that the import creates, but does not restore existing products that it changes.";

    internal static McpToolResult BuildSessionSummaryResult(DataSyncSessionDto session, string baseUrl)
    {
        var reviewPath = $"/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId={session.Id:D}";
        var cleanBase = (baseUrl ?? string.Empty).TrimEnd('/');
        var reviewUrl = string.IsNullOrWhiteSpace(cleanBase) ? reviewPath : $"{cleanBase}{reviewPath}";

        var validation = session.Validation;
        var errorCount = validation?.ErrorCount ?? 0;
        var warningCount = validation?.WarningCount ?? 0;
        var validRows = validation?.ValidRowCount ?? session.TotalRows;

        var topIssues = (validation?.Issues ?? [])
            .Take(20)
            .Select(i => new
            {
                rowNumber = i.RowNumber,
                severity = i.SeverityLabel,
                code = i.Code,
                field = i.Field,
                message = i.Message,
                entityKey = i.EntityKey,
                autoFixCode = i.AutoFixCode
            })
            .ToList();

        var autoFixCodes = (validation?.Groups ?? [])
            .Where(g => !string.IsNullOrWhiteSpace(g.AutoFixCode))
            .Select(g => new { code = g.AutoFixCode!, label = g.AutoFixLabel, affectedCount = g.Count })
            .DistinctBy(x => x.code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var losses = new DataSyncLossSummary(session.DryRunPreview?.ValuesToClear ?? [], session.DryRunPreview?.RecordsToRemove ?? []);
        var nextStep = errorCount > 0
            ? $"Resolve {errorCount} validation error(s) using patch_datasync_session or apply_datasync_autofix, then open {reviewUrl} in Backoffice to review and start the import."
            : $"Validation passed with 0 errors. Open {reviewUrl} in Umbraco Backoffice to review the import grid and start the import. {DescribeRevert(session.EntityType)}";
        if (!losses.IsEmpty)
        {
            nextStep += $" {DescribeLosses(losses)}";
        }

        return McpToolResult.Ok(new
        {
            sessionId = session.Id,
            entityType = session.EntityType.ToString(),
            sourceAdapterAlias = session.SourceAdapterAlias,
            status = session.Status.ToString(),
            originalFileName = session.OriginalFileName,
            totalRows = session.TotalRows,
            distinctEntityCount = session.DistinctEntityCount,
            validRows,
            errorCount,
            warningCount,
            isValid = errorCount == 0,
            topIssues,
            valuesToClear = losses.Values.Select(v => new { column = v.Column, count = v.Count }).ToList(),
            recordsToRemove = losses.Removals.Select(r => new { kind = r.Kind.ToString(), count = r.Count }).ToList(),
            previewWarnings = session.DryRunPreview?.Warnings ?? [],
            autoFixCodes,
            reviewPath,
            reviewUrl,
            nextStep
        });
    }
}
