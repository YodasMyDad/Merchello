using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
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
using Merchello.Core.Shared.Services;
using Microsoft.AspNetCore.DataProtection;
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
    ICacheService? cacheService = null,
    IDataProtectionProvider? dataProtectionProvider = null) : IDataSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly DataSyncIssueFactory IssueFactory = new();
    private static readonly ConcurrentDictionary<Guid, byte> ActiveReverts = new();

    internal const int StageMessageMaxLength = 500;
    private static readonly TimeSpan RecordSaveInterval = TimeSpan.FromSeconds(5);

    private const string FileGoneMessage =
        "The import file is no longer available. It is deleted when it is too old, or when it held a customer whose data was erased or deleted. Upload the file again without that customer.";

    internal const string SessionChangedMessage =
        "This import was changed after you opened it, for example by a colleague or an AI assistant. Nothing was imported. Check the values again, then start the import.";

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

        var options = request.Options ?? ReadImportOptions(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var document = await LoadSessionDocumentAsync(session, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage(FileGoneMessage);
            return result;
        }

        // Without a new mapping the present one stays, because it may be made by hand. Other data or another source needs another one.
        var mappings = request.ColumnMappings
            ?? (entityChanged || adapterChanged ? null : DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson))
            ?? ResolveAdapter(session.SourceAdapterAlias)
                .SuggestMappings(session.EntityType, document.Headers, document.Rows.Take(20).ToList());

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
        var options = ReadImportOptions(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];

        var document = await LoadSessionDocumentAsync(session, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage(FileGoneMessage);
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

        var options = ReadImportOptions(session.OptionsJson) ?? new DataSyncImportOptionsDto();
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

        var document = await LoadSessionDocumentAsync(session, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage(FileGoneMessage);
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

        var options = ReadImportOptions(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];
        var validation = DeserializeOrDefault<DataSyncValidationResultDto>(session.LastValidationJson);

        var document = await LoadSessionDocumentAsync(session, options, overrides, cancellationToken);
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

    public Task<CrudResult<DataSyncRunDto>> CommitSessionAsync(
        Guid sessionId,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default) =>
        CommitSessionAsync(
            new CommitDataSyncSessionParameters
            {
                SessionId = sessionId,
                RequestedByUserId = requestedByUserId,
                RequestedByUserName = requestedByUserName
            },
            cancellationToken);

    public async Task<CrudResult<DataSyncRunDto>> CommitSessionAsync(
        CommitDataSyncSessionParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var sessionId = parameters.SessionId;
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

        if (parameters.SessionFingerprint != null && parameters.SessionFingerprint != GetSessionFingerprint(session))
        {
            result.AddErrorMessage(SessionChangedMessage);
            return result;
        }

        var readVersionUtc = session.DateUpdatedUtc;
        var options = ReadImportOptions(session.OptionsJson) ?? new DataSyncImportOptionsDto();
        var overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session.CellOverridesJson) ?? [];
        var mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session.ColumnMappingsJson) ?? [];

        var document = await LoadSessionDocumentAsync(session, options, overrides, cancellationToken);
        if (document == null)
        {
            result.AddErrorMessage(FileGoneMessage);
            return result;
        }

        var validation = await validator.ValidateAsync(session.EntityType, document, mappings, options, cancellationToken);
        if (!validation.IsValid)
        {
            result.AddErrorMessage($"Cannot start import while {validation.ErrorCount} blocking validation error(s) remain. Fix errors inline or apply an auto-fix first.");
            return result;
        }

        List<string> confirmedLosses = [];
        if (parameters.ClearBlankValues)
        {
            // Compared with the shop as it is now, not with the stored preview: another person may have renewed that one
            var preview = await RevalidateAndPersistSessionAsync(session, document, mappings, options, overrides, cancellationToken);
            if (preview.ClearFingerprint != parameters.ClearFingerprint)
            {
                await TryPersistMutableSessionUpdateAsync(session.Id, session, cancellationToken);
                result.AddErrorMessage(DescribeRefusedConfirmation(preview, parameters.ClearFingerprint));
                return result;
            }

            confirmedLosses = [.. preview.LossKeys];
        }

        var committedSnapshotJson = JsonSerializer.Serialize(
            new DataSyncCommittedRunSnapshot(
                ConfirmedLosses: confirmedLosses,
                IsSnapshot: true,
                Options: options,
                ColumnMappings: DataSyncStoredMappings.WithoutSampleValues(mappings),
                CellOverrides: overrides),
            JsonOptions);

        var run = runFactory.CreateImportRun(session, committedSnapshotJson, parameters.RequestedByUserId, parameters.RequestedByUserName);
        run.StoreId ??= storeContext?.GetStampStoreId();
        var nowUtc = DateTime.UtcNow;

        string? refusal;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            refusal = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var openSessions = db.DataSyncSessions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Where(s => s.Id == sessionId && s.Status != DataSyncSessionStatus.Committed);
                var claimable = parameters.SessionFingerprint == null
                    ? openSessions
                    : openSessions.Where(s => s.DateUpdatedUtc == readVersionUtc);
                var updatedRows = await claimable
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(s => s.Status, DataSyncSessionStatus.Committed)
                        .SetProperty(s => s.DateUpdatedUtc, nowUtc), cancellationToken);

                if (updatedRows != 1)
                {
                    return await openSessions.AnyAsync(cancellationToken)
                        ? SessionChangedMessage
                        : "Session has already been committed.";
                }

                var committedSession = await db.DataSyncSessions.FirstAsync(s => s.Id == sessionId, cancellationToken);
                if (string.IsNullOrWhiteSpace(committedSession.ArtifactFilePath))
                {
                    // A customer in it was removed a moment ago.
                    run.InputFilePath = null;
                    run.OptionsJson = null;
                }

                if (DataSyncErasureMarks.Read(committedSession.TransformsJson) is { Count: > 0 } marks)
                {
                    run.OptionsJson = DataSyncErasureMarks.Add(run.OptionsJson, marks);
                }

                DataSyncStoredDataCleaner.ClearCommittedSession(committedSession);
                db.DataSyncRuns.Add(run);
                await db.SaveChangesAsync(cancellationToken);
                return null;
            });
            writeScope.Complete();
        }

        if (refusal != null)
        {
            result.AddErrorMessage(refusal);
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
            List<DataSyncRunRecord> records = [];
            DataSyncRun? run;
            string? runningImport;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (run, revertClaimedInDb, runningImport) = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    await SyncImportClaim.LockAsync(db, cancellationToken);
                    var r = await db.DataSyncRuns
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
                    if (r == null)
                    {
                        return ((DataSyncRun?)null, false, (string?)null);
                    }

                    if (r.Direction != DataSyncDirection.Import ||
                        r.Status is not (DataSyncRunStatus.Completed or DataSyncRunStatus.CompletedWithErrors or DataSyncRunStatus.Cancelled or DataSyncRunStatus.Failed))
                    {
                        return (r, false, null);
                    }

                    // The revert would overwrite what the import saves in the meantime
                    var import = await SyncImportClaim.FindRunningImportAsync(db, cancellationToken);
                    if (import != null)
                    {
                        return (r, false, import);
                    }

                    // Atomically claim the run for revert across nodes. An unclaimed run (RevertedAtUtc == null) can be
                    // claimed, and so can a claim abandoned by a crashed revert: still un-reverted and not refreshed
                    // for longer than RevertTimeoutMinutes (a live revert keeps its claim fresh). The database's own
                    // time is used, so servers with different clocks agree.
                    var claimedRows = await db.DataSyncRuns
                        .Where(x => x.Id == runId &&
                                    x.Direction == DataSyncDirection.Import &&
                                    (x.Status == DataSyncRunStatus.Completed ||
                                     x.Status == DataSyncRunStatus.CompletedWithErrors ||
                                     x.Status == DataSyncRunStatus.Cancelled ||
                                     x.Status == DataSyncRunStatus.Failed) &&
                                    (x.RevertedAtUtc == null ||
                                     x.RevertedAtUtc < DateTime.UtcNow.AddMinutes(-SyncImportClaim.RevertTimeoutMinutes)))
                        .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.RevertedAtUtc, _ => DateTime.UtcNow)
                                .SetProperty(x => x.StageMessage, "Reverting..."),
                            cancellationToken);

                    if (claimedRows != 1)
                    {
                        return (r, false, null);
                    }

                    return (r, true, null);
                });
                scope.Complete();
            }

            if (revertClaimedInDb)
            {
                // Not together with the claim: a server that lost this run may still be saving a batch. That locks its
                // records and then the run, so the two would wait for each other.
                using var recordScope = efCoreScopeProvider.CreateScope();
                records = await recordScope.ExecuteWithContextAsync(db => db.DataSyncRunRecords
                    .Where(x => x.RunId == runId)
                    .OrderByDescending(x => x.DateCreatedUtc)
                    .ToListAsync(cancellationToken));
                recordScope.Complete();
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

            if (runningImport != null)
            {
                result.AddErrorMessage($"This run cannot be reverted now, because {runningImport} is running. Try again when it has finished.");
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
            //    A merge moves the record of the customer that goes to the one that stays, which can then have several.
            var createdCustomers = records
                .Where(r => r.EntityKind == "Customer" && r.Action == DataSyncRecordAction.Created)
                .GroupBy(r => r.EntityId)
                .ToDictionary(g => g.Key, g => g.Count());

            if (createdCustomers.Count > 0)
            {
                List<Guid> deletableCustomerIds;
                int keptCustomers;
                int mergedCustomers;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (deletableCustomerIds, keptCustomers, mergedCustomers) = await scope.ExecuteWithContextAsync(async db =>
                    {
                        List<Guid> deletable = [];
                        var kept = 0;
                        var merged = 0;
                        foreach (var chunk in createdCustomers.Keys.Chunk(100))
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
                                .Select(c => new { c.Id, c.MemberKey, c.ExtendedData })
                                .ToListAsync(cancellationToken);
                            foreach (var existingCustomer in existingCustomers)
                            {
                                if (existingCustomer.MemberKey != null || protectedIds.Contains(existingCustomer.Id))
                                {
                                    kept++;
                                }
                                else if (createdCustomers[existingCustomer.Id] <= CustomerMergeService.CountMergedCustomers(existingCustomer.ExtendedData))
                                {
                                    // At least one of the customers that are now this one was there before the import, or was added by hand
                                    merged++;
                                }
                                else
                                {
                                    deletable.Add(existingCustomer.Id);
                                }
                            }
                        }

                        return (deletable, kept, merged);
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

                    claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);

                    // A revert is an undo, not a privacy request. It must not delete a corrected upload or an earlier export.
                    var deleteResult = await customerService.DeleteAsync(
                        new DeleteCustomerParameters { CustomerId = customerId, KeepImportData = true },
                        cancellationToken);
                    if (deleteResult.Success)
                    {
                        tally.Reverted++;
                    }
                    else
                    {
                        keptCustomers++;
                    }
                }

                tally.Skip("imported customer(s) with order, payment, account or other history", keptCustomers);
                tally.Skip("customer(s) merged with a customer that the import did not create", mergedCustomers);
                tally.Skip("imported customer(s) left in place because the customer service is unavailable", unavailableCustomers);
            }

            // 3. Revert created ProductRoots (via IProductService), except those that customers have used since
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

                var usedRoots = 0;
                var keptRoots = 0;
                foreach (var chunk in createdRootIds.Where(existingRootIds.Contains).Chunk(100))
                {
                    var usedIds = await FindUsedProductRootsAsync(chunk, cancellationToken);
                    usedRoots += usedIds.Count;
                    foreach (var rootId in chunk.Where(id => !usedIds.Contains(id)))
                    {
                        claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
                        var deleteRes = await productService.DeleteProductRoot(rootId, cancellationToken);
                        if (deleteRes.Success)
                        {
                            tally.Reverted++;
                        }
                        else
                        {
                            keptRoots++;
                        }
                    }
                }

                tally.Skip(
                    "imported product(s) with orders, reviews or customers who wait for stock (set them to Draft or Archived to stop selling them)",
                    usedRoots);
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

                        // An import that only switched the tracking leaves the level to the sales since then
                        var isTrackingOnly = importedStock == beforeImage.PreviousStock;
                        if ((isTrackingOnly || live.Stock == beforeImage.PreviousStock) && live.TrackStock == beforeImage.PreviousTrackStock)
                        {
                            // Already at its pre-import level (for example restored by an earlier interrupted revert)
                            tally.Reverted += entries.Count;
                            continue;
                        }

                        if (importedStock.HasValue &&
                            ((!isTrackingOnly && live.Stock != importedStock.Value) || live.TrackStock != lastImport.Key.ImportedTrackStock))
                        {
                            changedSinceImport += entries.Count;
                            continue;
                        }

                        claimRefreshedUtc = await KeepRevertClaimAliveAsync(runId, claimRefreshedUtc, cancellationToken);
                        var restoreRes = await productService.UpdateVariant(beforeImage.ProductRootId, rowKey.ProductId, new UpdateVariantDto
                        {
                            WarehouseStock =
                            [
                                new UpdateWarehouseStockDto
                                {
                                    WarehouseId = rowKey.WarehouseId,
                                    Stock = isTrackingOnly ? null : beforeImage.PreviousStock,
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
        catch (RevertClaimLostException)
        {
            // The claim is not released: another server may have it now, and otherwise it has expired
            logger.LogWarning("The revert of DataSync run {RunId} stopped here, because its claim had expired.", runId);
            result.AddErrorMessage(
                "The revert was stopped, because this server did not respond for too long. What it reverted until then stays. Revert the run again to finish.");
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

        var checker = CreateMarkedFileChecker();
        switch (await checker.CheckRunAsync(run.Id, cancellationToken))
        {
            case DataSyncFileCheck.Deleted:
                return null;
            case DataSyncFileCheck.Unknown:
                // It may hold a customer who was removed, so nobody gets it. Staff see why on the run.
                await checker.AddNotDownloadableNoteAsync(run.Id, cancellationToken);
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
                ColumnMappings = DataSyncStoredMappings.WithoutSampleValues(
                    DeserializeOrDefault<List<DataSyncColumnMappingDto>>(p.ColumnMappingsJson)),
                Options = ReadImportOptions(p.OptionsJson),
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

        // A preset outlives the file, so it must not keep values from it.
        var mappings = DataSyncStoredMappings.WithoutSampleValues(request.ColumnMappings);
        var mappingsJson = JsonSerializer.Serialize(mappings, JsonOptions);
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
            ColumnMappings = mappings,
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
                    "Currency", "Subtotal", "Shipping", "Taxes", "Taxes included", "Total", "Discount Code", "Discount Amount",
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
                    ["Taxes included"] = "false",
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

    [CrossStoreQuery("The worker runs the imports and exports of every store, one import at a time.")]
    public async Task<bool> TryProcessNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        await RecoverStaleRunsAsync(cancellationToken: cancellationToken);

        Guid? claimedRunId;
        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            claimedRunId = await claimScope.ExecuteWriteWithContextAsync(async db =>
            {
                await SyncImportClaim.LockAsync(db, cancellationToken);

                var queuedRuns = await db.DataSyncRuns
                    .AsNoTracking()
                    .Where(r => r.Status == DataSyncRunStatus.Queued)
                    .OrderBy(r => r.DateCreatedUtc)
                    .Select(r => new { r.Id, r.Direction })
                    .ToListAsync(cancellationToken);
                if (queuedRuns.Count == 0)
                {
                    return (Guid?)null;
                }

                var importBlocker = await SyncImportClaim.FindImportBlockerAsync(db, cancellationToken);
                foreach (var queuedRun in queuedRuns.Where(r => r.Direction == DataSyncDirection.Export || importBlocker == null))
                {
                    var claimQuery = db.DataSyncRuns
                        .Where(r => r.Id == queuedRun.Id && r.Status == DataSyncRunStatus.Queued);

                    // CompletedAtUtc is the first sign of life. See DataSyncRunHeartbeat.
                    var startedAtUtc = DateTime.UtcNow;
                    var affectedRows = await claimQuery.ExecuteUpdateAsync(setters => setters
                            .SetProperty(r => r.Status, DataSyncRunStatus.Running)
                            .SetProperty(r => r.StartedAtUtc, startedAtUtc)
                            .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow)
                            .SetProperty(r => r.StageMessage, "Starting..."),
                        cancellationToken);

                    if (affectedRows == 1)
                    {
                        return queuedRun.Id;
                    }
                }

                if (importBlocker == null)
                {
                    return (Guid?)null;
                }

                // Only imports are left, and they have to wait.
                var waitingMessage = $"Waiting for {importBlocker} to finish.";
                await db.DataSyncRuns
                    .Where(r => r.Status == DataSyncRunStatus.Queued &&
                                r.Direction == DataSyncDirection.Import &&
                                (r.StageMessage == null || r.StageMessage != waitingMessage))
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.StageMessage, waitingMessage), cancellationToken);

                return (Guid?)null;
            });
            claimScope.Complete();
        }

        if (!claimedRunId.HasValue)
        {
            return false;
        }

        // From here the run must always reach an end state: while it is running, no other import can start.
        var runId = claimedRunId.Value;
        using var runCts = queueSignal.RegisterActiveRun(runId, cancellationToken);
        var heartbeat = new DataSyncRunHeartbeat(
            efCoreScopeProvider, runId, HeartbeatInterval, runCts, logger);
        try
        {
            await ExecuteClaimedRunAsync(runId, heartbeat, runCts.Token);
        }
        catch (Exception ex)
        {
            var isStopped = DatabaseCancellation.IsCausedBy(ex, runCts.Token);
            if (heartbeat.IsLost)
            {
                logger.LogWarning("DataSync run {RunId} stopped here, because another server had ended it.", runId);
            }
            else if (isStopped && cancellationToken.IsCancellationRequested)
            {
                await EndRunAsync(runId, DataSyncRunStatus.Failed, "the site was stopped or restarted");
            }
            else if (isStopped)
            {
                await EndRunAsync(runId, DataSyncRunStatus.Cancelled, CancelledMessage);
            }
            else
            {
                logger.LogError(ex, "DataSync run {RunId} failed with unhandled exception.", runId);
                await EndRunAsync(runId, DataSyncRunStatus.Failed, ex.Message, isInterrupted: false);
            }
        }
        finally
        {
            await heartbeat.DisposeAsync();
            queueSignal.UnregisterActiveRun(runId);
        }

        return true;
    }

    private async Task ExecuteClaimedRunAsync(Guid runId, DataSyncRunHeartbeat heartbeat, CancellationToken ct)
    {
        DataSyncRun? run;
        using (var loadScope = efCoreScopeProvider.CreateScope())
        {
            run = await loadScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == runId, ct));
            loadScope.Complete();
        }

        if (run == null)
        {
            return;
        }

        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, ct);
        var isMultiStoreActive = storeContext?.IsMultiStoreActive == true ||
            (storeTarget.HasValue && !storeTarget.Value.IsDefault && storeTarget.Value.StoreId != Guid.Empty) ||
            (multiStoreService != null && await multiStoreService.GetActiveStoreCountAsync(ct) > 1);
        using var storeScope = storeTarget.HasValue && storeContext != null
            ? storeContext.BeginScope(storeTarget.Value.StoreId, storeTarget.Value.StoreKey, storeTarget.Value.IsDefault, isMultiStoreActive)
            : null;

        if (run.Direction == DataSyncDirection.Export)
        {
            await ExecuteExportRunAsync(run, ct);
        }
        else
        {
            await ExecuteImportRunAsync(run, heartbeat, ct);
        }
    }

    /// <summary>
    /// Ends a run whatever happened to it, also while the site is stopping. If even this cannot be written, the missing
    /// signs of life end the run later.
    /// </summary>
    private async Task EndRunAsync(Guid runId, DataSyncRunStatus status, string message, bool isInterrupted = true)
    {
        try
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => MarkRunTerminalAsync(
                    runId, status, message, null, CancellationToken.None,
                    isInterrupted && status == DataSyncRunStatus.Failed),
                logger,
                "data sync run end",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record that DataSync run {RunId} ended. It is marked as failed later.", runId);
        }
    }

    /// <summary>
    /// A run that an older version started shows no signs of life, so it gets longer.
    /// </summary>
    private const int MinUnmonitoredRunTimeoutMinutes = 120;

    private const string CancelledMessage = "Cancelled by user.";

    /// <summary>
    /// A server that still works on a run notices a cancellation within seconds. When it shows no sign of life for this
    /// long, it is gone, and nobody has to wait for <see cref="StaleRunTimeout"/>.
    /// </summary>
    private const int CancelledRunTimeoutMinutes = 2;

    /// <summary>
    /// How often a run shows that it is alive. Tests shorten it.
    /// </summary>
    internal TimeSpan HeartbeatInterval { get; init; } = DataSyncRunHeartbeat.DefaultInterval;

    /// <summary>
    /// How often a revert refreshes its claim, between two steps. Tests shorten it.
    /// </summary>
    internal TimeSpan RevertClaimInterval { get; init; } = TimeSpan.FromMinutes(1);

    private TimeSpan StaleRunTimeout => TimeSpan.FromMinutes(Math.Max(5, _settings.StaleRunTimeoutMinutes));

    [CrossStoreQuery("A dead run of any store blocks the imports of every store. Only a count reaches the caller.")]
    public async Task<int> RecoverStaleRunsAsync(bool recoverAllRunning = false, CancellationToken cancellationToken = default)
    {
        // The database's own time is used throughout, so servers with different clocks agree.
        var timeoutMinutes = StaleRunTimeout.TotalMinutes;
        var unmonitoredTimeoutMinutes = Math.Max(MinUnmonitoredRunTimeoutMinutes, timeoutMinutes);
        IQueryable<DataSyncRun> StaleRuns(MerchelloDbContext db) => db.DataSyncRuns
            .Where(r => r.Status == DataSyncRunStatus.Running &&
                        (recoverAllRunning ||
                         (r.CancelRequested && r.CompletedAtUtc < DateTime.UtcNow.AddMinutes(-CancelledRunTimeoutMinutes)) ||
                         (r.CompletedAtUtc != null
                             ? r.CompletedAtUtc < DateTime.UtcNow.AddMinutes(-timeoutMinutes)
                             : (r.StartedAtUtc ?? r.DateCreatedUtc) < DateTime.UtcNow.AddMinutes(-unmonitoredTimeoutMinutes))));

        List<Guid> staleIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            staleIds = await readScope.ExecuteWithContextAsync(db =>
                StaleRuns(db).Select(r => r.Id).ToListAsync(cancellationToken));
            readScope.Complete();
        }

        var recovered = 0;
        foreach (var runId in staleIds)
        {
            DataSyncRun? run;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                run = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Asks again in the same statement: the run may have shown a sign of life or ended since.
                    var ended = await StaleRuns(db)
                        .Where(r => r.Id == runId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(r => r.Status, DataSyncRunStatus.Failed)
                            .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow), cancellationToken);
                    if (ended == 0)
                    {
                        return null;
                    }

                    var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == runId, cancellationToken);
                    EndInterrupted(tracked, "the server that ran it stopped");
                    await db.SaveChangesAsync(cancellationToken);
                    return tracked;
                });
                scope.Complete();
            }

            if (run == null)
            {
                continue;
            }

            recovered++;
            logger.LogWarning("DataSync run {RunId} showed no sign of life and was marked as {Status}.", runId, run.Status);
            await PublishRunEndAsync(run, run.StageMessage);
        }

        return recovered;
    }

    public async Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        var sessionCutoff = DateTime.UtcNow.AddHours(-Math.Max(2, _settings.SessionRetentionHours));
        var runCutoff = DateTime.UtcNow.AddDays(-Math.Max(7, _settings.RunRetentionDays));
        var artifactCutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _settings.ArtifactRetentionDays));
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

                // The run stays in the history after its files are gone. Clearing the path also lets every other server
                // delete its copy, see DeleteUnusedLocalFilesAsync.
                var removedPaths = artifactPaths.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var runsWithFiles = await db.DataSyncRuns
                    .Where(r => r.Status != DataSyncRunStatus.Queued &&
                                r.Status != DataSyncRunStatus.Running &&
                                r.DateCreatedUtc >= runCutoff &&
                                (r.InputFilePath != null || r.OutputFilePath != null ||
                                 r.ErrorReportFilePath != null || r.RedirectMapFilePath != null))
                    .ToListAsync(cancellationToken);
                foreach (var r in runsWithFiles)
                {
                    if ((r.CompletedAtUtc ?? r.DateCreatedUtc) < artifactCutoff)
                    {
                        artifactPaths.AddRange(ClearFilePaths(r));
                    }
                    else if (r.InputFilePath != null && removedPaths.Contains(r.InputFilePath))
                    {
                        r.InputFilePath = null;
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                return expiredSessions.Count + removedCommittedSessions + expiredRuns.Count;
            });
            scope.Complete();
        }

        foreach (var path in artifactPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            await artifactService.DeleteIfExistsAsync(path, cancellationToken);
        }

        var cleaned = await DataSyncStoredDataCleaner.CleanAsync(efCoreScopeProvider, cancellationToken);
        if (cleaned > 0)
        {
            logger.LogInformation("Removed values copied from import files from {Count} stored DataSync records.", cleaned);
        }

        return removed;
    }

    /// <summary>
    /// Removes the paths of all files from a run and returns them.
    /// </summary>
    internal static List<string> ClearFilePaths(DataSyncRun run)
    {
        List<string> paths = [.. new[] { run.InputFilePath, run.OutputFilePath, run.ErrorReportFilePath, run.RedirectMapFilePath }
            .OfType<string>()
            .Where(p => !string.IsNullOrWhiteSpace(p))];
        run.InputFilePath = null;
        run.OutputFilePath = null;
        run.ErrorReportFilePath = null;
        run.RedirectMapFilePath = null;
        return paths;
    }

    /// <summary>
    /// A file is written before its session or run is saved, so a newer file may only look unused.
    /// </summary>
    private static readonly TimeSpan UnusedFileMinAge = TimeSpan.FromHours(2);

    [CrossStoreQuery("Compares the files on this server with those that any store still uses. Only a count reaches the caller.")]
    public async Task<int> DeleteUnusedLocalFilesAsync(CancellationToken cancellationToken = default)
    {
        await DataSyncCustomerDataEraser.ResumePendingAsync(
            efCoreScopeProvider, artifactService, dataProtectionProvider, logger, cancellationToken);
        await CreateMarkedFileChecker().CheckAllAsync(cancellationToken);

        var newestToDelete = DateTime.UtcNow - UnusedFileMinAge;

        // List the files first: whatever is saved after this belongs to a newer file.
        var candidates = artifactService.GetLocalFiles().Where(f => f.LastWriteTimeUtc < newestToDelete).ToList();
        if (candidates.Count == 0)
        {
            return 0;
        }

        List<string?> usedPaths;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            usedPaths = await scope.ExecuteWithContextAsync(async db =>
            {
                List<string?> paths = await db.DataSyncSessions
                    .Where(s => s.ArtifactFilePath != null)
                    .Select(s => s.ArtifactFilePath)
                    .ToListAsync(cancellationToken);
                var runPaths = await db.DataSyncRuns
                    .Where(r => r.InputFilePath != null || r.OutputFilePath != null ||
                                r.ErrorReportFilePath != null || r.RedirectMapFilePath != null)
                    .Select(r => new { r.InputFilePath, r.OutputFilePath, r.ErrorReportFilePath, r.RedirectMapFilePath })
                    .ToListAsync(cancellationToken);
                paths.AddRange(runPaths.SelectMany(r =>
                    new[] { r.InputFilePath, r.OutputFilePath, r.ErrorReportFilePath, r.RedirectMapFilePath }));
                return paths;
            });
            scope.Complete();
        }

        // Compare by name. It is unique, and the folder can differ between servers.
        var usedNames = usedPaths.OfType<string>().Select(GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        foreach (var file in candidates.Where(f => !usedNames.Contains(GetFileName(f.FilePath))))
        {
            if (await artifactService.TryDeleteAsync(file.FilePath, cancellationToken))
            {
                deleted++;
            }
        }

        return deleted;
    }

    // A path can come from a server with the other separator.
    private static string GetFileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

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

    /// <summary>
    /// Nobody can confirm what they did not see, so the list has to be the same as on their screen.
    /// </summary>
    private static string DescribeRefusedConfirmation(DataSyncDryRunPreviewDto preview, string? fingerprint)
    {
        var losses = new DataSyncLossSummary(preview.ValuesToClear, preview.RecordsToRemove);
        var now = losses.IsEmpty
            ? "The import does not clear or remove anything now."
            : $"The import would now clear or remove {losses.Describe()}.";
        return string.IsNullOrWhiteSpace(fingerprint)
            ? $"Nothing was imported: \"clearBlankValues\" needs the \"clearFingerprint\" of the preview that a person confirmed. {now}"
            : $"Nothing was imported: what this import clears or removes is not the same any more as in the preview you confirmed. {now} The preview is up to date now, so check it and confirm again.";
    }

    private async Task<DataSyncDryRunPreviewDto> RevalidateAndPersistSessionAsync(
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
        return preview;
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

            if (string.IsNullOrWhiteSpace(tracked.ArtifactFilePath))
            {
                // A customer in it was removed a moment ago. Do not write the values back.
                return tracked;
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
        List<string>? ConfirmedLosses,
        bool IsSnapshot,
        DataSyncImportOptionsDto? Options,
        List<DataSyncColumnMappingDto>? ColumnMappings,
        List<DataSyncCellOverrideDto>? CellOverrides);

    private async Task ExecuteImportRunAsync(DataSyncRun run, DataSyncRunHeartbeat heartbeat, CancellationToken ct)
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
            options = ReadImportOptions(session?.OptionsJson ?? run.OptionsJson) ?? new DataSyncImportOptionsDto();
            overrides = DeserializeOrDefault<List<DataSyncCellOverrideDto>>(session?.CellOverridesJson) ?? [];
            mappings = DeserializeOrDefault<List<DataSyncColumnMappingDto>>(session?.ColumnMappingsJson) ?? [];
        }

        // A customer whose removal started a moment ago counts too. An import that goes on without proof says so at the end.
        var document = await CreateMarkedFileChecker().CheckRunAsync(run.Id, ct) != DataSyncFileCheck.Deleted
            ? await LoadAndParseSessionDocumentAsync(run.InputFilePath ?? session?.ArtifactFilePath, options, overrides, ct)
            : null;
        if (document == null)
        {
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Failed, FileGoneMessage, null, ct);
            return;
        }

        if (mappings.Count == 0)
        {
            var adapter = ResolveAdapter(run.SourceAdapterAlias);
            mappings = adapter.SuggestMappings(run.EntityType, document.Headers, document.Rows.Take(20).ToList());
        }

        var lastDbUpdate = DateTime.MinValue;
        var savedRecordCount = 0;
        var lastRecordSave = DateTime.UtcNow;
        var guard = new DataSyncRunningImportGuard(dataProtectionProvider, document);
        DataSyncProcessingContext? context = null;
        context = new DataSyncProcessingContext
        {
            Run = run,
            Document = document,
            TargetToSourceMap = DataSyncMappedRow.BuildTargetMap(mappings),
            Plan = new DataSyncImportPlan
            {
                UpdateMode = options.UpdateMode,
                ConfirmedKeys = (committedSnapshot?.ConfirmedLosses ?? []).ToHashSet(StringComparer.Ordinal)
            },
            Options = options,
            CancellationToken = ct,
            ReportProgressAsync = async (progress, token) =>
            {
                // Every processor reports after each batch, so this is before the next one.
                await heartbeat.EnsureStillRunningAsync(token);
                await progressNotifier.PublishProgressAsync(progress, token);

                // Throttle DB progress writes to at most every 750ms or completion
                var now = DateTime.UtcNow;
                if ((now - lastDbUpdate).TotalMilliseconds >= 750 || progress.ProcessedItems >= progress.TotalItems)
                {
                    lastDbUpdate = now;
                    await PersistProgressSnapshotAsync(progress, token);

                    // If this server dies, a revert knows only the records saved here.
                    if (now - lastRecordSave >= RecordSaveInterval && context!.SharedRecords.Count > savedRecordCount)
                    {
                        var newRecords = context.SharedRecords.Skip(savedRecordCount).ToList();
                        await PersistMissingRunRecordsAsync(run.Id, newRecords, guard, token);
                        savedRecordCount += newRecords.Count;
                        lastRecordSave = now;
                    }
                }
            }
        };

        DataSyncProcessingResult processingResult;
        try
        {
            await heartbeat.EnsureStillRunningAsync(ct);
            processingResult = await processor.ImportAsync(context);
        }
        catch
        {
            // Persist any rollback records accumulated before cancellation or failure so RevertRunAsync works (S09-08)
            await PersistMissingRunRecordsAsync(run.Id, context.SharedRecords, guard, CancellationToken.None);
            await PersistLossesOfStoppedImportAsync(run.Id, context.Plan.CarriedOut);
            throw;
        }

        processingResult.Issues.AddRange(context.Plan.Contradictions.Select(message =>
            IssueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import, "rows_disagree", message)));

        var (cleared, left) = (context.Plan.CarriedOut, context.Plan.Left);
        if (!cleared.IsEmpty)
        {
            processingResult.Issues.Add(IssueFactory.Create(run.Id, DataSyncIssueSeverity.Info, DataSyncStage.Import, "values_cleared",
                $"As confirmed, this import cleared or removed {cleared.Describe()}. Revert cannot restore them."));
        }

        if (!left.IsEmpty)
        {
            processingResult.Issues.Add(IssueFactory.Create(run.Id, DataSyncIssueSeverity.Info, DataSyncStage.Import, "blank_values_left",
                $"The file would clear or remove {left.Describe()}. They were left as they are because this was not confirmed."));
        }

        (DataSyncRunStatus Status, DataSyncRunSummaryDto Summary)? saved;
        try
        {
            saved = await SaveImportResultAsync(run, context, processingResult, guard);
        }
        catch
        {
            await PersistMissingRunRecordsAsync(run.Id, [.. processingResult.Records, .. context.SharedRecords], guard, CancellationToken.None);
            await PersistLossesOfStoppedImportAsync(run.Id, cleared);
            throw;
        }

        if (saved == null)
        {
            await PersistLossesOfStoppedImportAsync(run.Id, cleared);
            return;
        }

        var (finalStatus, summary) = saved.Value;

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

    private async Task<(string? RunOptions, List<string> PendingMarks)> GetErasureMarksAsync(Guid runId, DataSyncRunningImportGuard guard)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var marks = await scope.ExecuteWithContextAsync(async db =>
        {
            var pendingMarks = await guard.ReadPendingMarksAsync(db, CancellationToken.None);
            var runOptions = await db.DataSyncRuns.Where(r => r.Id == runId).Select(r => r.OptionsJson).FirstOrDefaultAsync();
            return (runOptions, pendingMarks);
        });
        scope.Complete();
        return marks;
    }

    /// <summary>
    /// Records what a finished import did. Everything is imported by now, so a cancellation no longer applies.
    /// </summary>
    /// <returns>Null when the run was already marked as ended.</returns>
    private async Task<(DataSyncRunStatus Status, DataSyncRunSummaryDto Summary)?> SaveImportResultAsync(
        DataSyncRun run,
        DataSyncProcessingContext context,
        DataSyncProcessingResult processingResult,
        DataSyncRunningImportGuard guard)
    {
        List<DataSyncRunRecord> records = [.. processingResult.Records, .. context.SharedRecords];
        var (cleared, left) = (context.Plan.CarriedOut, context.Plan.Left);
        string? errorReportPath = null;
        string? redirectMapPath = null;
        try
        {
            // A customer in the file may have been removed while the import ran. Asked again when the result is saved.
            var (runOptions, pendingMarksBefore) = await GetErasureMarksAsync(run.Id, guard);
            var removedCustomer = guard.FindRemovedCustomer(runOptions, pendingMarksBefore, records, processingResult.Issues);
            if (removedCustomer == PersonalDataMatch.Certain)
            {
                processingResult.Issues.ForEach(DataSyncRunningImportGuard.RemoveValues);
            }

            // Generate optional downloadable error CSV & 301 redirect CSV artifacts
            if (processingResult.Issues.Count > 0)
            {
                var (_, path, stream) = await artifactService.CreateArtifactAsync("errors", $"errors-{run.Id:N}.csv", CancellationToken.None);
                errorReportPath = path;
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
                    await csvEngine.WriteCsvAsync(stream, errHeaders, errRows, sanitizeFormulas: true, CancellationToken.None);
                }
            }

            if (processingResult.RedirectRows.Count > 0)
            {
                var (_, path, stream) = await artifactService.CreateArtifactAsync("redirects", $"redirects-{run.Id:N}.csv", CancellationToken.None);
                redirectMapPath = path;
                await using (stream)
                {
                    string[] redirHeaders = ["SourcePath", "TargetPath", "StatusCode", "Handle"];
                    await csvEngine.WriteCsvAsync(
                        stream,
                        redirHeaders,
                        processingResult.RedirectRows.Select(r => (IReadOnlyDictionary<string, string?>)r),
                        sanitizeFormulas: true,
                        CancellationToken.None);
                }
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
                VerificationMessage = $"Processed {processingResult.ItemsProcessed} {run.EntityType.ToString().ToLowerInvariant()}: {processingResult.ItemsCreated} created, {processingResult.ItemsUpdated} updated, {processingResult.ItemsSkipped} skipped." +
                                      (cleared.IsEmpty ? string.Empty : $" Cleared or removed as confirmed: {cleared.Describe()}.") +
                                      (left.IsEmpty ? string.Empty : $" Left as they are, because clearing or removing them was not confirmed: {left.Describe()}.")
            };

            var isErrorReportKept = true;
            bool isSaved;
            using (var saveScope = efCoreScopeProvider.CreateScope())
            {
                isSaved = await saveScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var pendingMarks = await guard.ReadPendingMarksAsync(db, CancellationToken.None);

                    // Another server may have ended the run, and staff may have reverted it since. Its records are still kept.
                    var isRunning = await db.DataSyncRuns
                        .Where(r => r.Id == run.Id && r.Status == DataSyncRunStatus.Running)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, finalStatus), CancellationToken.None) == 1;
                    if (!isRunning)
                    {
                        await AddMissingRunRecordsAsync(db, run.Id, records, guard, pendingMarks, CancellationToken.None);
                        await db.SaveChangesAsync();
                        return false;
                    }

                    var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == run.Id, CancellationToken.None);
                    var removedCustomerNow = removedCustomer == PersonalDataMatch.Certain
                        ? removedCustomer
                        : guard.FindRemovedCustomer(tracked.OptionsJson, pendingMarks, records, processingResult.Issues);
                    if (removedCustomerNow == PersonalDataMatch.Certain && removedCustomer != PersonalDataMatch.Certain)
                    {
                        // Just now. The error report already has the values, so it goes.
                        processingResult.Issues.ForEach(DataSyncRunningImportGuard.RemoveValues);
                        isErrorReportKept = false;
                    }

                    if (removedCustomerNow != PersonalDataMatch.None)
                    {
                        summary.VerificationMessage = DataSyncMarkedFileChecker.AddNote(
                            summary.VerificationMessage,
                            removedCustomerNow == PersonalDataMatch.Certain
                                ? DataSyncRunningImportGuard.Warning
                                : DataSyncMarkedFileChecker.PossibleMessage);
                    }

                    tracked.OptionsJson = DataSyncStoredMappings.StripRunOptions(tracked.OptionsJson);
                    tracked.CurrentStage = DataSyncStage.Verification;
                    // The columns of a wide file can make it longer than the history stores. The issue and the summary have all of it.
                    tracked.StageMessage = DataSyncHelpers.Truncate(summary.VerificationMessage, StageMessageMaxLength);
                    tracked.TotalItems = Math.Max(tracked.TotalItems, processingResult.ItemsProcessed);
                    tracked.ItemsProcessed = processingResult.ItemsProcessed;
                    tracked.ItemsCreated = processingResult.ItemsCreated;
                    tracked.ItemsUpdated = processingResult.ItemsUpdated;
                    tracked.ItemsSkipped = processingResult.ItemsSkipped;
                    tracked.ItemsFailed = processingResult.ErrorCount;
                    tracked.WarningCount = processingResult.WarningCount;
                    tracked.ErrorCount = processingResult.ErrorCount;
                    tracked.ErrorReportFilePath = isErrorReportKept ? errorReportPath : null;
                    tracked.RedirectMapFilePath = redirectMapPath;
                    tracked.SummaryJson = JsonSerializer.Serialize(summary, JsonOptions);
                    tracked.CompletedAtUtc = DateTime.UtcNow;

                    if (processingResult.Issues.Count > 0)
                    {
                        db.DataSyncIssues.AddRange(processingResult.Issues.Take(5000));
                    }

                    await AddMissingRunRecordsAsync(db, run.Id, records, guard, pendingMarks, CancellationToken.None);
                    await db.SaveChangesAsync();
                    return true;
                });
                saveScope.Complete();
            }

            if (isSaved)
            {
                if (!isErrorReportKept)
                {
                    await artifactService.DeleteIfExistsAsync(errorReportPath, CancellationToken.None);
                }

                return (finalStatus, summary);
            }
        }
        catch
        {
            await DeleteReportsAsync();
            throw;
        }

        logger.LogWarning("DataSync run {RunId} finished after it was marked as ended. Its status was not changed.", run.Id);
        await DeleteReportsAsync();
        return null;

        async Task DeleteReportsAsync()
        {
            await artifactService.DeleteIfExistsAsync(errorReportPath, CancellationToken.None);
            await artifactService.DeleteIfExistsAsync(redirectMapPath, CancellationToken.None);
        }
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

        bool isSaved;
        try
        {
            using (var saveScope = efCoreScopeProvider.CreateScope())
            {
                isSaved = await saveScope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Not when another server ended the run, nor when a customer was erased while the file was written.
                    var isRunning = await db.DataSyncRuns
                        .Where(r => r.Id == run.Id && r.Status == DataSyncRunStatus.Running && !r.CancelRequested)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataSyncRunStatus.Completed), ct) == 1;
                    if (!isRunning)
                    {
                        return false;
                    }

                    var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == run.Id, ct);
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
        }
        catch
        {
            // Nothing points at the file yet, so it would stay until the next clean-up of unused files.
            await artifactService.DeleteIfExistsAsync(filePath, CancellationToken.None);
            throw;
        }

        if (!isSaved)
        {
            await artifactService.DeleteIfExistsAsync(filePath, CancellationToken.None);
            await MarkRunTerminalAsync(run.Id, DataSyncRunStatus.Cancelled, CancelledMessage, null, CancellationToken.None);
            return;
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
        catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
        {
            logger.LogDebug(ex, "Non-fatal progress snapshot update error for run {RunId}", progress.RunId);
        }
    }

    private async Task MarkRunTerminalAsync(
        Guid runId,
        DataSyncRunStatus status,
        string? message,
        string? summaryJson,
        CancellationToken ct,
        bool isInterrupted = false)
    {
        DataSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Only while it is running: another server may have ended it, and staff may have reverted it since.
                var ended = await db.DataSyncRuns
                    .Where(r => r.Id == runId && r.Status == DataSyncRunStatus.Running)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, status)
                        .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow), ct);
                if (ended == 0)
                {
                    return null;
                }

                var tracked = await db.DataSyncRuns.FirstAsync(r => r.Id == runId, ct);
                if (isInterrupted)
                {
                    message = EndInterrupted(tracked, message);
                }
                else
                {
                    if (tracked.StageMessage == ExportStoppedByErasureMessage)
                    {
                        message = ExportStoppedByErasureMessage;
                    }
                    else if (status == DataSyncRunStatus.Cancelled)
                    {
                        message = DescribeCancellation(tracked);
                    }

                    SetRunEnd(tracked, message);
                }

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
            await PublishRunEndAsync(run, message);
        }
    }

    /// <summary>
    /// Shown on an export that was stopped because it may hold a customer whose data was removed while it ran.
    /// </summary>
    internal const string ExportStoppedByErasureMessage =
        "Stopped because a customer's data was erased or deleted during this export. Start the export again.";

    private static void SetRunEnd(DataSyncRun run, string? message)
    {
        run.ErrorMessage = run.Status == DataSyncRunStatus.Failed ? message : run.ErrorMessage;
        run.StageMessage = DataSyncHelpers.Truncate(message, StageMessageMaxLength);
        run.OptionsJson = DataSyncStoredMappings.StripRunOptions(run.OptionsJson);
    }

    /// <summary>
    /// Ends a run whose server stopped. When somebody had already cancelled it, it ends as cancelled.
    /// </summary>
    private static string EndInterrupted(DataSyncRun run, string? reason)
    {
        run.Status = run.CancelRequested ? DataSyncRunStatus.Cancelled : DataSyncRunStatus.Failed;
        var message = run.CancelRequested ? DescribeCancellation(run) : DescribeInterruption(run, reason);
        SetRunEnd(run, message);
        return message;
    }

    private static string DescribeCancellation(DataSyncRun run) =>
        run.StageMessage == ExportStoppedByErasureMessage ? ExportStoppedByErasureMessage
            : run.Direction == DataSyncDirection.Export ? CancelledMessage
            : $"{CancelledMessage} What was imported until then is saved. Import the file again to add the rest, or revert this run to remove what it created.";

    /// <summary>
    /// Tells staff why the run stopped, what is already in the store and what to do next.
    /// </summary>
    private static string DescribeInterruption(DataSyncRun run, string? reason)
    {
        if (run.Direction == DataSyncDirection.Export)
        {
            return $"The export was interrupted because {reason}. No file was created. Start the export again.";
        }

        return run.ItemsProcessed == 0
            ? $"The import was interrupted because {reason}. It had not reported any progress yet, but the first items may already " +
              "be saved. Import the file again."
            : $"The import was interrupted because {reason}. At least {run.ItemsProcessed} of {run.TotalItems} were processed " +
              $"({run.ItemsCreated} created, {run.ItemsUpdated} updated, {run.ItemsSkipped} skipped), and those changes are saved. " +
              "Import the file again to add the rest, or revert this run to remove what it created.";
    }

    private async Task PublishRunEndAsync(DataSyncRun run, string? message)
    {
        try
        {
            await progressNotifier.PublishProgressAsync(new DataSyncProgressUpdate
            {
                RunId = run.Id,
                EntityType = run.EntityType,
                Direction = run.Direction,
                Status = run.Status,
                StatusLabel = DataSyncHelpers.GetRunStatusLabel(run.Status),
                StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(run.Status),
                Stage = message ?? run.Status.ToString(),
                ProcessedItems = run.ItemsProcessed,
                TotalItems = run.TotalItems,
                CreatedCount = run.ItemsCreated,
                UpdatedCount = run.ItemsUpdated,
                SkippedCount = run.ItemsSkipped,
                WarningCount = run.WarningCount,
                ErrorCount = run.ErrorCount,
                Message = message
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send the end of DataSync run {RunId} to the backoffice.", run.Id);
        }
    }

    private DataSyncMarkedFileChecker CreateMarkedFileChecker() =>
        new(efCoreScopeProvider, artifactService, dataProtectionProvider, logger);

    /// <summary>
    /// Null when the file is gone, also when it turns out to hold a customer who was removed.
    /// </summary>
    private async Task<DataSyncTableDocument?> LoadSessionDocumentAsync(
        DataSyncSession session,
        DataSyncImportOptionsDto options,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides,
        CancellationToken ct) =>
        await CreateMarkedFileChecker().CheckSessionAsync(session, ct) != DataSyncFileCheck.Deleted
            ? await LoadAndParseSessionDocumentAsync(session.ArtifactFilePath, options, overrides, ct)
            : null;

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

    /// <summary>
    /// What the import will do with the file, but not what the preview says about it: that also changes with the shop.
    /// </summary>
    private static string GetSessionFingerprint(DataSyncSession s) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes<string?[]>(
        [
            s.EntityType.ToString(), s.SourceAdapterAlias, s.ColumnMappingsJson, s.OptionsJson, s.CellOverridesJson
        ])));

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
            Options = ReadImportOptions(s.OptionsJson) ?? new DataSyncImportOptionsDto(),
            FileHealth = DeserializeOrDefault<DataSyncFileHealthDto>(s.FileHealthJson) ?? new DataSyncFileHealthDto(),
            Validation = DeserializeOrDefault<DataSyncValidationResultDto>(s.LastValidationJson),
            DryRunPreview = DeserializeOrDefault<DataSyncDryRunPreviewDto>(s.DryRunPreviewJson),
            Fingerprint = GetSessionFingerprint(s),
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
            CompletedAtUtc = DataSyncStoredDataCleaner.HasEnded(r.Status) ? r.CompletedAtUtc : null,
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

    /// <summary>
    /// The choices saved with a session, a run or a mapping preset. Up to 2.16.0, 3.16.0 and 4.16.0 "NET" stored the prices of
    /// products as they are, also in a store whose prices include tax. That is <see cref="DataSyncTaxPriceMode.AutoDetect"/>
    /// now, so an old choice must not start to add tax. Choices saved since also have an answer for orders.
    /// </summary>
    private static DataSyncImportOptionsDto? ReadImportOptions(string? json)
    {
        var options = DeserializeOrDefault<DataSyncImportOptionsDto>(json);
        if (options is { TaxPriceMode: DataSyncTaxPriceMode.NetExcludingTax } &&
            !json!.Contains($"\"{nameof(DataSyncImportOptionsDto.OrderTaxMode)}\"", StringComparison.OrdinalIgnoreCase))
        {
            options.TaxPriceMode = DataSyncTaxPriceMode.AutoDetect;
        }

        return options;
    }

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
    /// <see cref="RevertClaimInterval"/> so a long-running revert is never mistaken for an abandoned one. Throws when the
    /// claim has expired, because the server was paused: an import may have started since.
    /// </summary>
    private async Task<DateTime> KeepRevertClaimAliveAsync(Guid runId, DateTime lastRefreshedUtc, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        if (nowUtc - lastRefreshedUtc < RevertClaimInterval)
        {
            return lastRefreshedUtc;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var refreshed = await scope.ExecuteWriteWithContextAsync(async db => await db.DataSyncRuns
            .Where(x => x.Id == runId && x.Status != DataSyncRunStatus.Reverted &&
                        x.RevertedAtUtc >= DateTime.UtcNow.AddMinutes(-SyncImportClaim.RevertTimeoutMinutes))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevertedAtUtc, _ => DateTime.UtcNow), cancellationToken));
        scope.Complete();
        return refreshed == 1 ? nowUtc : throw new RevertClaimLostException();
    }

    private sealed class RevertClaimLostException : Exception;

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
    /// <c>…:{prevTrack}:{prevReorderPoint}:{prevReorderQty}</c> (legacy), the same followed by <c>:{importedStock}</c>
    /// (legacy, always tracked after the import) or by <c>:{importedStock}:{importedTrack}</c>.
    /// </summary>
    private static StockRecordKey? ParseStockRecordKey(string? externalKey)
    {
        if (string.IsNullOrWhiteSpace(externalKey) || !externalKey.StartsWith("stock:", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = externalKey.Split(':');
        if (parts.Length is not (4 or 7 or 8 or 9) ||
            !Guid.TryParse(parts[1], out var productRootId) ||
            !Guid.TryParse(parts[2], out var warehouseId) ||
            !int.TryParse(parts[3], CultureInfo.InvariantCulture, out var previousStock))
        {
            return null;
        }

        int? importedStock = parts.Length >= 8 && int.TryParse(parts[7], CultureInfo.InvariantCulture, out var imported)
            ? imported
            : null;
        return new StockRecordKey(
            productRootId, warehouseId, previousStock, parts.Length == 4 || parts[4] == "1", importedStock, parts.Length < 9 || parts[8] == "1");
    }

    private sealed record StockRecordKey(
        Guid ProductRootId,
        Guid WarehouseId,
        int PreviousStock,
        bool PreviousTrackStock,
        int? ImportedStock,
        bool ImportedTrackStock);

    /// <summary>
    /// Counts what a revert rolled back and what it could not (with reasons), and renders the run's stage message.
    /// </summary>
    /// <summary>
    /// The products that a customer ordered, reviewed or waits for, or that are on a draft order. With the product, its
    /// reviews and requests would go too, and the orders would lose their product.
    /// </summary>
    [CrossStoreQuery("Products are shared by all stores, so one is in use when any store uses it.")]
    private async Task<HashSet<Guid>> FindUsedProductRootsAsync(Guid[] rootIds, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var used = await scope.ExecuteWithContextAsync(async db => await db.RootProducts
            .AsNoTracking()
            .Where(r => rootIds.Contains(r.Id) &&
                        (r.Products.Any(p => db.LineItems.Any(l => l.ProductId == p.Id) ||
                                             db.DraftOrderLineItems.Any(l => l.ProductId == p.Id)) ||
                         db.ProductReviews.Any(v => v.ProductRootId == r.Id) ||
                         db.BackInStockSubscriptions.Any(s => s.ProductRootId == r.Id &&
                                                              s.Status == BackInStockSubscriptionStatus.Active)))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken));
        scope.Complete();
        return [.. used];
    }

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

    /// <summary>
    /// An import that stops halfway has no result, but the history still has to say what is gone.
    /// </summary>
    private async Task PersistLossesOfStoppedImportAsync(Guid runId, DataSyncLossSummary losses)
    {
        if (losses.IsEmpty)
        {
            return;
        }

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.DataSyncIssues.Add(IssueFactory.Create(runId, DataSyncIssueSeverity.Warning, DataSyncStage.Import, "values_cleared",
                    $"The import stopped before it was finished. Until then it cleared or removed at most {losses.Describe()}, as confirmed. Revert cannot restore them."));
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record what the stopped DataSync run {RunId} cleared.", runId);
        }
    }

    private async Task PersistMissingRunRecordsAsync(
        Guid runId,
        List<DataSyncRunRecord> records,
        DataSyncRunningImportGuard guard,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var pendingMarks = await guard.ReadPendingMarksAsync(db, cancellationToken);
                await AddMissingRunRecordsAsync(db, runId, records, guard, pendingMarks, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist partial rollback records for DataSync run {RunId}.", runId);
        }
    }

    private static async Task AddMissingRunRecordsAsync(
        MerchelloDbContext db,
        Guid runId,
        List<DataSyncRunRecord> records,
        DataSyncRunningImportGuard guard,
        IReadOnlyCollection<string> pendingMarks,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return;
        }

        // Changes nothing, but waits for an erasure that is marking this run, and makes the next one wait for these records.
        var run = db.DataSyncRuns.Where(r => r.Id == runId);
        await run.ExecuteUpdateAsync(s => s.SetProperty(r => r.CancelRequested, r => r.CancelRequested), cancellationToken);
        if (guard.FindRemovedCustomer(await run.Select(r => r.OptionsJson).FirstOrDefaultAsync(cancellationToken), pendingMarks, records, []) == PersonalDataMatch.Certain)
        {
            // Processors save records with their batch too. All those batches are done, so none waits for the run.
            await DataSyncRunningImportGuard.RemoveStoredKeysAsync(db, runId, cancellationToken);
            records.ForEach(DataSyncRunningImportGuard.RemoveValues);
        }

        var savedIds = (await db.DataSyncRunRecords
            .AsNoTracking()
            .Where(r => r.RunId == runId)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken))
            .ToHashSet();
        db.DataSyncRunRecords.AddRange(records.DistinctBy(r => r.Id).Where(r => !savedIds.Contains(r.Id)));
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
