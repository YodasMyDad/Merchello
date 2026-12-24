using System.Text;
using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Stages an uncommitted DataSync product or inventory import session for human review and Commit in Backoffice.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.StageProductImport,
    "Stage Merchello Product Import (DataSync)",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupStage,
    Tags = ["merchello", "datasync", "import", "products", "stage"])]
public sealed class StageProductImportTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StageProductImportArgs>
{
    public override string Description =>
        "Stages products or inventory into a validated, UNCOMMITTED DataSyncSession (max 500 rows / 5 MB) and returns the Backoffice Import & Export review URL where the merchant inspects rows and starts the import. Never commits live catalog data directly. For existing products, only send the fields to change: a field that is left out of ProductsJson stays as it is. Null or \"\" asks to clear the value, and leaving out a variant or picture of a product asks to remove it. The merchant must confirm both. If the reply has a clearNotice, tell the merchant.";

    protected override string? DescribeInvocation(StageProductImportArgs args) =>
        $"Staging Merchello {args.EntityType} import into DataSync";

    protected override async Task<object> ExecuteAsync(
        StageProductImportArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Write))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Write);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        if (!await MerchelloAIStagingHelper.IsStagingAllowedAsync(scope.ServiceProvider, cancellationToken))
        {
            return MerchelloAIToolResults.InvalidArgument("AI write proposals and import staging are currently disabled.");
        }

        if (!Enum.TryParse<DataSyncEntityType>(args.EntityType, ignoreCase: true, out var entityType) ||
            (entityType != DataSyncEntityType.Products && entityType != DataSyncEntityType.Inventory))
        {
            return MerchelloAIToolResults.InvalidArgument(
                "EntityType must be 'Products' or 'Inventory'. Customer PII and Order imports cannot be staged here.");
        }

        var hasCsv = !string.IsNullOrWhiteSpace(args.CsvText);
        var hasProducts = !string.IsNullOrWhiteSpace(args.ProductsJson);
        if (hasCsv == hasProducts)
        {
            return MerchelloAIToolResults.InvalidArgument("Provide either CsvText or ProductsJson, not both or neither.");
        }

        var rawInput = hasCsv ? args.CsvText! : args.ProductsJson!;
        if (McpOutputFilter.ContainsSecretPattern(rawInput))
        {
            return MerchelloAIToolResults.InvalidArgument("Import payload contained a detected secret pattern and was rejected.");
        }

        byte[] csvBytes;
        if (hasProducts)
        {
            try
            {
                using var doc = JsonDocument.Parse(args.ProductsJson!);
                var built = McpDataSyncCsvBuilder.BuildProductsCsv(doc.RootElement);
                if (!built.Success)
                {
                    return MerchelloAIToolResults.InvalidArgument(built.ErrorMessage ?? "Invalid ProductsJson array.");
                }

                csvBytes = built.CsvBytes;
            }
            catch (JsonException ex)
            {
                return MerchelloAIToolResults.InvalidArgument($"Invalid ProductsJson: {ex.Message}");
            }
        }
        else
        {
            csvBytes = Encoding.UTF8.GetBytes(args.CsvText!);
            if (csvBytes.Length > McpDataSyncCsvBuilder.MaxImportCsvBytes)
            {
                return MerchelloAIToolResults.InvalidArgument("CSV exceeds the 5 MB AI import staging cap.");
            }

            var rowCount = McpDataSyncCsvBuilder.CountCsvDataRows(args.CsvText!);
            if (rowCount <= 0)
            {
                return MerchelloAIToolResults.InvalidArgument("CSV contains no data rows.");
            }

            if (rowCount > McpDataSyncCsvBuilder.MaxRowsPerMcpImport)
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"CSV contains {rowCount} rows, exceeding the {McpDataSyncCsvBuilder.MaxRowsPerMcpImport}-row AI staging cap.");
            }
        }

        if (args.DefaultWarehouseId.HasValue)
        {
            var allowedWarehouseIds = await MerchelloAIStoreScopeHelper.GetAllowedWarehouseIdsAsync(
                scope.ServiceProvider,
                cancellationToken);
            if (allowedWarehouseIds is not null && !allowedWarehouseIds.Contains(args.DefaultWarehouseId.Value))
            {
                return MerchelloAIToolResults.InvalidArgument(
                    $"Warehouse '{args.DefaultWarehouseId.Value}' is not available in the active store.");
            }
        }

        var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
        var (userKey, userName) = authorizer.GetCurrentUser();
        var fileName = string.IsNullOrWhiteSpace(args.FileName)
            ? $"copilot-{entityType.ToString().ToLowerInvariant()}-import.csv"
            : (args.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? args.FileName : $"{args.FileName}.csv");

        await using var stream = new MemoryStream(csvBytes);
        var uploadResult = await dataSyncService.CreateSessionFromUploadAsync(
            new CreateDataSyncUploadSessionParameters
            {
                Content = stream,
                FileName = fileName,
                EntityType = entityType,
                SourceAdapterAlias = args.SourceAdapterAlias,
                RequestedByUserId = userKey?.ToString("D"),
                RequestedByUserName = userName ?? "Umbraco.AI Copilot"
            },
            cancellationToken);

        if (!uploadResult.Success || uploadResult.ResultObject == null)
        {
            var err = uploadResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to stage DataSync import session.";
            return MerchelloAIToolResults.InvalidArgument(MerchelloAIOutputSanitizer.RedactText(err) ?? "Failed to stage DataSync import session.");
        }

        var session = uploadResult.ResultObject;
        if (args.DefaultWarehouseId.HasValue || args.DefaultTaxGroupId.HasValue)
        {
            var options = session.Options ?? new DataSyncImportOptionsDto();
            if (args.DefaultWarehouseId.HasValue) options.DefaultWarehouseId = args.DefaultWarehouseId;
            if (args.DefaultTaxGroupId.HasValue) options.DefaultTaxGroupId = args.DefaultTaxGroupId;
            var upd = await dataSyncService.UpdateSessionAsync(
                session.Id,
                new UpdateDataSyncSessionDto { Options = options },
                cancellationToken);
            if (upd.Success && upd.ResultObject != null)
            {
                session = upd.ResultObject;
            }
        }

        var req = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext?.Request;
        var baseUrl = req != null && req.Host.HasValue ? $"{req.Scheme}://{req.Host}" : string.Empty;
        var reviewPath = $"/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId={session.Id:D}";
        var reviewUrl = string.IsNullOrWhiteSpace(baseUrl) ? reviewPath : $"{baseUrl}{reviewPath}";

        var losses = new DataSyncLossSummary(session.DryRunPreview?.ValuesToClear ?? [], session.DryRunPreview?.RecordsToRemove ?? []);

        return new
        {
            sessionId = session.Id,
            entityType = session.EntityType.ToString(),
            status = session.Status.ToString(),
            totalRows = session.TotalRows,
            validRows = session.Validation?.ValidRowCount ?? session.TotalRows,
            errorCount = session.Validation?.ErrorCount ?? 0,
            warningCount = session.Validation?.WarningCount ?? 0,
            topIssues = (session.Validation?.Issues ?? []).Take(20).Select(i => new
            {
                rowNumber = i.RowNumber,
                severity = i.SeverityLabel,
                code = i.Code,
                field = MerchelloAIOutputSanitizer.WrapText(i.Field),
                message = MerchelloAIOutputSanitizer.WrapText(i.Message)
            }).ToList(),
            valuesToClear = losses.Values.Select(v => new { column = MerchelloAIOutputSanitizer.WrapText(v.Column), count = v.Count }).ToList(),
            recordsToRemove = losses.Removals.Select(r => new { kind = r.Kind.ToString(), count = r.Count }).ToList(),
            clearNotice = losses.IsEmpty
                ? null
                : MerchelloAIOutputSanitizer.WrapText(StageProductImportMcpTool.DescribeLosses(losses)),
            previewWarnings = (session.DryRunPreview?.Warnings ?? []).Select(w => MerchelloAIOutputSanitizer.WrapText(w)).ToList(),
            autoFixCodes = (session.Validation?.Groups ?? [])
                .Where(g => !string.IsNullOrWhiteSpace(g.AutoFixCode))
                .Select(g => g.AutoFixCode!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            reviewPath,
            reviewUrl
        };
    }
}
