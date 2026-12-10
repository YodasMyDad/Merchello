using System.Globalization;
using System.Text;
using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

public class DataSyncService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IDataSyncArtifactService artifactService,
    IDataSyncCsvEngine csvEngine,
    IDataSyncValidator validator,
    IEnumerable<IImportSourceAdapter> adapters,
    IEnumerable<IDataSyncEntityProcessor> processors,
    DataSyncSessionFactory sessionFactory,
    DataSyncRunFactory runFactory,
    DataSyncMappingPresetFactory presetFactory,
    IDataSyncQueueSignal queueSignal,
    IDataSyncProgressNotifier progressNotifier,
    IProductService productService,
    IMerchelloStoreSettingsService storeSettingsService,
    IOptions<DataSyncSettings> options,
    ILogger<DataSyncService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly DataSyncSettings _settings = options.Value;
    private readonly List<IImportSourceAdapter> _adapters = adapters.ToList();
    private readonly Dictionary<DataSyncEntityType, IDataSyncEntityProcessor> _processors =
        processors.ToDictionary(p => p.EntityType);

    public async Task<DataSyncMigrationOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var (allowedProductRootIds, allowedWarehouseIds) = await ResolveAllowedCatalogAndWarehouseIdsAsync(cancellationToken);
        var isRestrictedStoreScope = storeContext is { IsMultiStoreActive: true } &&
                                     !storeContext.GetScopeFilter().IsUnrestrictedAllStores;

        using var scope = efCoreScopeProvider.CreateScope();
        var overview = await scope.ExecuteWithContextAsync(async db =>
        {
            var rootQuery = db.RootProducts.AsNoTracking();
            var productQuery = db.Products.AsNoTracking();
            if (allowedProductRootIds != null)
            {
                rootQuery = allowedProductRootIds.Count == 0
                    ? rootQuery.Where(_ => false)
                    : rootQuery.Where(r => allowedProductRootIds.Contains(r.Id));
                productQuery = allowedProductRootIds.Count == 0
                    ? productQuery.Where(_ => false)
                    : productQuery.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
            }

            var rootCount = await rootQuery.CountAsync(cancellationToken);
            var variantCount = await productQuery.CountAsync(cancellationToken);

            var warehouseQuery = db.Warehouses.AsNoTracking();
            if (allowedWarehouseIds != null)
            {
                warehouseQuery = allowedWarehouseIds.Count == 0
                    ? warehouseQuery.Where(_ => false)
                    : warehouseQuery.Where(w => allowedWarehouseIds.Contains(w.Id));
            }

            var warehouses = await warehouseQuery.OrderBy(w => w.Name).Select(w => w.Id).ToListAsync(cancellationToken);

            var scopedInvoices = db.Invoices.AsNoTracking().ApplyStoreScope(storeContext, i => i.StoreId);
            var totalInvoiceCount = await scopedInvoices.CountAsync(cancellationToken);

            int customerCount;
            int addressCount;
            if (isRestrictedStoreScope)
            {
                var storeCustomerIds = scopedInvoices
                    .Select(i => i.CustomerId)
                    .Distinct();
                customerCount = await db.Customers.AsNoTracking()
                    .Where(c => storeCustomerIds.Contains(c.Id))
                    .CountAsync(cancellationToken);
                addressCount = await db.CustomerAddresses.AsNoTracking()
                    .Where(a => storeCustomerIds.Contains(a.CustomerId))
                    .CountAsync(cancellationToken);
            }
            else
            {
                customerCount = await db.Customers.CountAsync(cancellationToken);
                addressCount = await db.CustomerAddresses.CountAsync(cancellationToken);
            }

            var scopedRuns = db.DataSyncRuns.AsNoTracking().ApplyStoreScope(storeContext, r => r.StoreId);
            var recentRuns = await scopedRuns
                .OrderByDescending(r => r.DateCreatedUtc)
                .Take(10)
                .ToListAsync(cancellationToken);

            var scopedRunIds = scopedRuns.Select(r => r.Id);
            var importedInvoiceCount = await db.DataSyncRunRecords.AsNoTracking()
                .Where(r => r.EntityKind == "Invoice" &&
                            r.Action == DataSyncRecordAction.Created &&
                            scopedRunIds.Contains(r.RunId))
                .Select(r => r.EntityId)
                .Distinct()
                .CountAsync(cancellationToken);

            var activeRunEntity = recentRuns.FirstOrDefault(r => r.Status is DataSyncRunStatus.Running or DataSyncRunStatus.Queued);

            return new DataSyncMigrationOverviewDto
            {
                ProductRootCount = rootCount,
                VariantCount = variantCount,
                WarehouseCount = warehouses.Count,
                CustomerCount = customerCount,
                CustomerAddressCount = addressCount,
                TotalInvoiceCount = totalInvoiceCount,
                ImportedInvoiceCount = importedInvoiceCount,
                StoreCurrencyCode = storeSettings.Merchello.StoreCurrencyCode,
                InvoiceNumberPrefix = storeSettings.Merchello.InvoiceNumberPrefix,
                IsSimpleMode = warehouses.Count <= 1,
                DefaultWarehouseId = warehouses.FirstOrDefault(),
                ActiveRun = activeRunEntity != null ? MapRunDto(activeRunEntity) : null,
                RecentRuns = recentRuns.Select(MapRunDto).ToList(),
                Adapters = GetAdapters()
            };
        });
        scope.Complete();

        return overview;
    }

    public List<DataSyncSourceAdapterDto> GetAdapters() =>
        _adapters.Select(a => new DataSyncSourceAdapterDto
        {
            Alias = a.Alias,
            DisplayName = a.DisplayName,
            Description = a.Description,
            SupportedEntities = [.. a.SupportedEntities],
            SupportsApiPull = a.SupportsApiPull,
            SupportsExport = a.SupportsExport
        }).ToList();

    public async Task<CrudResult<DataSyncSessionDto>> CreateSessionFromUploadAsync(
        CreateDataSyncUploadSessionParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        if (parameters.Content == null || string.IsNullOrWhiteSpace(parameters.FileName))
        {
            result.AddErrorMessage("A non-empty CSV/TSV file is required.");
            return result;
        }

        string fileName;
        string filePath;
        long sizeBytes;

        try
        {
            (fileName, filePath, sizeBytes) = await artifactService.SaveSessionArtifactAsync(
                parameters.FileName,
                parameters.Content,
                _settings.MaxCsvBytes,
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            result.AddErrorMessage(ex.Message);
            return result;
        }

        return await InitializeSessionFromArtifactAsync(
            fileName,
            filePath,
            sizeBytes,
            parameters.EntityType,
            parameters.SourceAdapterAlias,
            parameters.RequestedByUserId,
            parameters.RequestedByUserName,
            cancellationToken);
    }

    public async Task<CrudResult<DataSyncSessionDto>> CreateSessionFromShopifyApiAsync(
        ShopifyGraphQlPullRequestDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        var apiAdapter = _adapters.FirstOrDefault(a =>
            string.Equals(a.Alias, ShopifyAdminApiSourceAdapter.AdapterAlias, StringComparison.OrdinalIgnoreCase));

        if (apiAdapter == null)
        {
            result.AddErrorMessage("Shopify Admin GraphQL API adapter is not registered.");
            return result;
        }

        DataSyncTableDocument? doc;
        try
        {
            doc = await apiAdapter.PullFromApiAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Shopify Admin GraphQL API pull failed for entity {EntityType}", request.EntityType);
            result.AddErrorMessage(ex.Message);
            return result;
        }

        if (doc == null || doc.Headers.Count == 0)
        {
            result.AddErrorMessage("Shopify returned no records for the selected entity.");
            return result;
        }

        var suggestedName = $"shopify-api-{request.EntityType.ToString().ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMddHHmmss}.csv";
        var (fileName, filePath, outputStream) = await artifactService.CreateArtifactAsync("sessions", suggestedName, cancellationToken);
        long sizeBytes;
        await using (outputStream)
        {
            await csvEngine.WriteCsvAsync(
                outputStream,
                doc.Headers,
                doc.Rows.Select(r => (IReadOnlyDictionary<string, string?>)r.Values),
                sanitizeFormulas: false,
                cancellationToken);
            sizeBytes = outputStream.Length;
        }

        return await InitializeSessionFromArtifactAsync(
            fileName,
            filePath,
            sizeBytes,
            request.EntityType,
            ShopifyAdminApiSourceAdapter.AdapterAlias,
            requestedByUserId,
            requestedByUserName,
            cancellationToken);
    }

    public async Task<DataSyncSessionDto?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var session = await scope.ExecuteWithContextAsync(async db =>
            await db.DataSyncSessions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken));
        scope.Complete();

        return session != null ? MapSessionDto(session) : null;
    }

    public async Task<CrudResult<DataSyncSessionDto>> UpdateSessionAsync(
        Guid sessionId,
        UpdateDataSyncSessionDto request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();

        DataSyncSession? session;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            session = await readScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken));
            readScope.Complete();
        }

        if (session == null)
        {
            result.AddErrorMessage("Session not found.");
            return result;
        }

        var entityChanged = request.EntityType.HasValue && request.EntityType.Value != session.EntityType;
        var adapterChanged = !string.IsNullOrWhiteSpace(request.SourceAdapterAlias) &&
                             !string.Equals(request.SourceAdapterAlias, session.SourceAdapterAlias, StringComparison.OrdinalIgnoreCase);

        if (request.EntityType.HasValue)
        {
            session.EntityType = request.EntityType.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.SourceAdapterAlias))
        {
            session.SourceAdapterAlias = request.SourceAdapterAlias.Trim();
        }

        var options = request.Options ?? DeserializeOrDefault<DataSyncImportOptionsDto>(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var document = await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage("Session file artifact is no longer available.");
            return result;
        }

        List<DataSyncColumnMappingDto> mappings;
        if (request.ColumnMappings != null && !entityChanged && !adapterChanged)
        {
            mappings = request.ColumnMappings;
        }
        else if (request.ColumnMappings != null)
        {
            mappings = request.ColumnMappings;
        }
        else
        {
            var adapter = ResolveAdapter(session.SourceAdapterAlias);
            mappings = adapter.SuggestMappings(session.EntityType, document.Headers, document.Rows.Take(20).ToList());
        }

        await RevalidateAndPersistSessionAsync(session, document, mappings, options, overrides, cancellationToken);
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncSessions.Update(session);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        result.ResultObject = MapSessionDto(session);
        return result;
    }

    public async Task<CrudResult<DataSyncSessionDto>> PatchSessionCellsAsync(
        Guid sessionId,
        PatchDataSyncCellsDto request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();

        DataSyncSession? session;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            session = await readScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken));
            readScope.Complete();
        }

        if (session == null)
        {
            result.AddErrorMessage("Session not found.");
            return result;
        }

        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var overrideMap = overrides.ToDictionary(
            o => (o.RowNumber, o.ColumnName.Trim().ToLowerInvariant()),
            o => o);

        foreach (var incoming in request.Overrides)
        {
            if (incoming.RowNumber < 2 || string.IsNullOrWhiteSpace(incoming.ColumnName))
            {
                continue;
            }

            var key = (incoming.RowNumber, incoming.ColumnName.Trim().ToLowerInvariant());
            overrideMap[key] = new DataSyncCellOverrideDto
            {
                RowNumber = incoming.RowNumber,
                ColumnName = incoming.ColumnName.Trim(),
                Value = incoming.Value
            };
        }

        overrides = [.. overrideMap.Values];
        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];

        var document = await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage("Session file artifact is no longer available.");
            return result;
        }

        await RevalidateAndPersistSessionAsync(session, document, mappings, options, overrides, cancellationToken);
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncSessions.Update(session);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        result.ResultObject = MapSessionDto(session);
        return result;
    }

    public async Task<CrudResult<DataSyncSessionDto>> ApplyAutoFixAsync(
        Guid sessionId,
        string autoFixCode,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();
        if (string.IsNullOrWhiteSpace(autoFixCode))
        {
            result.AddErrorMessage("Auto-fix code is required.");
            return result;
        }

        DataSyncSession? session;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            session = await readScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken));
            readScope.Complete();
        }

        if (session == null)
        {
            result.AddErrorMessage("Session not found.");
            return result;
        }

        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];

        if (!options.EnabledAutoFixes.Contains(autoFixCode, StringComparer.OrdinalIgnoreCase))
        {
            options.EnabledAutoFixes.Add(autoFixCode);
        }

        switch (autoFixCode.Trim().ToLowerInvariant())
        {
            case DataSyncAutoFixCodes.NormalizeOptionValues:
                options.NormalizeOptionValues = true;
                break;
            case DataSyncAutoFixCodes.LocalizeBodyHtmlImages:
                options.LocalizeBodyHtmlImages = true;
                break;
            case DataSyncAutoFixCodes.SynthesizeMissingEmails:
                options.MissingEmailPolicy = DataSyncMissingEmailPolicy.SynthesizePlaceholder;
                break;
        }

        var document = await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage("Session file artifact is no longer available.");
            return result;
        }

        await RevalidateAndPersistSessionAsync(session, document, mappings, options, overrides, cancellationToken);
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncSessions.Update(session);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        result.ResultObject = MapSessionDto(session);
        return result;
    }

    public async Task<DataSyncGridPageDto?> GetSessionGridPageAsync(
        DataSyncGridQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        DataSyncSession? session;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            session = await scope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == parameters.SessionId, cancellationToken));
            scope.Complete();
        }

        if (session == null)
        {
            return null;
        }

        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];
        var validation = DeserializeOrDefault<DataSyncValidationResultDto>(session.LastValidationJson);

        var document = await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, cancellationToken);
        if (document == null)
        {
            return null;
        }

        var targetToSource = DataSyncMappedRow.BuildTargetMap(mappings);
        var issuesByRow = (validation?.Issues ?? [])
            .Where(i => i.RowNumber.HasValue)
            .GroupBy(i => i.RowNumber!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var keyField = session.EntityType switch
        {
            DataSyncEntityType.Products => "Handle",
            DataSyncEntityType.Inventory => "Sku",
            DataSyncEntityType.Customers => "Email",
            DataSyncEntityType.Orders => "OrderNumber",
            _ => "Handle"
        };

        // Choose mapped columns first (compact, clean grid), plus any remaining columns up to 24
        var mappedHeaders = mappings
            .Where(m => !string.IsNullOrWhiteSpace(m.TargetField))
            .Select(m => m.SourceHeader)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var visibleColumns = mappedHeaders.Count > 0 ? mappedHeaders : document.Headers.Take(24).ToList();

        var filteredRows = new List<DataSyncGridRowDto>();
        var search = parameters.Search?.Trim();

        foreach (var rawRow in document.Rows)
        {
            issuesByRow.TryGetValue(rawRow.RowNumber, out var rowIssues);
            var hasError = rowIssues?.Any(i => i.Severity == DataSyncIssueSeverity.Error) == true;
            var hasWarning = rowIssues?.Any(i => i.Severity == DataSyncIssueSeverity.Warning) == true;
            var status = hasError ? "error" : hasWarning ? "warning" : "valid";

            var matchesFilter = (parameters.Filter ?? "all").ToLowerInvariant() switch
            {
                "errors" => hasError,
                "warnings" => hasWarning,
                "issues" => hasError || hasWarning,
                "valid" => !hasError && !hasWarning,
                _ => true
            };

            if (!matchesFilter)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var found = visibleColumns.Any(col =>
                    rawRow[col]?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
                if (!found)
                {
                    continue;
                }
            }

            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in visibleColumns)
            {
                values[col] = rawRow[col];
            }

            var cellIssues = new Dictionary<string, List<DataSyncIssueDto>>(StringComparer.OrdinalIgnoreCase);
            if (rowIssues != null)
            {
                foreach (var issue in rowIssues)
                {
                    var colName = !string.IsNullOrWhiteSpace(issue.Field) && targetToSource.TryGetValue(issue.Field, out var srcCol)
                        ? srcCol
                        : issue.Field ?? visibleColumns.FirstOrDefault() ?? "_row";

                    if (!cellIssues.TryGetValue(colName, out var list))
                    {
                        list = [];
                        cellIssues[colName] = list;
                    }

                    list.Add(issue);
                }
            }

            var entityKey = targetToSource.TryGetValue(keyField, out var keyCol) ? rawRow[keyCol] : null;
            filteredRows.Add(new DataSyncGridRowDto
            {
                RowNumber = rawRow.RowNumber,
                EntityKey = entityKey,
                Status = status,
                Values = values,
                CellIssues = cellIssues
            });
        }

        var pageSize = Math.Clamp(parameters.PageSize, 10, 200);
        var page = Math.Max(1, parameters.Page);
        var totalItems = filteredRows.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalItems / (double)pageSize));
        var pageItems = filteredRows.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new DataSyncGridPageDto
        {
            Columns = visibleColumns,
            Items = pageItems,
            Page = page,
            PageSize = pageSize,
            TotalItems = totalItems,
            TotalPages = totalPages,
            HasPreviousPage = page > 1,
            HasNextPage = page < totalPages
        };
    }

    public async Task<CrudResult<DataSyncRunDto>> CommitSessionAsync(
        Guid sessionId,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncRunDto>();
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        DataSyncSession? session;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            session = await readScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken));
            readScope.Complete();
        }

        if (session == null)
        {
            result.AddErrorMessage("Session not found.");
            return result;
        }

        if (session.Status == DataSyncSessionStatus.Committed)
        {
            result.AddErrorMessage("Session has already been committed.");
            return result;
        }

        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];

        var document = await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage("Staged file is missing or expired. Please upload the file again.");
            return result;
        }

        var validation = await validator.ValidateAsync(session.EntityType, document, mappings, options, cancellationToken);
        if (!validation.IsValid)
        {
            result.AddErrorMessage($"Cannot start import while {validation.ErrorCount} blocking validation error(s) remain. Fix errors inline or apply an auto-fix first.");
            return result;
        }

        var run = runFactory.CreateImportRun(session, session.OptionsJson, requestedByUserId, requestedByUserName);
        run.StoreId ??= storeContext?.GetStampStoreId();
        var nowUtc = DateTime.UtcNow;

        bool committed;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            committed = await writeScope.ExecuteWithContextAsync(async db =>
            {
                var updatedRows = await db.DataSyncSessions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Where(s => s.Id == sessionId && s.Status != DataSyncSessionStatus.Committed)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(s => s.Status, DataSyncSessionStatus.Committed)
                        .SetProperty(s => s.DateUpdatedUtc, nowUtc), cancellationToken);

                if (updatedRows != 1)
                {
                    return false;
                }

                db.DataSyncRuns.Add(run);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        if (!committed)
        {
            result.AddErrorMessage("Session has already been committed.");
            return result;
        }

        // Wake the background worker immediately (<50ms latency)
        queueSignal.Signal(run.Id);

        result.ResultObject = MapRunDto(run);
        return result;
    }

    public async Task<CrudResult<DataSyncRunDto>> StartExportAsync(
        StartDataSyncExportDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncRunDto>();
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        if (!_processors.ContainsKey(request.EntityType))
        {
            result.AddErrorMessage($"Export for '{request.EntityType}' is not supported.");
            return result;
        }

        var run = runFactory.CreateExportRun(
            request.EntityType,
            request.SourceAdapterAlias,
            JsonSerializer.Serialize(request, JsonOptions),
            requestedByUserId,
            requestedByUserName,
            storeId: storeContext?.GetStampStoreId());

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            db.DataSyncRuns.Add(run);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();

        queueSignal.Signal(run.Id);
        result.ResultObject = MapRunDto(run);
        return result;
    }

    public async Task<DataSyncRunPageDto> GetRunsAsync(
        DataSyncRunQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 100);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<DataSyncRun> query = db.DataSyncRuns
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId);
            if (parameters.EntityType.HasValue)
            {
                query = query.Where(r => r.EntityType == parameters.EntityType.Value);
            }

            if (parameters.Direction.HasValue)
            {
                query = query.Where(r => r.Direction == parameters.Direction.Value);
            }

            if (parameters.Status.HasValue)
            {
                query = query.Where(r => r.Status == parameters.Status.Value);
            }

            var total = await query.CountAsync(cancellationToken);
            var items = await query
                .OrderByDescending(r => r.DateCreatedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            var pageDto = new DataSyncRunPageDto
            {
                Items = items.Select(MapRunDto).ToList(),
                TotalItems = total,
                PageIndex = page,
                TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize))
            };
            return pageDto;
        });
        scope.Complete();

        return result;
    }

    public async Task<DataSyncRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        DataSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == runId, cancellationToken));
            scope.Complete();
        }

        return run != null ? MapRunDto(run) : null;
    }

    public async Task<DataSyncIssuePageDto> GetRunIssuesAsync(
        DataSyncIssueQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var runAccessible = await db.DataSyncRuns
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .AnyAsync(r => r.Id == parameters.RunId, cancellationToken);

            if (!runAccessible)
            {
                return new DataSyncIssuePageDto
                {
                    Items = [],
                    TotalItems = 0,
                    PageIndex = page,
                    TotalPages = 1
                };
            }

            IQueryable<DataSyncIssue> query = db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == parameters.RunId);
            if (parameters.Severity.HasValue)
            {
                query = query.Where(i => i.Severity == parameters.Severity.Value);
            }

            var total = await query.CountAsync(cancellationToken);
            var items = await query
                .OrderByDescending(i => i.Severity)
                .ThenBy(i => i.RowNumber)
                .ThenBy(i => i.DateCreatedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return new DataSyncIssuePageDto
            {
                Items = items.Select(MapIssueDto).ToList(),
                TotalItems = total,
                PageIndex = page,
                TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize))
            };
        });
        scope.Complete();

        return result;
    }

    public async Task<CrudResult<DataSyncRunDto>> CancelRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncRunDto>();

        DataSyncRun? run;
        string? errorMessage = null;
        var shouldRequestCancel = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);
                if (tracked == null)
                {
                    errorMessage = "Run not found.";
                    return null;
                }

                if (tracked.Status == DataSyncRunStatus.Queued)
                {
                    tracked.Status = DataSyncRunStatus.Cancelled;
                    tracked.CancelRequested = true;
                    tracked.CompletedAtUtc = DateTime.UtcNow;
                    tracked.StageMessage = "Cancelled before starting";
                }
                else if (tracked.Status == DataSyncRunStatus.Running)
                {
                    tracked.CancelRequested = true;
                    tracked.StageMessage = "Cancellation requested...";
                    shouldRequestCancel = true;
                }
                else
                {
                    errorMessage = $"Run is already in terminal state '{tracked.Status}'.";
                    return null;
                }

                await db.SaveChangesAsync(cancellationToken);
                return tracked;
            });
            scope.Complete();
        }

        if (errorMessage != null || run == null)
        {
            result.AddErrorMessage(errorMessage ?? "Run not found.");
            return result;
        }

        if (shouldRequestCancel)
        {
            queueSignal.RequestCancel(runId);
        }

        result.ResultObject = MapRunDto(run);
        return result;
    }

    public async Task<CrudResult<DataSyncRunDto>> RevertRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncRunDto>();

        List<DataSyncRunRecord> records;
        DataSyncRun? run;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (run, records) = await scope.ExecuteWithContextAsync(async db =>
            {
                var r = await db.DataSyncRuns
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
                if (r == null)
                {
                    return ((DataSyncRun?)null, new List<DataSyncRunRecord>());
                }

                var recs = await db.DataSyncRunRecords
                    .Where(x => x.RunId == runId)
                    .OrderByDescending(x => x.DateCreatedUtc)
                    .ToListAsync(cancellationToken);
                return ((DataSyncRun?)r, recs);
            });
            scope.Complete();
        }

        if (run == null)
        {
            result.AddErrorMessage("Run not found.");
            return result;
        }

        if (run.Direction != DataSyncDirection.Import ||
            run.Status is not (DataSyncRunStatus.Completed or DataSyncRunStatus.CompletedWithErrors or DataSyncRunStatus.Cancelled or DataSyncRunStatus.Failed))
        {
            result.AddErrorMessage("Only completed, failed, or cancelled import runs can be reverted.");
            return result;
        }

        var revertStoreTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, cancellationToken);
        using var revertStoreScope = storeContext.BeginResolvedStoreScope(revertStoreTarget);

        var revertedCount = 0;

        // 1. Revert created Invoices first (cascades Orders, LineItems, Payments, Shipments)
        var createdInvoiceIds = records
            .Where(r => r.EntityKind == "Invoice" && r.Action == DataSyncRecordAction.Created)
            .Select(r => r.EntityId)
            .Distinct()
            .ToList();

        if (createdInvoiceIds.Count > 0)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            revertedCount += await scope.ExecuteWithContextAsync(async db =>
            {
                var count = 0;
                foreach (var chunk in createdInvoiceIds.Chunk(100))
                {
                    var invoices = await db.Invoices
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .AsSplitQuery()
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .Where(i => chunk.Contains(i.Id))
                        .ToListAsync(cancellationToken);

                    db.Invoices.RemoveRange(invoices);
                    count += invoices.Count;
                }

                await db.SaveChangesAsync(cancellationToken);
                return count;
            });
            scope.Complete();
        }

        // 2. Revert created Customers (only if they have no remaining invoices)
        var createdCustomerIds = records
            .Where(r => r.EntityKind == "Customer" && r.Action == DataSyncRecordAction.Created)
            .Select(r => r.EntityId)
            .Distinct()
            .ToList();

        if (createdCustomerIds.Count > 0)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            revertedCount += await scope.ExecuteWithContextAsync(async db =>
            {
                var count = 0;
                foreach (var chunk in createdCustomerIds.Chunk(100))
                {
                    var referencedCustomerIds = await db.Invoices.AsNoTracking()
                        .Where(i => chunk.Contains(i.CustomerId))
                        .Select(i => i.CustomerId)
                        .Distinct()
                        .ToListAsync(cancellationToken);

                    var deletableIds = chunk.Except(referencedCustomerIds).ToList();
                    if (deletableIds.Count == 0)
                    {
                        continue;
                    }

                    var addresses = await db.CustomerAddresses.Where(a => deletableIds.Contains(a.CustomerId)).ToListAsync(cancellationToken);
                    db.CustomerAddresses.RemoveRange(addresses);

                    var customers = await db.Customers.Where(c => deletableIds.Contains(c.Id)).ToListAsync(cancellationToken);
                    db.Customers.RemoveRange(customers);
                    count += customers.Count;
                }

                await db.SaveChangesAsync(cancellationToken);
                return count;
            });
            scope.Complete();
        }

        // 3. Revert created ProductRoots (via IProductService if not referenced by order line items)
        var createdRootIds = records
            .Where(r => r.EntityKind == "ProductRoot" && r.Action == DataSyncRecordAction.Created)
            .Select(r => r.EntityId)
            .Distinct()
            .ToList();

        foreach (var rootId in createdRootIds)
        {
            var deleteRes = await productService.DeleteProductRoot(rootId, cancellationToken);
            if (deleteRes.Success)
            {
                revertedCount++;
            }
        }

        // 4. Restore previous InventoryStock levels (encoded in ExternalKey as stock:{rootId}:{warehouseId}:{prevStock})
        var stockRecords = records
            .Where(r => r.EntityKind == "InventoryStock" &&
                        r.Action == DataSyncRecordAction.Updated &&
                        !string.IsNullOrWhiteSpace(r.ExternalKey) &&
                        r.ExternalKey.StartsWith("stock:", StringComparison.Ordinal))
            .ToList();

        foreach (var sr in stockRecords)
        {
            var parts = sr.ExternalKey!.Split(':');
            if (parts.Length == 4 &&
                Guid.TryParse(parts[1], out var prId) &&
                Guid.TryParse(parts[2], out var whId) &&
                int.TryParse(parts[3], CultureInfo.InvariantCulture, out var prevStock))
            {
                var restoreRes = await productService.UpdateVariant(prId, sr.EntityId, new UpdateVariantDto
                {
                    WarehouseStock =
                    [
                        new UpdateWarehouseStockDto
                        {
                            WarehouseId = whId,
                            Stock = prevStock,
                            TrackStock = true
                        }
                    ]
                }, cancellationToken);

                if (restoreRes.Success)
                {
                    revertedCount++;
                }
            }
        }

        // Update run status to Reverted
        using (var updateScope = efCoreScopeProvider.CreateScope())
        {
            await updateScope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == runId, cancellationToken);
                tracked.Status = DataSyncRunStatus.Reverted;
                tracked.RevertedAtUtc = DateTime.UtcNow;
                tracked.StageMessage = $"Reverted {revertedCount} record(s)";

                var summary = DeserializeOrDefault<DataSyncRunSummaryDto>(tracked.SummaryJson) ?? new DataSyncRunSummaryDto();
                summary.RevertedRecordCount = revertedCount;
                tracked.SummaryJson = JsonSerializer.Serialize(summary, JsonOptions);

                await db.SaveChangesAsync(cancellationToken);
                run = tracked;
                return true;
            });
            updateScope.Complete();
        }

        result.ResultObject = MapRunDto(run);
        return result;
    }

    public async Task<(Stream Stream, string FileName, string ContentType)?> OpenRunArtifactAsync(
        Guid runId,
        string artifactKind,
        CancellationToken cancellationToken = default)
    {
        DataSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == runId, cancellationToken));
            scope.Complete();
        }

        if (run == null)
        {
            return null;
        }

        var (path, downloadName) = artifactKind.Trim().ToLowerInvariant() switch
        {
            "export" => (run.OutputFilePath, run.OutputFileName ?? $"merchello-{run.EntityType.ToString().ToLowerInvariant()}-export.csv"),
            "errors" => (run.ErrorReportFilePath, $"merchello-{run.EntityType.ToString().ToLowerInvariant()}-errors-{run.Id:N}.csv"),
            "redirects" => (run.RedirectMapFilePath, $"merchello-301-redirects-{run.Id:N}.csv"),
            _ => (null, string.Empty)
        };

        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var stream = await artifactService.OpenReadAsync(path, cancellationToken);
        return stream == null ? null : (stream, downloadName, "text/csv; charset=utf-8");
    }

    public async Task<List<DataSyncMappingPresetDto>> GetMappingPresetsAsync(
        DataSyncEntityType? entityType,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var presets = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<DataSyncMappingPreset> query = db.DataSyncMappingPresets.AsNoTracking();
            if (entityType.HasValue)
            {
                query = query.Where(p => p.EntityType == entityType.Value);
            }

            return await query.OrderBy(p => p.Name).ToListAsync(cancellationToken);
        });
        scope.Complete();

        return presets.Select(p => new DataSyncMappingPresetDto
        {
            Id = p.Id,
            Name = p.Name,
            EntityType = p.EntityType,
            SourceAdapterAlias = p.SourceAdapterAlias,
            ColumnMappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(p.ColumnMappingsJson) ?? [],
            Options = DeserializeOrDefault<DataSyncImportOptionsDto>(p.OptionsJson),
            DateUpdatedUtc = p.DateUpdatedUtc
        }).ToList();
    }

    public async Task<CrudResult<DataSyncMappingPresetDto>> SaveMappingPresetAsync(
        SaveDataSyncMappingPresetDto request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncMappingPresetDto>();
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            result.AddErrorMessage("Preset name is required.");
            return result;
        }

        var trimmedName = request.Name.Trim();
        var mappingsJson = JsonSerializer.Serialize(request.ColumnMappings, JsonOptions);
        var optionsJson = request.Options != null ? JsonSerializer.Serialize(request.Options, JsonOptions) : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var saved = await scope.ExecuteWithContextAsync(async db =>
        {
            var existing = await db.DataSyncMappingPresets
                .FirstOrDefaultAsync(p => p.EntityType == request.EntityType && p.Name == trimmedName, cancellationToken);

            if (existing != null)
            {
                existing.SourceAdapterAlias = request.SourceAdapterAlias;
                existing.ColumnMappingsJson = mappingsJson;
                existing.OptionsJson = optionsJson;
                existing.DateUpdatedUtc = DateTime.UtcNow;
            }
            else
            {
                existing = presetFactory.Create(trimmedName, request.EntityType, request.SourceAdapterAlias, mappingsJson, optionsJson);
                db.DataSyncMappingPresets.Add(existing);
            }

            await db.SaveChangesAsync(cancellationToken);
            return existing;
        });
        scope.Complete();

        result.ResultObject = new DataSyncMappingPresetDto
        {
            Id = saved.Id,
            Name = saved.Name,
            EntityType = saved.EntityType,
            SourceAdapterAlias = saved.SourceAdapterAlias,
            ColumnMappings = request.ColumnMappings,
            Options = request.Options,
            DateUpdatedUtc = saved.DateUpdatedUtc
        };
        return result;
    }

    public async Task<CrudResult<bool>> DeleteMappingPresetAsync(Guid presetId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWithContextAsync(async db =>
        {
            var preset = await db.DataSyncMappingPresets.FirstOrDefaultAsync(p => p.Id == presetId, cancellationToken);
            if (preset == null)
            {
                return false;
            }

            db.DataSyncMappingPresets.Remove(preset);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();

        if (!deleted)
        {
            result.AddErrorMessage("Mapping preset not found.");
            return result;
        }

        result.ResultObject = true;
        return result;
    }

    public (byte[] Bytes, string FileName) GenerateTemplateCsv(DataSyncEntityType entityType)
    {
        var (headers, sampleRow, fileName) = entityType switch
        {
            DataSyncEntityType.Products => (
                new[]
                {
                    "Handle", "Title", "Body (HTML)", "Vendor", "Type", "Collection", "Tags", "Published", "Status",
                    "Option1 Name", "Option1 Value", "Variant SKU", "Variant Barcode", "Variant Price", "Variant Compare At Price",
                    "Cost per item", "Variant Taxable", "Variant Inventory Tracker", "Variant Inventory Qty",
                    "Variant Requires Shipping", "Variant Grams", "Variant Weight Unit", "HS Code",
                    "Image Src", "Image Position", "Image Alt Text", "SEO Title", "SEO Description"
                },
                new Dictionary<string, string?>
                {
                    ["Handle"] = "sample-product-handle",
                    ["Title"] = "Sample Product",
                    ["Body (HTML)"] = "<p>Rich product description.</p>",
                    ["Vendor"] = "My Brand",
                    ["Type"] = "Apparel",
                    ["Collection"] = "Featured, New Arrivals",
                    ["Tags"] = "bestseller, cotton",
                    ["Published"] = "true",
                    ["Status"] = "active",
                    ["Option1 Name"] = "Size",
                    ["Option1 Value"] = "M",
                    ["Variant SKU"] = "SAMPLE-M",
                    ["Variant Barcode"] = "5060000000001",
                    ["Variant Price"] = "49.99",
                    ["Variant Compare At Price"] = "59.99",
                    ["Cost per item"] = "18.50",
                    ["Variant Taxable"] = "true",
                    ["Variant Inventory Tracker"] = "shopify",
                    ["Variant Inventory Qty"] = "25",
                    ["Variant Requires Shipping"] = "true",
                    ["Variant Grams"] = "450",
                    ["Variant Weight Unit"] = "g",
                    ["HS Code"] = "610910",
                    ["Image Src"] = "https://example.com/sample-product.jpg",
                    ["Image Position"] = "1",
                    ["Image Alt Text"] = "Sample Product Front",
                    ["SEO Title"] = "Sample Product | My Store",
                    ["SEO Description"] = "Shop Sample Product with fast shipping."
                },
                "merchello-products-template.csv"),

            DataSyncEntityType.Inventory => (
                new[] { "Handle", "SKU", "Location", "Available (not editable)", "On hand (current)", "Committed (not editable)", "HS Code" },
                new Dictionary<string, string?>
                {
                    ["Handle"] = "sample-product-handle",
                    ["SKU"] = "SAMPLE-M",
                    ["Location"] = "Main Warehouse",
                    ["Available (not editable)"] = "24",
                    ["On hand (current)"] = "25",
                    ["Committed (not editable)"] = "1",
                    ["HS Code"] = "610910"
                },
                "merchello-inventory-template.csv"),

            DataSyncEntityType.Customers => (
                new[]
                {
                    "Customer ID", "First Name", "Last Name", "Email", "Phone", "Accepts Email Marketing", "Tax Exempt",
                    "Tags", "Note", "Default Address Company", "Default Address Address1", "Default Address City",
                    "Default Address Province Code", "Default Address Country Code", "Default Address Zip"
                },
                new Dictionary<string, string?>
                {
                    ["Customer ID"] = "100001",
                    ["First Name"] = "Alex",
                    ["Last Name"] = "Morgan",
                    ["Email"] = "alex.morgan@example.com",
                    ["Phone"] = "+44 7700 900123",
                    ["Accepts Email Marketing"] = "yes",
                    ["Tax Exempt"] = "no",
                    ["Tags"] = "VIP",
                    ["Note"] = "Preferred courier: DPD",
                    ["Default Address Company"] = "Example Ltd",
                    ["Default Address Address1"] = "10 High Street",
                    ["Default Address City"] = "London",
                    ["Default Address Province Code"] = "LND",
                    ["Default Address Country Code"] = "GB",
                    ["Default Address Zip"] = "SW1A 1AA"
                },
                "merchello-customers-template.csv"),

            _ => (
                new[]
                {
                    "Name", "Email", "Created at", "Financial Status", "Paid at", "Fulfillment Status", "Fulfilled at",
                    "Currency", "Subtotal", "Shipping", "Taxes", "Total", "Discount Code", "Discount Amount",
                    "Payment Method", "Shipping Method", "Tracking Number", "Tracking Company",
                    "Lineitem quantity", "Lineitem name", "Lineitem price", "Lineitem sku", "Lineitem taxable",
                    "Billing Name", "Billing Address1", "Billing City", "Billing Province", "Billing Country", "Billing Zip",
                    "Shipping Name", "Shipping Address1", "Shipping City", "Shipping Province", "Shipping Country", "Shipping Zip"
                },
                new Dictionary<string, string?>
                {
                    ["Name"] = "ORD-1001",
                    ["Email"] = "alex.morgan@example.com",
                    ["Created at"] = "2025-01-15T10:30:00Z",
                    ["Financial Status"] = "paid",
                    ["Paid at"] = "2025-01-15T10:30:05Z",
                    ["Fulfillment Status"] = "fulfilled",
                    ["Fulfilled at"] = "2025-01-16T14:00:00Z",
                    ["Currency"] = "USD",
                    ["Subtotal"] = "49.99",
                    ["Shipping"] = "5.00",
                    ["Taxes"] = "0.00",
                    ["Total"] = "54.99",
                    ["Discount Code"] = "",
                    ["Discount Amount"] = "0.00",
                    ["Payment Method"] = "Stripe",
                    ["Shipping Method"] = "Standard Shipping",
                    ["Tracking Number"] = "TRACK123456",
                    ["Tracking Company"] = "Royal Mail",
                    ["Lineitem quantity"] = "1",
                    ["Lineitem name"] = "Sample Product - M",
                    ["Lineitem price"] = "49.99",
                    ["Lineitem sku"] = "SAMPLE-M",
                    ["Lineitem taxable"] = "true",
                    ["Billing Name"] = "Alex Morgan",
                    ["Billing Address1"] = "10 High Street",
                    ["Billing City"] = "London",
                    ["Billing Province"] = "LND",
                    ["Billing Country"] = "GB",
                    ["Billing Zip"] = "SW1A 1AA",
                    ["Shipping Name"] = "Alex Morgan",
                    ["Shipping Address1"] = "10 High Street",
                    ["Shipping City"] = "London",
                    ["Shipping Province"] = "LND",
                    ["Shipping Country"] = "GB",
                    ["Shipping Zip"] = "SW1A 1AA"
                },
                "merchello-orders-template.csv")
        };

        using var ms = new MemoryStream();
        csvEngine.WriteCsvAsync(ms, headers, [sampleRow], sanitizeFormulas: true).GetAwaiter().GetResult();
        return (ms.ToArray(), fileName);
    }

    public async Task<bool> TryProcessNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        Guid? claimedRunId;
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            claimedRunId = await claimScope.ExecuteWithContextAsync(async db =>
            {
                var queuedRuns = await db.DataSyncRuns
                    .AsNoTracking()
                    .Where(r => r.Status == DataSyncRunStatus.Queued)
                    .OrderBy(r => r.DateCreatedUtc)
                    .Select(r => new { r.Id, r.Direction })
                    .ToListAsync(cancellationToken);

                foreach (var queuedRun in queuedRuns)
                {
                    var claimQuery = db.DataSyncRuns
                        .Where(r => r.Id == queuedRun.Id && r.Status == DataSyncRunStatus.Queued);

                    if (queuedRun.Direction == DataSyncDirection.Import)
                    {
                        claimQuery = claimQuery.Where(_ =>
                            !db.DataSyncRuns.Any(x =>
                                x.Direction == DataSyncDirection.Import &&
                                x.Status == DataSyncRunStatus.Running));
                    }

                    var startedAtUtc = DateTime.UtcNow;
                    var affectedRows = await claimQuery.ExecuteUpdateAsync(setters => setters
                            .SetProperty(r => r.Status, DataSyncRunStatus.Running)
                            .SetProperty(r => r.StartedAtUtc, startedAtUtc)
                            .SetProperty(r => r.StageMessage, "Starting..."),
                        cancellationToken);

                    if (affectedRows == 1)
                    {
                        return (Guid?)queuedRun.Id;
                    }
                }

                return (Guid?)null;
            });
            claimScope.Complete();
        }

        if (!claimedRunId.HasValue)
        {
            return false;
        }

        DataSyncRun? run;
        using (var loadScope = efCoreScopeProvider.CreateScope())
        {
            run = await loadScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == claimedRunId.Value, cancellationToken));
            loadScope.Complete();
        }

        if (run == null)
        {
            return false;
        }

        using var runCts = queueSignal.RegisterActiveRun(run.Id, cancellationToken);
        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, runCts.Token);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);
        try
        {
            if (run.Direction == DataSyncDirection.Export)
            {
                await ExecuteExportRunAsync(run, runCts.Token);
            }
            else
            {
                await ExecuteImportRunAsync(run, runCts.Token);
            }
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Cancelled, "Cancelled by user.", null, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "DataSync run {RunId} failed with unhandled exception.", run.Id);
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Failed, ex.Message, null, cancellationToken);
        }
        finally
        {
            queueSignal.UnregisterActiveRun(run.Id);
        }

        return true;
    }

    public async Task<int> RecoverStaleRunsAsync(bool recoverAllRunning = false, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-Math.Max(10, _settings.StaleRunTimeoutMinutes));

        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            var stale = await db.DataSyncRuns
                .Where(r => r.Status == DataSyncRunStatus.Running &&
                            (recoverAllRunning || (r.StartedAtUtc.HasValue && r.StartedAtUtc.Value < cutoff)))
                .ToListAsync(cancellationToken);

            foreach (var run in stale)
            {
                run.Status = DataSyncRunStatus.Failed;
                run.CompletedAtUtc = DateTime.UtcNow;
                run.ErrorMessage = "Run was interrupted by application restart or exceeded timeout.";
                run.StageMessage = "Interrupted";
            }

            if (stale.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return stale.Count;
        });
        scope.Complete();

        return count;
    }

    public async Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        var sessionCutoff = DateTime.UtcNow.AddHours(-Math.Max(2, _settings.SessionRetentionHours));
        var runCutoff = DateTime.UtcNow.AddDays(-Math.Max(7, _settings.RunRetentionDays));
        var artifactPaths = new List<string?>();

        int removed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            removed = await scope.ExecuteWithContextAsync(async db =>
            {
                var expiredSessions = await db.DataSyncSessions
                    .Where(s => s.DateUpdatedUtc < sessionCutoff && s.Status != DataSyncSessionStatus.Committed)
                    .ToListAsync(cancellationToken);

                artifactPaths.AddRange(expiredSessions.Select(s => s.ArtifactFilePath));
                db.DataSyncSessions.RemoveRange(expiredSessions);

                var expiredRuns = await db.DataSyncRuns
                    .Where(r => r.DateCreatedUtc < runCutoff &&
                                r.Status != DataSyncRunStatus.Queued &&
                                r.Status != DataSyncRunStatus.Running)
                    .ToListAsync(cancellationToken);

                foreach (var r in expiredRuns)
                {
                    artifactPaths.Add(r.InputFilePath);
                    artifactPaths.Add(r.OutputFilePath);
                    artifactPaths.Add(r.ErrorReportFilePath);
                    artifactPaths.Add(r.RedirectMapFilePath);
                }

                db.DataSyncRuns.RemoveRange(expiredRuns);
                await db.SaveChangesAsync(cancellationToken);
                return expiredSessions.Count + expiredRuns.Count;
            });
            scope.Complete();
        }

        foreach (var path in artifactPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            await artifactService.DeleteIfExistsAsync(path, cancellationToken);
        }

        return removed;
    }

    private async Task<CrudResult<DataSyncSessionDto>> InitializeSessionFromArtifactAsync(
        string fileName,
        string filePath,
        long sizeBytes,
        DataSyncEntityType? requestedEntityType,
        string? requestedAdapterAlias,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<DataSyncSessionDto>();
        var defaultOptions = new DataSyncImportOptionsDto();

        var document = await LoadAndParseSessionDocumentAsync(filePath, defaultOptions, null, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage("Could not read uploaded CSV file.");
            return result;
        }

        // Auto-detect best adapter + entity type
        IImportSourceAdapter selectedAdapter;
        DataSyncEntityType selectedEntity;

        if (!string.IsNullOrWhiteSpace(requestedAdapterAlias))
        {
            selectedAdapter = ResolveAdapter(requestedAdapterAlias);
            selectedEntity = requestedEntityType ?? DetectEntityFallback(document.Headers);
        }
        else
        {
            (selectedAdapter, var detectedEntity) = DetectBestAdapter(document.Headers);
            selectedEntity = requestedEntityType ?? detectedEntity ?? DataSyncEntityType.Products;
        }

        // Enable helpful non-destructive hygiene defaults when issues are detected
        if (document.FileHealth.LeadingApostropheCount > 0)
        {
            defaultOptions.EnabledAutoFixes.Add(DataSyncAutoFixCodes.StripLeadingApostrophes);
        }

        if (document.FileHealth.InvisibleUnicodeCount > 0)
        {
            defaultOptions.EnabledAutoFixes.Add(DataSyncAutoFixCodes.CleanInvisibleUnicode);
        }

        if (defaultOptions.EnabledAutoFixes.Count > 0)
        {
            document = await LoadAndParseSessionDocumentAsync(filePath, defaultOptions, null, cancellationToken) ?? document;
        }

        var mappings = selectedAdapter.SuggestMappings(selectedEntity, document.Headers, document.Rows.Take(20).ToList());
        var session = sessionFactory.Create(
            selectedEntity,
            selectedAdapter.Alias,
            fileName,
            filePath,
            sizeBytes,
            requestedByUserId,
            requestedByUserName,
            storeId: storeContext?.GetStampStoreId());

        await RevalidateAndPersistSessionAsync(session, document, mappings, defaultOptions, [], cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            db.DataSyncSessions.Add(session);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();

        result.ResultObject = MapSessionDto(session);
        return result;
    }

    private async Task RevalidateAndPersistSessionAsync(
        DataSyncSession session,
        DataSyncTableDocument document,
        List<DataSyncColumnMappingDto> mappings,
        DataSyncImportOptionsDto options,
        List<DataSyncCellOverrideDto> overrides,
        CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(session.EntityType, document, mappings, options, cancellationToken);
        var preview = await validator.BuildDryRunPreviewAsync(session.EntityType, document, mappings, options, cancellationToken);

        session.DetectedEncoding = document.FileHealth.DetectedEncoding;
        session.HasBom = document.FileHealth.HasBom;
        session.DetectedDelimiter = document.FileHealth.DetectedDelimiter;
        session.TotalRows = document.Rows.Count;
        session.DistinctEntityCount = validation.DistinctEntityCount;
        session.HeadersJson = JsonSerializer.Serialize(document.Headers, JsonOptions);
        session.ColumnMappingsJson = JsonSerializer.Serialize(mappings, JsonOptions);
        session.CellOverridesJson = JsonSerializer.Serialize(overrides, JsonOptions);
        session.OptionsJson = JsonSerializer.Serialize(options, JsonOptions);
        session.FileHealthJson = JsonSerializer.Serialize(document.FileHealth, JsonOptions);
        session.LastValidationJson = JsonSerializer.Serialize(validation, JsonOptions);
        session.DryRunPreviewJson = JsonSerializer.Serialize(preview, JsonOptions);
        session.Status = DataSyncSessionStatus.Validated;
        session.DateUpdatedUtc = DateTime.UtcNow;
    }

    private async Task ExecuteImportRunAsync(DataSyncRun run, CancellationToken ct)
    {
        if (!_processors.TryGetValue(run.EntityType, out var processor))
        {
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Failed, $"No processor registered for '{run.EntityType}'.", null, ct);
            return;
        }

        DataSyncSession? session = null;
        if (run.SessionId.HasValue)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            session = await scope.ExecuteWithContextAsync(async db =>
                await db.DataSyncSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == run.SessionId.Value, ct));
            scope.Complete();
        }

        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(session?.OptionsJson ?? run.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session?.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session?.ColumnMappingsJson) ?? [];

        var document = await LoadAndParseSessionDocumentAsync(run.InputFilePath ?? session?.ArtifactFilePath, options, overrides, ct);
        if (document == null)
        {
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Failed, "Import file artifact could not be read.", null, ct);
            return;
        }

        if (mappings.Count == 0)
        {
            var adapter = ResolveAdapter(run.SourceAdapterAlias);
            mappings = adapter.SuggestMappings(run.EntityType, document.Headers, document.Rows.Take(20).ToList());
        }

        var lastDbUpdate = DateTime.MinValue;
        var context = new DataSyncProcessingContext
        {
            Run = run,
            Document = document,
            TargetToSourceMap = DataSyncMappedRow.BuildTargetMap(mappings),
            Options = options,
            CancellationToken = ct,
            ReportProgressAsync = async (progress, token) =>
            {
                await progressNotifier.PublishProgressAsync(progress, token);

                // Throttle DB progress writes to at most every 750ms or completion
                var now = DateTime.UtcNow;
                if ((now - lastDbUpdate).TotalMilliseconds >= 750 || progress.ProcessedItems >= progress.TotalItems)
                {
                    lastDbUpdate = now;
                    await PersistProgressSnapshotAsync(progress, token);
                }
            }
        };

        var processingResult = await processor.ImportAsync(context);

        // Generate optional downloadable error CSV & 301 redirect CSV artifacts
        string? errorReportPath = null;
        if (processingResult.Issues.Count > 0)
        {
            var (_, path, stream) = await artifactService.CreateArtifactAsync("errors", $"errors-{run.Id:N}.csv", ct);
            await using (stream)
            {
                string[] errHeaders = ["Severity", "Stage", "Code", "RowNumber", "EntityKey", "Field", "Message", "RawValue"];
                var errRows = processingResult.Issues.Select(i => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>
                {
                    ["Severity"] = i.Severity.ToString(),
                    ["Stage"] = i.Stage.ToString(),
                    ["Code"] = i.Code,
                    ["RowNumber"] = i.RowNumber?.ToString(CultureInfo.InvariantCulture),
                    ["EntityKey"] = i.EntityKey,
                    ["Field"] = i.Field,
                    ["Message"] = i.Message,
                    ["RawValue"] = i.RawValue
                });
                await csvEngine.WriteCsvAsync(stream, errHeaders, errRows, sanitizeFormulas: true, ct);
            }

            errorReportPath = path;
        }

        string? redirectMapPath = null;
        if (processingResult.RedirectRows.Count > 0)
        {
            var (_, path, stream) = await artifactService.CreateArtifactAsync("redirects", $"redirects-{run.Id:N}.csv", ct);
            await using (stream)
            {
                string[] redirHeaders = ["SourcePath", "TargetPath", "StatusCode", "Handle"];
                await csvEngine.WriteCsvAsync(
                    stream,
                    redirHeaders,
                    processingResult.RedirectRows.Select(r => (IReadOnlyDictionary<string, string?>)r),
                    sanitizeFormulas: true,
                    ct);
            }

            redirectMapPath = path;
        }

        var finalStatus = processingResult.ErrorCount > 0 && processingResult.ItemsCreated == 0 && processingResult.ItemsUpdated == 0
            ? DataSyncRunStatus.Failed
            : processingResult.WarningCount > 0 || processingResult.ErrorCount > 0
                ? DataSyncRunStatus.CompletedWithErrors
                : DataSyncRunStatus.Completed;

        var summary = new DataSyncRunSummaryDto
        {
            CreatedCount = processingResult.ItemsCreated,
            UpdatedCount = processingResult.ItemsUpdated,
            SkippedCount = processingResult.ItemsSkipped,
            FailedCount = processingResult.ErrorCount,
            BodyHtmlImagesLocalizedCount = GetMetricInt(processingResult.SummaryMetrics, "BodyHtmlImagesLocalized"),
            AddressesSavedCount = GetMetricInt(processingResult.SummaryMetrics, "AddressesCreated"),
            LineItemsLinkedBySkuCount = GetMetricInt(processingResult.SummaryMetrics, "LineItemsLinkedBySku"),
            LineItemsLinkedByTitleCount = GetMetricInt(processingResult.SummaryMetrics, "LineItemsLinkedByTitle"),
            LineItemsHistoricalSnapshotCount = GetMetricInt(processingResult.SummaryMetrics, "LineItemsHistoricalUnlinked"),
            RedirectEntriesCount = processingResult.RedirectRows.Count,
            VerificationMessage = $"Processed {processingResult.ItemsProcessed} {run.EntityType.ToString().ToLowerInvariant()}: {processingResult.ItemsCreated} created, {processingResult.ItemsUpdated} updated, {processingResult.ItemsSkipped} skipped."
        };

        using (var saveScope = efCoreScopeProvider.CreateScope())
        {
            await saveScope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == run.Id, ct);
                tracked.Status = finalStatus;
                tracked.CurrentStage = DataSyncStage.Verification;
                tracked.StageMessage = summary.VerificationMessage;
                tracked.TotalItems = Math.Max(tracked.TotalItems, processingResult.ItemsProcessed);
                tracked.ItemsProcessed = processingResult.ItemsProcessed;
                tracked.ItemsCreated = processingResult.ItemsCreated;
                tracked.ItemsUpdated = processingResult.ItemsUpdated;
                tracked.ItemsSkipped = processingResult.ItemsSkipped;
                tracked.ItemsFailed = processingResult.ErrorCount;
                tracked.WarningCount = processingResult.WarningCount;
                tracked.ErrorCount = processingResult.ErrorCount;
                tracked.ErrorReportFilePath = errorReportPath;
                tracked.RedirectMapFilePath = redirectMapPath;
                tracked.SummaryJson = JsonSerializer.Serialize(summary, JsonOptions);
                tracked.CompletedAtUtc = DateTime.UtcNow;

                if (processingResult.Issues.Count > 0)
                {
                    db.DataSyncIssues.AddRange(processingResult.Issues.Take(5000));
                }

                if (processingResult.Records.Count > 0)
                {
                    db.DataSyncRunRecords.AddRange(processingResult.Records);
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            saveScope.Complete();
        }

        await progressNotifier.PublishProgressAsync(new DataSyncProgressUpdate
        {
            RunId = run.Id,
            EntityType = run.EntityType,
            Direction = run.Direction,
            Status = finalStatus,
            StatusLabel = DataSyncHelpers.GetRunStatusLabel(finalStatus),
            StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(finalStatus),
            Stage = summary.VerificationMessage ?? "Completed",
            ProcessedItems = processingResult.ItemsProcessed,
            TotalItems = Math.Max(run.TotalItems, processingResult.ItemsProcessed),
            CreatedCount = processingResult.ItemsCreated,
            UpdatedCount = processingResult.ItemsUpdated,
            SkippedCount = processingResult.ItemsSkipped,
            WarningCount = processingResult.WarningCount,
            ErrorCount = processingResult.ErrorCount
        }, ct);
    }

    private async Task ExecuteExportRunAsync(DataSyncRun run, CancellationToken ct)
    {
        if (!_processors.TryGetValue(run.EntityType, out var processor))
        {
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Failed, $"No export processor for '{run.EntityType}'.", null, ct);
            return;
        }

        var exportReq = DeserializeOrDefault<StartDataSyncExportDto>(run.OptionsJson) ?? new StartDataSyncExportDto
        {
            EntityType = run.EntityType,
            SourceAdapterAlias = run.SourceAdapterAlias
        };

        var suggestedName = $"merchello-{run.EntityType.ToString().ToLowerInvariant()}-export-{DateTime.UtcNow:yyyyMMddHHmmss}.csv";
        var (fileName, filePath, stream) = await artifactService.CreateArtifactAsync("exports", suggestedName, ct);
        int itemCount;
        int rowCount;
        try
        {
            await using (stream)
            {
                (itemCount, rowCount) = await processor.ExportStreamAsync(exportReq, stream, csvEngine, ct);
            }
        }
        catch
        {
            await artifactService.DeleteIfExistsAsync(filePath, CancellationToken.None);
            throw;
        }

        var summary = new DataSyncRunSummaryDto
        {
            VerificationMessage = $"Exported {itemCount} {run.EntityType.ToString().ToLowerInvariant()} ({rowCount} CSV rows)."
        };

        using (var saveScope = efCoreScopeProvider.CreateScope())
        {
            await saveScope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == run.Id, ct);
                tracked.Status = DataSyncRunStatus.Completed;
                tracked.CurrentStage = DataSyncStage.Verification;
                tracked.StageMessage = summary.VerificationMessage;
                tracked.TotalItems = itemCount;
                tracked.ItemsProcessed = itemCount;
                tracked.OutputFileName = fileName;
                tracked.OutputFilePath = filePath;
                tracked.SummaryJson = JsonSerializer.Serialize(summary, JsonOptions);
                tracked.CompletedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return true;
            });
            saveScope.Complete();
        }

        await progressNotifier.PublishProgressAsync(new DataSyncProgressUpdate
        {
            RunId = run.Id,
            EntityType = run.EntityType,
            Direction = run.Direction,
            Status = DataSyncRunStatus.Completed,
            StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Completed),
            StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Completed),
            Stage = summary.VerificationMessage ?? "Export complete",
            ProcessedItems = itemCount,
            TotalItems = itemCount
        }, ct);
    }

    private async Task PersistProgressSnapshotAsync(DataSyncProgressUpdate progress, CancellationToken ct)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns.FirstOrDefaultAsync(r => r.Id == progress.RunId, ct);
                if (tracked == null || tracked.Status != DataSyncRunStatus.Running)
                {
                    return false;
                }

                tracked.StageMessage = DataSyncHelpers.Truncate(progress.Stage, 300);
                tracked.TotalItems = Math.Max(tracked.TotalItems, progress.TotalItems);
                tracked.ItemsProcessed = progress.ProcessedItems;
                tracked.ItemsCreated = progress.CreatedCount;
                tracked.ItemsUpdated = progress.UpdatedCount;
                tracked.ItemsSkipped = progress.SkippedCount;
                tracked.WarningCount = progress.WarningCount;
                tracked.ErrorCount = progress.ErrorCount;
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Non-fatal progress snapshot update error for run {RunId}", progress.RunId);
        }
    }

    private async Task MarkRunTerminalAsync(
        Guid runId,
        DataSyncRunStatus status,
        string? message,
        string? summaryJson,
        CancellationToken ct)
    {
        DataSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DataSyncRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
                if (tracked == null)
                {
                    return null;
                }

                tracked.Status = status;
                tracked.CompletedAtUtc = DateTime.UtcNow;
                tracked.ErrorMessage = status == DataSyncRunStatus.Failed ? message : tracked.ErrorMessage;
                tracked.StageMessage = DataSyncHelpers.Truncate(message, 300);
                if (summaryJson != null)
                {
                    tracked.SummaryJson = summaryJson;
                }

                await db.SaveChangesAsync(ct);
                return tracked;
            });
            scope.Complete();
        }

        if (run != null)
        {
            await progressNotifier.PublishProgressAsync(new DataSyncProgressUpdate
            {
                RunId = run.Id,
                EntityType = run.EntityType,
                Direction = run.Direction,
                Status = status,
                StatusLabel = DataSyncHelpers.GetRunStatusLabel(status),
                StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(status),
                Stage = message ?? status.ToString(),
                ProcessedItems = run.ItemsProcessed,
                TotalItems = run.TotalItems,
                CreatedCount = run.ItemsCreated,
                UpdatedCount = run.ItemsUpdated,
                SkippedCount = run.ItemsSkipped,
                WarningCount = run.WarningCount,
                ErrorCount = run.ErrorCount,
                Message = message
            }, ct);
        }
    }

    private async Task<DataSyncTableDocument?> LoadAndParseSessionDocumentAsync(
        string? filePath,
        DataSyncImportOptionsDto options,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides,
        CancellationToken ct)
    {
        var stream = await artifactService.OpenReadAsync(filePath, ct);
        if (stream == null)
        {
            return null;
        }

        await using (stream)
        {
            return await csvEngine.ParseAndInspectAsync(stream, options, overrides, ct);
        }
    }

    private (IImportSourceAdapter Adapter, DataSyncEntityType? EntityType) DetectBestAdapter(IReadOnlyList<string> headers)
    {
        IImportSourceAdapter? bestAdapter = null;
        DataSyncEntityType? bestEntity = null;
        var bestConfidence = -1d;

        foreach (var adapter in _adapters)
        {
            if (adapter.CanDetect(headers, out var detectedEntity, out var confidence) && confidence > bestConfidence)
            {
                bestConfidence = confidence;
                bestAdapter = adapter;
                bestEntity = detectedEntity;
            }
        }

        return (bestAdapter ?? ResolveAdapter(GenericCsvSourceAdapter.AdapterAlias), bestEntity);
    }

    private IImportSourceAdapter ResolveAdapter(string? alias)
    {
        if (!string.IsNullOrWhiteSpace(alias))
        {
            var found = _adapters.FirstOrDefault(a => string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase));
            if (found != null)
            {
                return found;
            }
        }

        return _adapters.FirstOrDefault(a => a.Alias == ShopifyCsvSourceAdapter.AdapterAlias)
            ?? _adapters.First();
    }

    private DataSyncEntityType DetectEntityFallback(IReadOnlyList<string> headers)
    {
        var (_, detected) = DetectBestAdapter(headers);
        return detected ?? DataSyncEntityType.Products;
    }

    private static DataSyncSessionDto MapSessionDto(DataSyncSession s) =>
        new()
        {
            Id = s.Id,
            StoreId = s.StoreId,
            EntityType = s.EntityType,
            EntityTypeLabel = s.EntityType.ToString(),
            SourceAdapterAlias = s.SourceAdapterAlias,
            Status = s.Status,
            OriginalFileName = s.OriginalFileName,
            FileSizeBytes = s.FileSizeBytes,
            TotalRows = s.TotalRows,
            DistinctEntityCount = s.DistinctEntityCount,
            Headers = DeserializeOrDefault<List<string>>(s.HeadersJson) ?? [],
            TargetFields = [.. DataSyncTargetSchema.GetFields(s.EntityType)],
            ColumnMappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(s.ColumnMappingsJson) ?? [],
            CellOverrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(s.CellOverridesJson) ?? [],
            Options = DeserializeOrDefault<DataSyncImportOptionsDto>(s.OptionsJson) ?? new DataSyncImportOptionsDto(),
            FileHealth = DeserializeOrDefault<DataSyncFileHealthDto>(s.FileHealthJson) ?? new DataSyncFileHealthDto(),
            Validation = DeserializeOrDefault<DataSyncValidationResultDto>(s.LastValidationJson),
            DryRunPreview = DeserializeOrDefault<DataSyncDryRunPreviewDto>(s.DryRunPreviewJson),
            DateCreatedUtc = s.DateCreatedUtc,
            DateUpdatedUtc = s.DateUpdatedUtc
        };

    private static DataSyncRunDto MapRunDto(DataSyncRun r)
    {
        var progressPct = r.Status is DataSyncRunStatus.Completed or DataSyncRunStatus.CompletedWithErrors or DataSyncRunStatus.Reverted
            ? 100
            : r.TotalItems > 0
                ? Math.Clamp((int)Math.Round((double)r.ItemsProcessed / r.TotalItems * 100d), 0, 99)
                : 0;

        return new DataSyncRunDto
        {
            Id = r.Id,
            StoreId = r.StoreId,
            SessionId = r.SessionId,
            Direction = r.Direction,
            DirectionLabel = r.Direction.ToString(),
            EntityType = r.EntityType,
            EntityTypeLabel = r.EntityType.ToString(),
            SourceAdapterAlias = r.SourceAdapterAlias,
            Status = r.Status,
            StatusLabel = DataSyncHelpers.GetRunStatusLabel(r.Status),
            StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(r.Status),
            CurrentStage = r.CurrentStage,
            StageMessage = r.StageMessage,
            TotalItems = r.TotalItems,
            ItemsProcessed = r.ItemsProcessed,
            ItemsCreated = r.ItemsCreated,
            ItemsUpdated = r.ItemsUpdated,
            ItemsSkipped = r.ItemsSkipped,
            ItemsFailed = r.ItemsFailed,
            WarningCount = r.WarningCount,
            ErrorCount = r.ErrorCount,
            ProgressPercent = progressPct,
            RequestedByUserName = r.RequestedByUserName,
            InputFileName = r.InputFileName,
            OutputFileName = r.OutputFileName,
            CanCancel = r.Status is DataSyncRunStatus.Queued or DataSyncRunStatus.Running,
            CanRevert = r.Direction == DataSyncDirection.Import &&
                        r.Status is DataSyncRunStatus.Completed or DataSyncRunStatus.CompletedWithErrors or DataSyncRunStatus.Cancelled or DataSyncRunStatus.Failed,
            HasExportArtifact = !string.IsNullOrWhiteSpace(r.OutputFilePath),
            HasErrorReport = !string.IsNullOrWhiteSpace(r.ErrorReportFilePath),
            HasRedirectMap = !string.IsNullOrWhiteSpace(r.RedirectMapFilePath),
            StartedAtUtc = r.StartedAtUtc,
            CompletedAtUtc = r.CompletedAtUtc,
            RevertedAtUtc = r.RevertedAtUtc,
            DateCreatedUtc = r.DateCreatedUtc,
            ErrorMessage = r.ErrorMessage,
            Summary = DeserializeOrDefault<DataSyncRunSummaryDto>(r.SummaryJson)
        };
    }

    private static DataSyncIssueDto MapIssueDto(DataSyncIssue i) =>
        new()
        {
            Id = i.Id,
            RunId = i.RunId,
            Severity = i.Severity,
            SeverityLabel = DataSyncHelpers.GetSeverityLabel(i.Severity),
            SeverityCssClass = DataSyncHelpers.GetSeverityCssClass(i.Severity),
            Stage = i.Stage,
            Code = i.Code,
            Message = i.Message,
            RowNumber = i.RowNumber,
            EntityKey = i.EntityKey,
            Field = i.Field,
            RawValue = i.RawValue,
            SuggestedValue = i.SuggestedValue,
            AutoFixCode = i.AutoFixCode,
            DateCreatedUtc = i.DateCreatedUtc
        };

    private static T? DeserializeOrDefault<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch
        {
            return default;
        }
    }

    private static int GetMetricInt(Dictionary<string, object> metrics, string key)
    {
        if (!metrics.TryGetValue(key, out var val) || val == null)
        {
            return 0;
        }

        try
        {
            return Convert.ToInt32(val.UnwrapJsonElement(), CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private bool EnsureConcreteStoreScopeForWrite<T>(CrudResult<T> result)
    {
        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Please select a specific store before importing or exporting data.");
            return false;
        }

        return true;
    }

    private async Task<(HashSet<Guid>? AllowedProductRootIds, HashSet<Guid>? AllowedWarehouseIds)>
        ResolveAllowedCatalogAndWarehouseIdsAsync(CancellationToken cancellationToken)
    {
        if (storeContext == null || multiStoreService == null)
        {
            return (null, null);
        }

        var filter = storeContext.GetScopeFilter();
        if (filter.IsUnrestrictedAllStores)
        {
            return (null, null);
        }

        if (filter.IsAllStores && filter.AllowedStoreIds != null)
        {
            var storeIds = filter.AllowedStoreIds.ToList();
            if (storeIds.Count == 0 && !filter.AllowedIncludesDefault)
            {
                return ([], []);
            }

            if (filter.AllowedIncludesDefault)
            {
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                if (defaultStore != null && !storeIds.Contains(defaultStore.Id))
                {
                    storeIds.Add(defaultStore.Id);
                }
            }

            var mergedRoots = new HashSet<Guid>();
            var unrestrictedRoots = false;
            var mergedWarehouses = new HashSet<Guid>();
            var unrestrictedWarehouses = false;

            foreach (var sid in storeIds)
            {
                if (!unrestrictedRoots)
                {
                    var roots = await multiStoreService.GetAllowedProductRootIdsAsync(sid, cancellationToken);
                    if (roots == null)
                    {
                        unrestrictedRoots = true;
                    }
                    else
                    {
                        mergedRoots.UnionWith(roots);
                    }
                }

                if (!unrestrictedWarehouses)
                {
                    var whs = await multiStoreService.GetAllowedWarehouseIdsAsync(sid, cancellationToken);
                    if (whs == null)
                    {
                        unrestrictedWarehouses = true;
                    }
                    else
                    {
                        mergedWarehouses.UnionWith(whs);
                    }
                }
            }

            return (
                unrestrictedRoots ? null : mergedRoots,
                unrestrictedWarehouses ? null : mergedWarehouses);
        }

        if (storeContext.CurrentStoreId == Guid.Empty)
        {
            return (null, null);
        }

        var allowedRoots = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, cancellationToken);
        var allowedWarehouses = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken);
        return (allowedRoots, allowedWarehouses);
    }
}
