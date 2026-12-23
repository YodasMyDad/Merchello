using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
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
    IMerchelloMultiStoreService? multiStoreService = null,
    ICustomerService? customerService = null,
    ICacheService? cacheService = null) : IDataSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly ConcurrentDictionary<Guid, byte> ActiveReverts = new();

    /// <summary>
    /// A revert claim (<see cref="DataSyncRun.RevertedAtUtc"/> set while the status never reached
    /// <see cref="DataSyncRunStatus.Reverted"/>) older than this was abandoned by a crashed process and may be taken over.
    /// A live revert refreshes its claim every <see cref="RevertClaimHeartbeatInterval"/>.
    /// </summary>
    private static readonly TimeSpan StaleRevertClaimThreshold = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RevertClaimHeartbeatInterval = TimeSpan.FromMinutes(5);
    private const int StageMessageMaxLength = 500;

    private readonly DataSyncSettings _settings = options.Value;
    private readonly List<IImportSourceAdapter> _adapters = adapters.ToList();
    private readonly Dictionary<DataSyncEntityType, IDataSyncEntityProcessor> _processors =
        processors.ToDictionary(p => p.EntityType);

    public async Task<DataSyncMigrationOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var (allowedProductRootIds, allowedWarehouseIds) = await ResolveAllowedCatalogAndWarehouseIdsAsync(cancellationToken);
        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, cancellationToken);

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

            var shippingOptionQuery = db.ShippingOptions.AsNoTracking();
            if (allowedWarehouseIds != null)
            {
                shippingOptionQuery = allowedWarehouseIds.Count == 0
                    ? shippingOptionQuery.Where(_ => false)
                    : shippingOptionQuery.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
            }

            var shippingOptionCount = await shippingOptionQuery.CountAsync(cancellationToken);

            var scopedInvoices = db.Invoices.AsNoTracking().ApplyStoreScope(storeContext, i => i.StoreId);
            var totalInvoiceCount = await scopedInvoices.CountAsync(cancellationToken);

            int customerCount;
            int addressCount;
            List<(string Email, Dictionary<string, object> ExtendedData)> unlinkedCustomers;
            if (isRestrictedStoreScope)
            {
                var storeInvoiceCustomerIds = scopedInvoices
                    .Select(i => i.CustomerId);
                var storeRunIdsForCustomers = db.DataSyncRuns.AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Select(r => r.Id);
                var storeCreatedCustomerIds = db.DataSyncRunRecords.AsNoTracking()
                    .Where(r => r.EntityKind == "Customer" &&
                                r.Action == DataSyncRecordAction.Created &&
                                storeRunIdsForCustomers.Contains(r.RunId))
                    .Select(r => r.EntityId);
                customerCount = await db.Customers.AsNoTracking()
                    .Where(c => !c.IsAnonymized &&
                                (storeInvoiceCustomerIds.Contains(c.Id) ||
                                 storeCreatedCustomerIds.Contains(c.Id)))
                    .CountAsync(cancellationToken);
                addressCount = await db.CustomerAddresses.AsNoTracking()
                    .Where(a => storeInvoiceCustomerIds.Contains(a.CustomerId) ||
                                storeCreatedCustomerIds.Contains(a.CustomerId))
                    .CountAsync(cancellationToken);
                unlinkedCustomers = (await db.Customers.AsNoTracking()
                    .Where(c => !c.IsAnonymized &&
                                c.MemberKey == null &&
                                (storeInvoiceCustomerIds.Contains(c.Id) ||
                                 storeCreatedCustomerIds.Contains(c.Id)))
                    .Select(c => new { c.Email, c.ExtendedData })
                    .ToListAsync(cancellationToken))
                    .Select(c => (c.Email, c.ExtendedData))
                    .ToList();
            }
            else
            {
                customerCount = await db.Customers.AsNoTracking().CountAsync(c => !c.IsAnonymized, cancellationToken);
                addressCount = await db.CustomerAddresses.AsNoTracking().CountAsync(cancellationToken);
                unlinkedCustomers = (await db.Customers.AsNoTracking()
                    .Where(c => !c.IsAnonymized && c.MemberKey == null)
                    .Select(c => new { c.Email, c.ExtendedData })
                    .ToListAsync(cancellationToken))
                    .Select(c => (c.Email, c.ExtendedData))
                    .ToList();
            }

            var pendingActivationCustomerCount = unlinkedCustomers.Count(c =>
                IsInvitableActivationEmail(c.Email, c.ExtendedData));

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

            var reviewCount = await db.ProductReviews.AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .CountAsync(cancellationToken);

            var activeRunEntity = recentRuns.FirstOrDefault(r => r.Status is DataSyncRunStatus.Running or DataSyncRunStatus.Queued);

            return new DataSyncMigrationOverviewDto
            {
                ProductRootCount = rootCount,
                VariantCount = variantCount,
                WarehouseCount = warehouses.Count,
                ShippingOptionCount = shippingOptionCount,
                CustomerCount = customerCount,
                CustomerAddressCount = addressCount,
                PendingActivationCustomerCount = pendingActivationCustomerCount,
                TotalInvoiceCount = totalInvoiceCount,
                ImportedInvoiceCount = importedInvoiceCount,
                ReviewCount = reviewCount,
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
            parameters.AllowedEntityTypes,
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
            allowedEntityTypes: null,
            cancellationToken: cancellationToken);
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

        if (session.Status == DataSyncSessionStatus.Committed)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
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
        var updatedSession = await TryPersistMutableSessionUpdateAsync(sessionId, session, cancellationToken);
        if (updatedSession == null)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
            return result;
        }

        result.ResultObject = MapSessionDto(updatedSession);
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

        if (session.Status == DataSyncSessionStatus.Committed)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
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
        var updatedSession = await TryPersistMutableSessionUpdateAsync(sessionId, session, cancellationToken);
        if (updatedSession == null)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
            return result;
        }

        result.ResultObject = MapSessionDto(updatedSession);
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

        if (session.Status == DataSyncSessionStatus.Committed)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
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
        var updatedSession = await TryPersistMutableSessionUpdateAsync(sessionId, session, cancellationToken);
        if (updatedSession == null)
        {
            result.AddErrorMessage("Cannot modify a session that has already been committed.");
            return result;
        }

        result.ResultObject = MapSessionDto(updatedSession);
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
            DataSyncEntityType.Shipping => "OptionName",
            DataSyncEntityType.Reviews => "ProductHandle",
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

        var committedSnapshotJson = JsonSerializer.Serialize(
            new DataSyncCommittedRunSnapshot(
                IsSnapshot: true,
                Options: options,
                ColumnMappings: mappings,
                CellOverrides: overrides),
            JsonOptions);

        var run = runFactory.CreateImportRun(session, committedSnapshotJson, requestedByUserId, requestedByUserName);
        run.StoreId ??= storeContext?.GetStampStoreId();
        var nowUtc = DateTime.UtcNow;

        bool committed;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            committed = await writeScope.ExecuteWriteWithContextAsync(async db =>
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
        await scope.ExecuteWriteWithContextAsync(async db =>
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
            run = await scope.ExecuteWriteWithContextAsync(async db =>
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

    [CrossStoreQuery("Stock is shared: a revert must see the later imports of every store, or it would overwrite their stock levels. Only a count reaches the caller.")]
    public async Task<CrudResult<DataSyncRunDto>> RevertRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncRunDto>();

        if (!ActiveReverts.TryAdd(runId, 0))
        {
            result.AddErrorMessage("A revert operation is already in progress for this run.");
            return result;
        }

        var revertClaimedInDb = false;
        try
        {
            List<DataSyncRunRecord> records;
            DataSyncRun? run;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (run, records, revertClaimedInDb) = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var r = await db.DataSyncRuns
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
                    if (r == null)
                    {
                        return ((DataSyncRun?)null, new List<DataSyncRunRecord>(), false);
                    }

                    if (r.Direction != DataSyncDirection.Import ||
                        r.Status is not (DataSyncRunStatus.Completed or DataSyncRunStatus.CompletedWithErrors or DataSyncRunStatus.Cancelled or DataSyncRunStatus.Failed))
                    {
                        return ((DataSyncRun?)r, new List<DataSyncRunRecord>(), false);
                    }

                    // Atomically claim the run for revert across nodes. An unclaimed run (RevertedAtUtc == null) can be
                    // claimed, and so can a claim abandoned by a crashed revert: still un-reverted and not refreshed
                    // for longer than StaleRevertClaimThreshold (a live revert keeps its claim fresh).
                    var claimedAtUtc = DateTime.UtcNow;
                    var staleClaimCutoffUtc = claimedAtUtc - StaleRevertClaimThreshold;
                    var claimedRows = await db.DataSyncRuns
                        .Where(x => x.Id == runId &&
                                    x.Direction == DataSyncDirection.Import &&
                                    (x.Status == DataSyncRunStatus.Completed ||
                                     x.Status == DataSyncRunStatus.CompletedWithErrors ||
                                     x.Status == DataSyncRunStatus.Cancelled ||
                                     x.Status == DataSyncRunStatus.Failed) &&
                                    (x.RevertedAtUtc == null || x.RevertedAtUtc < staleClaimCutoffUtc))
                        .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.RevertedAtUtc, claimedAtUtc)
                                .SetProperty(x => x.StageMessage, "Reverting..."),
                            cancellationToken);

                    if (claimedRows != 1)
                    {
                        return ((DataSyncRun?)r, new List<DataSyncRunRecord>(), false);
                    }

                    var recs = await db.DataSyncRunRecords
                        .Where(x => x.RunId == runId)
                        .OrderByDescending(x => x.DateCreatedUtc)
                        .ToListAsync(cancellationToken);
                    return ((DataSyncRun?)r, recs, true);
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

            if (!revertClaimedInDb)
            {
                result.AddErrorMessage("This run is already being reverted or has already been reverted.");
                return result;
            }

            var revertStoreTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, cancellationToken);
            using var revertStoreScope = storeContext.BeginResolvedStoreScope(revertStoreTarget);

            var tally = new RevertTally();
            var claimRefreshedUtc = DateTime.UtcNow;

            // 0. Updated records carry no before-image, so their previous values cannot be restored.
            //    Count them (and any created kind this method does not handle) so the outcome never reads as a clean rollback.
            var createdEntities = records
                .Where(r => r.Action == DataSyncRecordAction.Created)
                .Select(r => (r.EntityKind, r.EntityId))
                .ToHashSet();
            foreach (var updatedKind in records
                         .Where(r => r.Action == DataSyncRecordAction.Updated &&
                                     r.EntityKind != "InventoryStock" &&
                                     !createdEntities.Contains((r.EntityKind, r.EntityId)))
                         .GroupBy(r => r.EntityKind, StringComparer.Ordinal))
            {
                tally.Skip(
                    $"updated {DescribeRevertRecordKind(updatedKind.Key)} record(s) whose previous values were not stored",
                    updatedKind.Select(r => r.EntityId).Distinct().Count());
            }

            tally.Skip(
                "created record(s) of a kind that cannot be reverted",
                records.Count(r => r.Action == DataSyncRecordAction.Created &&
                                   r.EntityKind is not ("Invoice" or "Customer" or "ProductRoot" or "ShippingOption" or "Warehouse" or "ProductReview" or "PriceList")));

            // 1. Revert created Invoices first (cascades Orders, LineItems, Shipments and the payments the import created).
            //    An invoice that gained payments, shipments, returns or subscription links after the import is kept:
            //    deleting it would destroy real financial history (Return / SubscriptionInvoice FKs also restrict the delete).
            var invoiceImportedAtUtc = records
                .Where(r => r.EntityKind == "Invoice" && r.Action == DataSyncRecordAction.Created)
                .GroupBy(r => r.EntityId)
                .ToDictionary(g => g.Key, g => g.Min(r => r.DateCreatedUtc));

            if (invoiceImportedAtUtc.Count > 0)
            {
                int removedInvoices;
                int keptInvoices;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (removedInvoices, keptInvoices) = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var removed = 0;
                        var kept = 0;
                        foreach (var chunk in invoiceImportedAtUtc.Keys.Chunk(100))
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

                            var returnedInvoiceIds = (await db.Returns.AsNoTracking()
                                    .Where(r => chunk.Contains(r.InvoiceId))
                                    .Select(r => r.InvoiceId)
                                    .Distinct()
                                    .ToListAsync(cancellationToken))
                                .ToHashSet();
                            var subscriptionInvoiceIds = (await db.SubscriptionInvoices.AsNoTracking()
                                    .Where(si => chunk.Contains(si.InvoiceId))
                                    .Select(si => si.InvoiceId)
                                    .Distinct()
                                    .ToListAsync(cancellationToken))
                                .ToHashSet();

                            foreach (var invoice in invoices)
                            {
                                if (returnedInvoiceIds.Contains(invoice.Id) ||
                                    subscriptionInvoiceIds.Contains(invoice.Id) ||
                                    HasPostImportActivity(invoice, invoiceImportedAtUtc[invoice.Id]))
                                {
                                    kept++;
                                    continue;
                                }

                                db.Invoices.Remove(invoice);
                                removed++;
                            }
                        }

                        await db.SaveChangesAsync(cancellationToken);
                        return (removed, kept);
                    });
                    scope.Complete();
                }

                tally.Reverted += removedInvoices;
                tally.Skip(
                    "imported invoice(s) with payments, shipments, returns or subscription links recorded after the import",
                    keptInvoices);
                claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
            }

            // 2. Revert created Customers (ONLY when zero financial/member/operational history exists).
            //    The delete goes through ICustomerService so unenforced references (segment members, abandoned checkouts,
            //    discount usages, upsell events...) are cleaned up and the customer notifications are published.
            var createdCustomerIds = records
                .Where(r => r.EntityKind == "Customer" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            if (createdCustomerIds.Count > 0)
            {
                List<Guid> deletableCustomerIds;
                int keptCustomers;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (deletableCustomerIds, keptCustomers) = await scope.ExecuteWithContextAsync(async db =>
                    {
                        List<Guid> deletable = [];
                        var kept = 0;
                        foreach (var chunk in createdCustomerIds.Chunk(100))
                        {
                            var protectedIds = new HashSet<Guid>();

                            foreach (var id in await db.Invoices.AsNoTracking()
                                .Where(i => chunk.Contains(i.CustomerId))
                                .Select(i => i.CustomerId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.DraftOrders.AsNoTracking()
                                .Where(d => d.CustomerId.HasValue && chunk.Contains(d.CustomerId.Value))
                                .Select(d => d.CustomerId!.Value).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.GiftCards.AsNoTracking()
                                .Where(g => (g.PurchasedByCustomerId.HasValue && chunk.Contains(g.PurchasedByCustomerId.Value)) ||
                                            (g.IssuedToCustomerId.HasValue && chunk.Contains(g.IssuedToCustomerId.Value)))
                                .Select(g => new { g.PurchasedByCustomerId, g.IssuedToCustomerId })
                                .ToListAsync(cancellationToken))
                            {
                                if (id.PurchasedByCustomerId.HasValue) protectedIds.Add(id.PurchasedByCustomerId.Value);
                                if (id.IssuedToCustomerId.HasValue) protectedIds.Add(id.IssuedToCustomerId.Value);
                            }

                            foreach (var id in await db.Subscriptions.AsNoTracking()
                                .Where(s => chunk.Contains(s.CustomerId))
                                .Select(s => s.CustomerId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.SavedPaymentMethods.AsNoTracking()
                                .Where(spm => chunk.Contains(spm.CustomerId))
                                .Select(spm => spm.CustomerId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.Baskets.AsNoTracking()
                                .Where(b => b.CustomerId.HasValue && chunk.Contains(b.CustomerId.Value))
                                .Select(b => b.CustomerId!.Value).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            // Never hard-delete member-linked customers
                            var existingCustomers = await db.Customers.AsNoTracking()
                                .Where(c => chunk.Contains(c.Id))
                                .Select(c => new { c.Id, c.MemberKey })
                                .ToListAsync(cancellationToken);
                            foreach (var existingCustomer in existingCustomers)
                            {
                                if (existingCustomer.MemberKey != null || protectedIds.Contains(existingCustomer.Id))
                                {
                                    kept++;
                                }
                                else
                                {
                                    deletable.Add(existingCustomer.Id);
                                }
                            }
                        }

                        return (deletable, kept);
                    });
                    scope.Complete();
                }

                // ICustomerService.DeleteAsync opens its own short scopes and re-checks its financial/legal blockers
                var unavailableCustomers = 0;
                foreach (var customerId in deletableCustomerIds)
                {
                    if (customerService == null)
                    {
                        unavailableCustomers++;
                        continue;
                    }

                    var deleteResult = await customerService.DeleteAsync(customerId, cancellationToken);
                    if (deleteResult.Success)
                    {
                        tally.Reverted++;
                    }
                    else
                    {
                        keptCustomers++;
                    }

                    claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
                }

                tally.Skip("imported customer(s) with order, payment, account or other history", keptCustomers);
                tally.Skip("imported customer(s) left in place because the customer service is unavailable", unavailableCustomers);
            }

            // 3. Revert created ProductRoots (via IProductService if not referenced by order line items)
            var createdRootIds = records
                .Where(r => r.EntityKind == "ProductRoot" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            if (createdRootIds.Count > 0)
            {
                // Roots already removed (by an earlier interrupted revert or by hand) are not failures
                HashSet<Guid> existingRootIds;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    existingRootIds = await scope.ExecuteWithContextAsync(async db =>
                    {
                        var found = new HashSet<Guid>();
                        foreach (var chunk in createdRootIds.Chunk(100))
                        {
                            foreach (var id in await db.RootProducts.AsNoTracking()
                                .Where(r => chunk.Contains(r.Id))
                                .Select(r => r.Id).ToListAsync(cancellationToken))
                            {
                                found.Add(id);
                            }
                        }

                        return found;
                    });
                    scope.Complete();
                }

                var keptRoots = 0;
                foreach (var rootId in createdRootIds.Where(existingRootIds.Contains))
                {
                    var deleteRes = await productService.DeleteProductRoot(rootId, cancellationToken);
                    if (deleteRes.Success)
                    {
                        tally.Reverted++;
                    }
                    else
                    {
                        keptRoots++;
                    }

                    claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
                }

                tally.Skip("imported product(s) that could not be deleted", keptRoots);
            }

            if (records.Any(r => r.EntityKind == "ProductRoot"))
            {
                tally.Note("Product types, collections, tax groups and media created by the import are not removed.");
            }

            // 4. Restore previous InventoryStock levels + TrackStock. The before-image is only written back while the row
            //    is still exactly as this run left it: a row a LATER run imported, or whose level changed since (sales,
            //    manual edits), is left alone. ReorderPoint / ReorderQuantity are never touched by the import, so the
            //    revert keeps whatever they are now.
            var stockRecords = records
                .Where(r => r.EntityKind == "InventoryStock" && r.Action == DataSyncRecordAction.Updated)
                .ToList();

            if (stockRecords.Count > 0)
            {
                // records are ordered newest first: entries[0] holds the level this run last imported for a row,
                // entries[^1] holds the level the row had before this run first touched it
                var stockRows = new Dictionary<(Guid ProductId, Guid WarehouseId), List<(DataSyncRunRecord Record, StockRecordKey Key)>>();
                var unreadableStockRecords = 0;
                foreach (var stockRecord in stockRecords)
                {
                    var key = ParseStockRecordKey(stockRecord.ExternalKey);
                    if (key == null)
                    {
                        unreadableStockRecords++;
                        continue;
                    }

                    var rowKey = (stockRecord.EntityId, key.WarehouseId);
                    if (!stockRows.TryGetValue(rowKey, out var entries))
                    {
                        stockRows[rowKey] = entries = [];
                    }

                    entries.Add((stockRecord, key));
                }

                // Stock records other inventory imports wrote for the same rows (only runs that finished after this one
                // started can be later than it)
                var runStartedUtc = run.StartedAtUtc ?? run.DateCreatedUtc;
                Dictionary<(Guid ProductId, Guid WarehouseId), List<(DateTime CreatedUtc, bool RunReverted)>> otherRunTouches;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    otherRunTouches = await scope.ExecuteWithContextAsync(async db =>
                    {
                        var touches = new Dictionary<(Guid ProductId, Guid WarehouseId), List<(DateTime CreatedUtc, bool RunReverted)>>();
                        var otherRuns = await db.DataSyncRuns.AsNoTracking()
                            .Where(r => r.Id != runId &&
                                        r.Direction == DataSyncDirection.Import &&
                                        r.EntityType == DataSyncEntityType.Inventory &&
                                        (r.CompletedAtUtc == null || r.CompletedAtUtc >= runStartedUtc))
                            .Select(r => new { r.Id, r.Status })
                            .ToListAsync(cancellationToken);

                        foreach (var runChunk in otherRuns.Chunk(100))
                        {
                            var otherRunIds = runChunk.Select(r => r.Id).ToList();
                            var revertedRunIds = runChunk
                                .Where(r => r.Status == DataSyncRunStatus.Reverted)
                                .Select(r => r.Id)
                                .ToHashSet();
                            var otherRecords = await db.DataSyncRunRecords.AsNoTracking()
                                .Where(r => otherRunIds.Contains(r.RunId) && r.EntityKind == "InventoryStock")
                                .Select(r => new { r.RunId, r.EntityId, r.ExternalKey, r.DateCreatedUtc })
                                .ToListAsync(cancellationToken);

                            foreach (var otherRecord in otherRecords)
                            {
                                var otherKey = ParseStockRecordKey(otherRecord.ExternalKey);
                                if (otherKey == null)
                                {
                                    continue;
                                }

                                var rowKey = (otherRecord.EntityId, otherKey.WarehouseId);
                                if (!stockRows.ContainsKey(rowKey))
                                {
                                    continue;
                                }

                                if (!touches.TryGetValue(rowKey, out var rowTouches))
                                {
                                    touches[rowKey] = rowTouches = [];
                                }

                                rowTouches.Add((otherRecord.DateCreatedUtc, revertedRunIds.Contains(otherRecord.RunId)));
                            }
                        }

                        return touches;
                    });
                    scope.Complete();
                }

                var touchedByLaterRun = 0;
                var changedSinceImport = 0;
                var failedStockRestores = 0;

                foreach (var rowChunk in stockRows.Chunk(100))
                {
                    // Read the live levels right before writing this chunk (never from a snapshot taken at the start)
                    var chunkProductIds = rowChunk.Select(r => r.Key.ProductId).Distinct().ToList();
                    Dictionary<(Guid ProductId, Guid WarehouseId), (int Stock, bool TrackStock, int? ReorderPoint, int? ReorderQuantity)> liveLevels;
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        liveLevels = await scope.ExecuteWithContextAsync(async db =>
                            (await db.ProductWarehouses.AsNoTracking()
                                .Where(pw => chunkProductIds.Contains(pw.ProductId))
                                .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.Stock, pw.TrackStock, pw.ReorderPoint, pw.ReorderQuantity })
                                .ToListAsync(cancellationToken))
                            .ToDictionary(
                                pw => (pw.ProductId, pw.WarehouseId),
                                pw => (pw.Stock, pw.TrackStock, pw.ReorderPoint, pw.ReorderQuantity)));
                        scope.Complete();
                    }

                    foreach (var (rowKey, entries) in rowChunk)
                    {
                        var lastImport = entries[0];
                        var beforeImage = entries[^1].Key;
                        var importedStock = lastImport.Key.ImportedStock;

                        // Legacy records do not store the imported level, so ANY later run on the row blocks the restore.
                        // Records that do store it only yield to later runs that are still in effect (not reverted).
                        if (otherRunTouches.TryGetValue(rowKey, out var rowTouches) &&
                            rowTouches.Any(t => t.CreatedUtc > lastImport.Record.DateCreatedUtc &&
                                                (importedStock == null || !t.RunReverted)))
                        {
                            touchedByLaterRun += entries.Count;
                            continue;
                        }

                        if (!liveLevels.TryGetValue(rowKey, out var live))
                        {
                            changedSinceImport += entries.Count;
                            continue;
                        }

                        if (live.Stock == beforeImage.PreviousStock && live.TrackStock == beforeImage.PreviousTrackStock)
                        {
                            // Already at its pre-import level (for example restored by an earlier interrupted revert)
                            tally.Reverted += entries.Count;
                            continue;
                        }

                        if (importedStock.HasValue && (live.Stock != importedStock.Value || !live.TrackStock))
                        {
                            changedSinceImport += entries.Count;
                            continue;
                        }

                        var restoreRes = await productService.UpdateVariant(beforeImage.ProductRootId, rowKey.ProductId, new UpdateVariantDto
                        {
                            WarehouseStock =
                            [
                                new UpdateWarehouseStockDto
                                {
                                    WarehouseId = rowKey.WarehouseId,
                                    Stock = beforeImage.PreviousStock,
                                    TrackStock = beforeImage.PreviousTrackStock,
                                    ReorderPoint = live.ReorderPoint,
                                    ReorderQuantity = live.ReorderQuantity
                                }
                            ]
                        }, cancellationToken);

                        if (restoreRes.Success)
                        {
                            tally.Reverted += entries.Count;
                        }
                        else
                        {
                            failedStockRestores += entries.Count;
                        }
                    }

                    claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
                }

                tally.Skip("stock level(s) imported again by a later run", touchedByLaterRun);
                tally.Skip("stock level(s) that changed since the import", changedSinceImport);
                tally.Skip("stock level(s) that could not be restored", failedStockRestores + unreadableStockRecords);
                tally.Note("HS codes and package dimensions set by the import are not restored.");
            }

            // 5. Revert created ShippingOptions (only when no Order references them)
            var createdShippingOptionIds = records
                .Where(r => r.EntityKind == "ShippingOption" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            var removedAnyShippingOption = false;
            if (createdShippingOptionIds.Count > 0)
            {
                int removedOptions;
                int keptOptions;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (removedOptions, keptOptions) = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var removed = 0;
                        var kept = 0;
                        foreach (var chunk in createdShippingOptionIds.Chunk(100))
                        {
                            var referencedIds = (await db.Orders.AsNoTracking()
                                    .Where(o => chunk.Contains(o.ShippingOptionId))
                                    .Select(o => o.ShippingOptionId)
                                    .Distinct()
                                    .ToListAsync(cancellationToken))
                                .ToHashSet();

                            var optionsToCheck = await db.ShippingOptions
                                .Where(o => chunk.Contains(o.Id))
                                .ToListAsync(cancellationToken);

                            foreach (var opt in optionsToCheck)
                            {
                                if (referencedIds.Contains(opt.Id))
                                {
                                    kept++;
                                    continue;
                                }

                                db.ShippingOptions.Remove(opt);
                                removed++;
                            }
                        }

                        await db.SaveChangesAsync(cancellationToken);
                        return (removed, kept);
                    });
                    scope.Complete();
                }

                removedAnyShippingOption = removedOptions > 0;
                tally.Reverted += removedOptions;
                tally.Skip("imported shipping option(s) already referenced by orders", keptOptions);
                claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
            }

            // 6. Revert auto-created Warehouses (only when zero shipping options, stock, product links, or orders reference them)
            var createdWarehouseIds = records
                .Where(r => r.EntityKind == "Warehouse" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            if (createdWarehouseIds.Count > 0)
            {
                int removedWarehouses;
                int keptWarehouses;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (removedWarehouses, keptWarehouses) = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var removed = 0;
                        var kept = 0;
                        foreach (var chunk in createdWarehouseIds.Chunk(100))
                        {
                            var protectedIds = new HashSet<Guid>();
                            foreach (var id in await db.ShippingOptions.AsNoTracking()
                                .Where(o => chunk.Contains(o.WarehouseId))
                                .Select(o => o.WarehouseId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.Orders.AsNoTracking()
                                .Where(o => chunk.Contains(o.WarehouseId))
                                .Select(o => o.WarehouseId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.ProductWarehouses.AsNoTracking()
                                .Where(pw => chunk.Contains(pw.WarehouseId))
                                .Select(pw => pw.WarehouseId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            foreach (var id in await db.ProductRootWarehouses.AsNoTracking()
                                .Where(prw => chunk.Contains(prw.WarehouseId))
                                .Select(prw => prw.WarehouseId).Distinct().ToListAsync(cancellationToken))
                            {
                                protectedIds.Add(id);
                            }

                            var warehousesToCheck = await db.Warehouses
                                .Where(w => chunk.Contains(w.Id))
                                .ToListAsync(cancellationToken);

                            foreach (var wh in warehousesToCheck)
                            {
                                if (protectedIds.Contains(wh.Id))
                                {
                                    kept++;
                                    continue;
                                }

                                db.Warehouses.Remove(wh);
                                removed++;
                            }
                        }

                        await db.SaveChangesAsync(cancellationToken);
                        return (removed, kept);
                    });
                    scope.Complete();
                }

                tally.Reverted += removedWarehouses;
                tally.Skip("auto-created warehouse(s) still referenced by shipping options, products, or orders", keptWarehouses);
                claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
            }

            if (removedAnyShippingOption && cacheService != null)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, cancellationToken);
            }

            // 7. Revert created ProductReviews
            var createdReviewIds = records
                .Where(r => r.EntityKind == "ProductReview" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            if (createdReviewIds.Count > 0)
            {
                int removedReviews;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    removedReviews = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var removed = 0;
                        foreach (var chunk in createdReviewIds.Chunk(100))
                        {
                            var reviewsToRemove = await db.ProductReviews
                                .Where(r => chunk.Contains(r.Id))
                                .ToListAsync(cancellationToken);
                            if (reviewsToRemove.Count > 0)
                            {
                                db.ProductReviews.RemoveRange(reviewsToRemove);
                                removed += reviewsToRemove.Count;
                            }
                        }

                        await db.SaveChangesAsync(cancellationToken);
                        return removed;
                    });
                    scope.Complete();
                }

                tally.Reverted += removedReviews;
                if (removedReviews > 0 && cacheService != null)
                {
                    await cacheService.RemoveByTagAsync(Constants.CacheTags.Reviews, cancellationToken);
                }

                claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
            }

            // 8. Revert auto-created PriceLists (only if they have no remaining entries for surviving products)
            var createdPriceListIds = records
                .Where(r => r.EntityKind == "PriceList" && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.EntityId)
                .Distinct()
                .ToList();

            if (createdPriceListIds.Count > 0)
            {
                int removedPriceLists;
                int keptPriceLists;
                int removedOrphanedEntries;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (removedPriceLists, keptPriceLists, removedOrphanedEntries) = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var removed = 0;
                        var kept = 0;
                        var orphanedRemoved = 0;
                        var priceLists = await db.PriceLists
                            .Include(pl => pl.Entries)
                            .Where(pl => createdPriceListIds.Contains(pl.Id))
                            .ToListAsync(cancellationToken);

                        var allProductIds = priceLists
                            .SelectMany(pl => pl.Entries.Select(e => e.ProductId))
                            .Distinct()
                            .ToList();
                        var existingProductIds = new HashSet<Guid>();
                        foreach (var chunk in allProductIds.Chunk(500))
                        {
                            var chunkIds = chunk.ToList();
                            var foundIds = await db.Products.AsNoTracking()
                                .Where(p => chunkIds.Contains(p.Id))
                                .Select(p => p.Id)
                                .ToListAsync(cancellationToken);
                            foreach (var id in foundIds)
                            {
                                existingProductIds.Add(id);
                            }
                        }

                        foreach (var pl in priceLists)
                        {
                            if (pl.Entries.Any(e => existingProductIds.Contains(e.ProductId)))
                            {
                                // Clean up orphaned PriceListEntries belonging to products deleted during this revert
                                var orphanedEntries = pl.Entries.Where(e => !existingProductIds.Contains(e.ProductId)).ToList();
                                if (orphanedEntries.Count > 0)
                                {
                                    db.PriceListEntries.RemoveRange(orphanedEntries);
                                    orphanedRemoved += orphanedEntries.Count;
                                }

                                kept++;
                                continue;
                            }

                            db.PriceLists.Remove(pl);
                            removed++;
                        }

                        await db.SaveChangesAsync(cancellationToken);
                        return (removed, kept, orphanedRemoved);
                    });
                    scope.Complete();
                }

                tally.Reverted += removedPriceLists;
                if (keptPriceLists > 0)
                {
                    tally.Skip("price list(s) with active entries on surviving products", keptPriceLists);
                }

                if ((removedPriceLists > 0 || removedOrphanedEntries > 0) && cacheService != null)
                {
                    await cacheService.RemoveByTagAsync(Constants.CacheTags.PriceLists, cancellationToken);
                }

                claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
            }

            // Update run status to Reverted. There is no "partially reverted" status, so the stage message and the
            // summary carry the truth: how many records were rolled back and how many could not be, and why.
            var stageMessage = tally.BuildStageMessage();
            using (var updateScope = efCoreScopeProvider.CreateScope())
            {
                await updateScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == runId, cancellationToken);
                    tracked.Status = DataSyncRunStatus.Reverted;
                    tracked.RevertedAtUtc = DateTime.UtcNow;
                    tracked.StageMessage = stageMessage;

                    var summary = DeserializeOrDefault<DataSyncRunSummaryDto>(tracked.SummaryJson) ?? new DataSyncRunSummaryDto();
                    summary.RevertedRecordCount = tally.Reverted;
                    summary.NotRevertedRecordCount = tally.NotReverted;
                    tracked.SummaryJson = JsonSerializer.Serialize(summary, JsonOptions);

                    await db.SaveChangesAsync(cancellationToken);
                    run = tracked;
                    return true;
                });
                updateScope.Complete();
            }

            result.ResultObject = MapRunDto(run);
            if (tally.NotReverted > 0)
            {
                result.AddWarningMessage(stageMessage);
            }

            return result;
        }
        catch
        {
            if (revertClaimedInDb)
            {
                try
                {
                    using var resetScope = efCoreScopeProvider.CreateScope();
                    await resetScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        await db.DataSyncRuns
                            .Where(x => x.Id == runId && x.Status != DataSyncRunStatus.Reverted)
                            .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(x => x.RevertedAtUtc, (DateTime?)null),
                                CancellationToken.None);
                        return true;
                    });
                    resetScope.Complete();
                }
                catch (Exception resetEx)
                {
                    logger.LogWarning(resetEx, "Failed to release revert claim on DataSyncRun {RunId}.", runId);
                }
            }

            throw;
        }
        finally
        {
            ActiveReverts.TryRemove(runId, out _);
        }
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
        Guid? defaultStoreId = null;
        if (storeContext is { IsAllStoresScope: true } && multiStoreService != null)
        {
            var filter = storeContext.GetScopeFilter();
            if (!filter.IsUnrestrictedAllStores && filter.AllowedStoreIds != null)
            {
                defaultStoreId = (await multiStoreService.GetDefaultStoreAsync(cancellationToken))?.Id;
            }
        }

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

        return presets
            .Where(p => MatchesPresetStoreScope(p.Name, storeContext, defaultStoreId))
            .Select(p => new DataSyncMappingPresetDto
            {
                Id = p.Id,
                Name = StripPresetStorePrefix(p.Name),
                EntityType = p.EntityType,
                SourceAdapterAlias = p.SourceAdapterAlias,
                ColumnMappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(p.ColumnMappingsJson) ?? [],
                Options = DeserializeOrDefault<DataSyncImportOptionsDto>(p.OptionsJson),
                DateUpdatedUtc = p.DateUpdatedUtc
            })
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<CrudResult<DataSyncMappingPresetDto>> SaveMappingPresetAsync(
        SaveDataSyncMappingPresetDto request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncMappingPresetDto>();
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            result.AddErrorMessage("Preset name is required.");
            return result;
        }

        var trimmedName = request.Name.Trim();
        if (TryParsePresetStoreOwner(trimmedName, out _))
        {
            result.AddErrorMessage("Preset name cannot start with a reserved store prefix.");
            return result;
        }

        var scopedStorageName = ApplyPresetStorePrefix(trimmedName, storeContext);
        if (scopedStorageName.Length > 200)
        {
            result.AddErrorMessage("Preset name is too long.");
            return result;
        }

        var mappingsJson = JsonSerializer.Serialize(request.ColumnMappings, JsonOptions);
        var optionsJson = request.Options != null ? JsonSerializer.Serialize(request.Options, JsonOptions) : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var saved = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var existing = await db.DataSyncMappingPresets
                .FirstOrDefaultAsync(p => p.EntityType == request.EntityType && p.Name == scopedStorageName, cancellationToken);

            if (existing != null)
            {
                existing.SourceAdapterAlias = request.SourceAdapterAlias;
                existing.ColumnMappingsJson = mappingsJson;
                existing.OptionsJson = optionsJson;
                existing.DateUpdatedUtc = DateTime.UtcNow;
            }
            else
            {
                existing = presetFactory.Create(scopedStorageName, request.EntityType, request.SourceAdapterAlias, mappingsJson, optionsJson);
                db.DataSyncMappingPresets.Add(existing);
            }

            await db.SaveChangesAsync(cancellationToken);
            return existing;
        });
        scope.Complete();

        result.ResultObject = new DataSyncMappingPresetDto
        {
            Id = saved.Id,
            Name = StripPresetStorePrefix(saved.Name),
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
        if (!EnsureConcreteStoreScopeForWrite(result))
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var preset = await db.DataSyncMappingPresets.FirstOrDefaultAsync(p => p.Id == presetId, cancellationToken);
            if (preset == null || !MatchesPresetStoreScope(preset.Name, storeContext))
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

    private static string? ResolvePresetStorePrefix(IStoreContext? ctx)
    {
        if (ctx == null || ctx.IsDefaultStore || ctx.IsAllStoresScope || ctx.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        return $"s:{ctx.CurrentStoreId:N}|";
    }

    private static bool TryParsePresetStoreOwner(string storageName, out Guid storeId)
    {
        storeId = Guid.Empty;
        return storageName.Length > 35 &&
               storageName.StartsWith("s:", StringComparison.Ordinal) &&
               storageName[34] == '|' &&
               Guid.TryParseExact(storageName.AsSpan(2, 32), "N", out storeId);
    }

    private static bool MatchesPresetStoreScope(string storageName, IStoreContext? ctx, Guid? defaultStoreId = null)
    {
        if (ctx is { IsAllStoresScope: true })
        {
            var filter = ctx.GetScopeFilter();
            if (filter.IsUnrestrictedAllStores || filter.AllowedStoreIds == null)
            {
                return true;
            }

            if (TryParsePresetStoreOwner(storageName, out var ownerStoreId))
            {
                return filter.AllowedStoreIds.Contains(ownerStoreId);
            }

            // Unprefixed presets belong to the default store
            return filter.AllowedIncludesDefault ||
                   (defaultStoreId.HasValue && filter.AllowedStoreIds.Contains(defaultStoreId.Value));
        }

        var prefix = ResolvePresetStorePrefix(ctx);
        if (prefix != null)
        {
            return storageName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        // Default/single-store scope owns unprefixed presets (and excludes any secondary-store prefixed rows)
        return !TryParsePresetStoreOwner(storageName, out _);
    }

    private static string ApplyPresetStorePrefix(string displayName, IStoreContext? ctx)
    {
        var clean = StripPresetStorePrefix(displayName);
        var prefix = ResolvePresetStorePrefix(ctx);
        return prefix != null ? $"{prefix}{clean}" : clean;
    }

    private static string StripPresetStorePrefix(string storageName)
    {
        var current = storageName;
        while (TryParsePresetStoreOwner(current, out _))
        {
            current = current[35..];
        }

        return current;
    }

    public (byte[] Bytes, string FileName) GenerateTemplateCsv(DataSyncEntityType entityType)
    {
        var (headers, sampleRow, fileName) = GetTemplateCsvSpec(entityType);
        using var ms = new MemoryStream();
        WriteSampleCsvSync(ms, headers, sampleRow);
        return (ms.ToArray(), fileName);
    }

    private static (string[] Headers, Dictionary<string, string?> SampleRow, string FileName) GetTemplateCsvSpec(
        DataSyncEntityType entityType)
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

            DataSyncEntityType.Shipping => (
                new[]
                {
                    "Shipping Option", "Warehouse / Location", "Profile", "Zone", "Country Code", "State / Province Code",
                    "Rate Type", "Rate", "Currency", "Rate Mode",
                    "Min Order Value", "Max Order Value", "Min Weight (kg)", "Max Weight (kg)",
                    "Min Quantity", "Max Quantity", "Min Delivery Days", "Max Delivery Days",
                    "Next Day", "Enabled", "Provider", "Service Code", "Description"
                },
                new Dictionary<string, string?>
                {
                    ["Shipping Option"] = "Standard Shipping",
                    ["Warehouse / Location"] = "Main Warehouse",
                    ["Profile"] = "General profile",
                    ["Zone"] = "Domestic",
                    ["Country Code"] = "GB",
                    ["State / Province Code"] = "",
                    ["Rate Type"] = "flat",
                    ["Rate"] = "4.99",
                    ["Currency"] = "GBP",
                    ["Rate Mode"] = "fixed",
                    ["Min Order Value"] = "",
                    ["Max Order Value"] = "",
                    ["Min Weight (kg)"] = "",
                    ["Max Weight (kg)"] = "",
                    ["Min Quantity"] = "",
                    ["Max Quantity"] = "",
                    ["Min Delivery Days"] = "2",
                    ["Max Delivery Days"] = "4",
                    ["Next Day"] = "false",
                    ["Enabled"] = "true",
                    ["Provider"] = "flat-rate",
                    ["Service Code"] = "",
                    ["Description"] = "2-4 business days"
                },
                "merchello-shipping-template.csv"),

            DataSyncEntityType.Reviews => (
                new[]
                {
                    "title", "body", "rating", "review_date", "source", "curated",
                    "reviewer_name", "reviewer_email", "product_id", "product_handle",
                    "reply", "reply_date", "picture_urls", "location", "metaobject_handle", "status"
                },
                new Dictionary<string, string?>
                {
                    ["title"] = "Outstanding quality and fast delivery",
                    ["body"] = "Fits perfectly and arrived the very next day. Highly recommended!",
                    ["rating"] = "5",
                    ["review_date"] = "2025-02-10 14:30:00 UTC",
                    ["source"] = "email",
                    ["curated"] = "ok",
                    ["reviewer_name"] = "Alex Morgan",
                    ["reviewer_email"] = "alex.morgan@example.com",
                    ["product_id"] = "",
                    ["product_handle"] = "sample-product",
                    ["reply"] = "Thank you for the wonderful feedback, Alex!",
                    ["reply_date"] = "2025-02-11 09:00:00 UTC",
                    ["picture_urls"] = "",
                    ["location"] = "London, UK",
                    ["metaobject_handle"] = "review-sample-001",
                    ["status"] = "Published"
                },
                "merchello-reviews-template.csv"),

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

        return (headers, sampleRow, fileName);
    }

    public async Task<(byte[] Bytes, string FileName)> GenerateTemplateCsvAsync(
        DataSyncEntityType entityType,
        CancellationToken cancellationToken = default)
    {
        var (headers, sampleRow, fileName) = GetTemplateCsvSpec(entityType);
        using var ms = new MemoryStream();
        await csvEngine.WriteCsvAsync(ms, headers, [sampleRow], sanitizeFormulas: true, cancellationToken);
        return (ms.ToArray(), fileName);
    }

    private static void WriteSampleCsvSync(Stream stream, string[] headers, Dictionary<string, string?> sampleRow)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        writer.WriteLine(string.Join(",", headers.Select(EscapeCsvCell)));
        writer.WriteLine(string.Join(",", headers.Select(h => EscapeCsvCell(sampleRow.GetValueOrDefault(h)))));
        writer.Flush();
    }

    private static string EscapeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }

    public async Task<bool> TryProcessNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        Guid? claimedRunId;
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            claimedRunId = await claimScope.ExecuteWriteWithContextAsync(async db =>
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
        var isMultiStoreActive = storeContext?.IsMultiStoreActive == true ||
            (storeTarget.HasValue && !storeTarget.Value.IsDefault && storeTarget.Value.StoreId != Guid.Empty) ||
            (multiStoreService != null && await multiStoreService.GetActiveStoreCountAsync(runCts.Token) > 1);
        using var storeScope = storeTarget.HasValue && storeContext != null
            ? storeContext.BeginScope(storeTarget.Value.StoreId, storeTarget.Value.StoreKey, storeTarget.Value.IsDefault, isMultiStoreActive)
            : null;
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
        var count = await scope.ExecuteWriteWithContextAsync(async db =>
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
            removed = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var expiredSessions = await db.DataSyncSessions
                    .Where(s => s.DateUpdatedUtc < sessionCutoff && s.Status != DataSyncSessionStatus.Committed)
                    .ToListAsync(cancellationToken);

                artifactPaths.AddRange(expiredSessions.Select(s => s.ArtifactFilePath));
                db.DataSyncSessions.RemoveRange(expiredSessions);

                // Clean up committed session CSV artifacts once past session retention (so committed import CSVs are never orphaned forever)
                var activeRunInputPaths = (await db.DataSyncRuns
                    .AsNoTracking()
                    .Where(r => (r.Status == DataSyncRunStatus.Queued || r.Status == DataSyncRunStatus.Running) &&
                                r.InputFilePath != null)
                    .Select(r => r.InputFilePath!)
                    .ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var expiredCommittedSessions = await db.DataSyncSessions
                    .Where(s => s.Status == DataSyncSessionStatus.Committed &&
                                s.DateUpdatedUtc < sessionCutoff &&
                                (s.ArtifactFilePath != null || s.DateUpdatedUtc < runCutoff))
                    .ToListAsync(cancellationToken);

                var removedCommittedSessions = 0;
                foreach (var committedSession in expiredCommittedSessions)
                {
                    if (!string.IsNullOrWhiteSpace(committedSession.ArtifactFilePath) &&
                        activeRunInputPaths.Contains(committedSession.ArtifactFilePath))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(committedSession.ArtifactFilePath))
                    {
                        artifactPaths.Add(committedSession.ArtifactFilePath);
                        committedSession.ArtifactFilePath = null;
                    }

                    if (committedSession.DateUpdatedUtc < runCutoff)
                    {
                        db.DataSyncSessions.Remove(committedSession);
                        removedCommittedSessions++;
                    }
                }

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
                return expiredSessions.Count + removedCommittedSessions + expiredRuns.Count;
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
        IReadOnlySet<DataSyncEntityType>? allowedEntityTypes = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<DataSyncSessionDto>();
        var defaultOptions = new DataSyncImportOptionsDto();

        var document = await LoadAndParseSessionDocumentAsync(filePath, defaultOptions, null, cancellationToken);
        if (document == null)
        {
            await artifactService.DeleteIfExistsAsync(filePath, CancellationToken.None);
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

        // Enforce RBAC on auto-detected entity type BEFORE running DB validation or persisting session/artifact (S09-12)
        if (allowedEntityTypes != null && !allowedEntityTypes.Contains(selectedEntity))
        {
            await artifactService.DeleteIfExistsAsync(filePath, CancellationToken.None);
            result.AddErrorMessage($"FORBIDDEN: Access denied for detected entity type '{selectedEntity}'.");
            return result;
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
        await scope.ExecuteWriteWithContextAsync(async db =>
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
        if (session.Status != DataSyncSessionStatus.Committed)
        {
            session.Status = DataSyncSessionStatus.Validated;
        }

        session.DateUpdatedUtc = DateTime.UtcNow;
    }

    private async Task<DataSyncSession?> TryPersistMutableSessionUpdateAsync(
        Guid sessionId,
        DataSyncSession updatedState,
        CancellationToken cancellationToken)
    {
        using var writeScope = efCoreScopeProvider.CreateScope();
        var persisted = await writeScope.ExecuteWriteWithContextAsync(async db =>
        {
            var tracked = await db.DataSyncSessions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);

            if (tracked == null || tracked.Status == DataSyncSessionStatus.Committed)
            {
                return null;
            }

            tracked.EntityType = updatedState.EntityType;
            tracked.SourceAdapterAlias = updatedState.SourceAdapterAlias;
            tracked.DetectedEncoding = updatedState.DetectedEncoding;
            tracked.HasBom = updatedState.HasBom;
            tracked.DetectedDelimiter = updatedState.DetectedDelimiter;
            tracked.TotalRows = updatedState.TotalRows;
            tracked.DistinctEntityCount = updatedState.DistinctEntityCount;
            tracked.HeadersJson = updatedState.HeadersJson;
            tracked.ColumnMappingsJson = updatedState.ColumnMappingsJson;
            tracked.CellOverridesJson = updatedState.CellOverridesJson;
            tracked.OptionsJson = updatedState.OptionsJson;
            tracked.FileHealthJson = updatedState.FileHealthJson;
            tracked.LastValidationJson = updatedState.LastValidationJson;
            tracked.DryRunPreviewJson = updatedState.DryRunPreviewJson;
            tracked.Status = updatedState.Status;
            tracked.DateUpdatedUtc = updatedState.DateUpdatedUtc;

            await db.SaveChangesAsync(cancellationToken);
            return tracked;
        });
        writeScope.Complete();
        return persisted;
    }

    private sealed record DataSyncCommittedRunSnapshot(
        bool IsSnapshot,
        DataSyncImportOptionsDto? Options,
        List<DataSyncColumnMappingDto>? ColumnMappings,
        List<DataSyncCellOverrideDto>? CellOverrides);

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

        var committedSnapshot = DeserializeOrDefault<DataSyncCommittedRunSnapshot>(run.OptionsJson);
        DataSyncImportOptionsDto options;
        List<DataSyncCellOverrideDto> overrides;
        List<DataSyncColumnMappingDto> mappings;
        if (committedSnapshot is { IsSnapshot: true })
        {
            options = committedSnapshot.Options ?? new DataSyncImportOptionsDto();
            overrides = committedSnapshot.CellOverrides ?? [];
            mappings = committedSnapshot.ColumnMappings ?? [];
        }
        else
        {
            options = DeserializeOrDefault<DataSyncImportOptionsDto>(session?.OptionsJson ?? run.OptionsJson) ?? new DataSyncImportOptionsDto();
            overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session?.CellOverridesJson) ?? [];
            mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session?.ColumnMappingsJson) ?? [];
        }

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

        DataSyncProcessingResult processingResult;
        try
        {
            processingResult = await processor.ImportAsync(context);
        }
        catch
        {
            // Persist any rollback records accumulated before cancellation or failure so RevertRunAsync works (S09-08)
            await PersistMissingRunRecordsAsync(run.Id, context.SharedRecords, CancellationToken.None);
            throw;
        }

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
            await saveScope.ExecuteWriteWithContextAsync(async db =>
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

                var allRecords = processingResult.Records
                    .Concat(context.SharedRecords)
                    .GroupBy(r => r.Id)
                    .Select(g => g.First())
                    .ToList();

                if (allRecords.Count > 0)
                {
                    var existingIds = (await db.DataSyncRunRecords
                        .AsNoTracking()
                        .Where(r => r.RunId == run.Id)
                        .Select(r => r.Id)
                        .ToListAsync(ct))
                        .ToHashSet();

                    var missing = allRecords.Where(r => !existingIds.Contains(r.Id)).ToList();
                    if (missing.Count > 0)
                    {
                        db.DataSyncRunRecords.AddRange(missing);
                    }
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
            await saveScope.ExecuteWriteWithContextAsync(async db =>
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
            await scope.ExecuteWriteWithContextAsync(async db =>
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
            run = await scope.ExecuteWriteWithContextAsync(async db =>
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

    /// <summary>
    /// Refreshes the revert claim (<see cref="DataSyncRun.RevertedAtUtc"/>) at most once per
    /// <see cref="RevertClaimHeartbeatInterval"/> so a long-running revert is never mistaken for an abandoned one.
    /// </summary>
    private async Task<DateTime> KeepRevertClaimAliveAsync(Guid runId, DateTime lastRefreshedUtc, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        if (nowUtc - lastRefreshedUtc < RevertClaimHeartbeatInterval)
        {
            return lastRefreshedUtc;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db => await db.DataSyncRuns
            .Where(x => x.Id == runId && x.Status != DataSyncRunStatus.Reverted)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevertedAtUtc, nowUtc), cancellationToken));
        scope.Complete();
        return nowUtc;
    }

    /// <summary>
    /// True when the imported invoice gained payments (including refunds) or shipments after the import recorded it.
    /// Payments and shipments the import created carry their historical dates, which are never later than the record.
    /// </summary>
    private static bool HasPostImportActivity(Invoice invoice, DateTime importedAtUtc) =>
        (invoice.Payments?.Any(p => p.DateCreated > importedAtUtc) ?? false) ||
        (invoice.Orders?.Any(o => o.Shipments?.Any(s => s.DateCreated > importedAtUtc) ?? false) ?? false);

    private static string DescribeRevertRecordKind(string entityKind) => entityKind switch
    {
        "Customer" => "customer",
        "ProductRoot" => "product",
        "Invoice" => "invoice",
        "ShippingOption" => "shipping option",
        "Warehouse" => "warehouse",
        "ProductReview" => "product review",
        "PriceList" => "price list",
        _ => entityKind
    };

    /// <summary>
    /// Parses an InventoryStock rollback key: <c>stock:{root}:{warehouse}:{prevStock}</c> (legacy),
    /// <c>…:{prevTrack}:{prevReorderPoint}:{prevReorderQty}</c> (legacy) or the same followed by <c>:{importedStock}</c>.
    /// </summary>
    private static StockRecordKey? ParseStockRecordKey(string? externalKey)
    {
        if (string.IsNullOrWhiteSpace(externalKey) || !externalKey.StartsWith("stock:", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = externalKey.Split(':');
        if (parts.Length is not (4 or 7 or 8) ||
            !Guid.TryParse(parts[1], out var productRootId) ||
            !Guid.TryParse(parts[2], out var warehouseId) ||
            !int.TryParse(parts[3], CultureInfo.InvariantCulture, out var previousStock))
        {
            return null;
        }

        int? importedStock = parts.Length == 8 && int.TryParse(parts[7], CultureInfo.InvariantCulture, out var imported)
            ? imported
            : null;
        return new StockRecordKey(productRootId, warehouseId, previousStock, parts.Length == 4 || parts[4] == "1", importedStock);
    }

    private sealed record StockRecordKey(
        Guid ProductRootId,
        Guid WarehouseId,
        int PreviousStock,
        bool PreviousTrackStock,
        int? ImportedStock);

    /// <summary>
    /// Counts what a revert rolled back and what it could not (with reasons), and renders the run's stage message.
    /// </summary>
    private sealed class RevertTally
    {
        private readonly List<(string Reason, int Count)> _skipped = [];
        private readonly List<string> _notes = [];

        public int Reverted { get; set; }

        public int NotReverted => _skipped.Sum(s => s.Count);

        public void Skip(string reason, int count)
        {
            if (count > 0)
            {
                _skipped.Add((reason, count));
            }
        }

        public void Note(string note) => _notes.Add(note);

        public string BuildStageMessage()
        {
            var message = new StringBuilder();
            message.Append(CultureInfo.InvariantCulture, $"Reverted {Reverted} record(s)");
            if (_skipped.Count > 0)
            {
                message.Append(CultureInfo.InvariantCulture, $"; {NotReverted} could not be reverted: ");
                message.AppendJoin("; ", _skipped.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Count} {s.Reason}")));
            }

            message.Append('.');
            foreach (var note in _notes)
            {
                message.Append(' ').Append(note);
            }

            return message.Length <= StageMessageMaxLength
                ? message.ToString()
                : string.Concat(message.ToString(0, StageMessageMaxLength - 3), "...");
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

    private async Task PersistMissingRunRecordsAsync(
        Guid runId,
        List<DataSyncRunRecord> records,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return;
        }

        try
        {
            var deduplicated = records
                .GroupBy(r => r.Id)
                .Select(g => g.First())
                .ToList();

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var existingIds = (await db.DataSyncRunRecords
                    .AsNoTracking()
                    .Where(r => r.RunId == runId)
                    .Select(r => r.Id)
                    .ToListAsync(cancellationToken))
                    .ToHashSet();

                var missing = deduplicated.Where(r => !existingIds.Contains(r.Id)).ToList();
                if (missing.Count > 0)
                {
                    db.DataSyncRunRecords.AddRange(missing);
                    await db.SaveChangesAsync(cancellationToken);
                }

                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist partial rollback records for DataSync run {RunId}.", runId);
        }
    }

    private static bool IsInvitableActivationEmail(string? email, Dictionary<string, object>? extendedData)
    {
        if (string.IsNullOrWhiteSpace(email) || !DataSyncHelpers.IsValidEmail(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        if (trimmed.EndsWith("@imported.local", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (extendedData != null &&
            extendedData.TryGetValue("DataSync:SynthesizedEmail", out var synRaw))
        {
            var unwrapped = synRaw.UnwrapJsonElement();
            if (unwrapped is true ||
                (unwrapped is string s && s.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }
}
