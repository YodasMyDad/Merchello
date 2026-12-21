using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Ganss.Xss;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Extensions;

namespace Merchello.Core.ProductSync.Services;

public class ProductSyncService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IShopifyCsvMapper csvMapper,
    IShopifyCsvImportValidator importValidator,
    IProductSyncArtifactService artifactService,
    ProductSyncRunFactory runFactory,
    ProductSyncIssueFactory issueFactory,
    IProductService productService,
    IProductTypeService productTypeService,
    ITaxService taxService,
    IMediaService mediaService,
    MediaFileManager mediaFileManager,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IShortStringHelper shortStringHelper,
    IContentTypeBaseServiceProvider contentTypeBaseServiceProvider,
    IHttpClientFactory httpClientFactory,
    IOptions<MerchelloSettings> merchelloOptions,
    IOptions<ProductSyncSettings> options,
    ILogger<ProductSyncService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IProductSyncService
{
    private const string NoTaxGroupName = "No Tax";
    private const string ShopifyVendorKey = "Shopify:Vendor";
    private const string ShopifyTagsKey = "Shopify:Tags";
    private const string ShopifyTypeKey = "Shopify:Type";
    private const string ShopifyProductCategoryKey = "Shopify:ProductCategory";
    private const string ShopifyHandleKey = "Shopify:Handle";
    private const string ShopifyCollectionKey = "Shopify:Collection";
    private const string ImageMediaTypeAlias = "Image";
    private const string ImagePropertyAlias = "umbracoFile";
    private const string FolderMediaTypeAlias = "Folder";
    private const int MaxInClauseBatchSize = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly ProductSyncSettings _settings = options.Value;
    private readonly string? _storeWebsiteUrl = merchelloOptions.Value.Store?.WebsiteUrl;

    public async Task<ProductImportValidationDto> ValidateImportAsync(
        Stream csvStream,
        string fileName,
        ValidateProductImportDto request,
        CancellationToken cancellationToken = default)
    {
        request ??= new ValidateProductImportDto();
        var maxIssues = Math.Clamp(
            request.MaxIssues ?? _settings.MaxValidationIssuesReturned,
            1,
            Math.Max(1, _settings.MaxValidationIssuesReturned));

        EnsureCsvSize(csvStream, fileName);

        if (csvStream.CanSeek)
        {
            csvStream.Seek(0, SeekOrigin.Begin);
        }

        Stream readStream = csvStream.CanSeek
            ? csvStream
            : new BoundedCsvReadStream(csvStream, _settings.MaxCsvBytes, fileName);

        ProductSyncCsvDocument document;
        try
        {
            document = await csvMapper.ParseAsync(readStream, request.Profile, cancellationToken);
        }
        finally
        {
            if (!ReferenceEquals(readStream, csvStream))
            {
                await readStream.DisposeAsync();
            }
        }

        var validation = await importValidator.ValidateAsync(document, request.Profile, maxIssues, cancellationToken);

        var issueDtos = validation.Issues.Select(MapIssue).ToList();
        return new ProductImportValidationDto
        {
            IsValid = validation.TotalErrorCount == 0,
            RowCount = validation.RowCount,
            DistinctHandleCount = validation.DistinctHandleCount,
            WarningCount = validation.TotalWarningCount,
            ErrorCount = validation.TotalErrorCount,
            Issues = issueDtos
        };
    }

    public async Task<CrudResult<ProductSyncRunDto>> StartImportAsync(
        Stream csvStream,
        string fileName,
        StartProductImportDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductSyncRunDto>();
        request ??= new StartProductImportDto();

        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Please select a specific store before importing products.");
            return result;
        }

        EnsureCsvSize(csvStream, fileName);

        await RecoverStaleRunsAsync(recoverAllRunning: false, cancellationToken);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var hasActiveImport = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductSyncRuns
                    .AnyAsync(
                        x => x.Direction == ProductSyncDirection.Import &&
                             (x.Status == ProductSyncRunStatus.Queued || x.Status == ProductSyncRunStatus.Running),
                        cancellationToken));
            scope.Complete();

            if (hasActiveImport)
            {
                result.AddErrorMessage("An import is already queued or running.");
                return result;
            }
        }

        MemoryStream? bufferedStream = null;
        var workingStream = csvStream;
        if (!csvStream.CanSeek)
        {
            bufferedStream = await BufferStreamWithLimitAsync(csvStream, _settings.MaxCsvBytes, fileName, cancellationToken);
            workingStream = bufferedStream;
        }

        try
        {
            workingStream.Seek(0, SeekOrigin.Begin);

            var validation = await ValidateImportAsync(
                workingStream,
                fileName,
                new ValidateProductImportDto
                {
                    Profile = request.Profile,
                    MaxIssues = request.MaxIssues
                },
                cancellationToken);

            if (!validation.IsValid)
            {
                result.AddErrorMessage("Validation failed. Fix CSV errors before starting import.");
                return result;
            }

            workingStream.Seek(0, SeekOrigin.Begin);

            var (inputFileName, inputFilePath) = await artifactService.SaveImportArtifactAsync(
                fileName,
                workingStream,
                cancellationToken);

            var run = runFactory.CreateImportRun(
                request.Profile,
                requestedByUserId,
                requestedByUserName,
                inputFileName,
                inputFilePath,
                new ProductSyncImportRunOptions
                {
                    ContinueOnImageFailure = request.ContinueOnImageFailure
                },
                storeId: storeContext?.GetStampStoreId());

            var queued = false;
            try
            {
                using var scope = efCoreScopeProvider.CreateScope();
                queued = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var hasActiveImport = await db.ProductSyncRuns
                        .AnyAsync(
                            x => x.Direction == ProductSyncDirection.Import &&
                                 (x.Status == ProductSyncRunStatus.Queued || x.Status == ProductSyncRunStatus.Running),
                            cancellationToken);

                    if (hasActiveImport)
                    {
                        return false;
                    }

                    db.ProductSyncRuns.Add(run);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                scope.Complete();
            }
            catch
            {
                await artifactService.DeleteIfExistsAsync(inputFilePath, CancellationToken.None);
                throw;
            }

            if (!queued)
            {
                await artifactService.DeleteIfExistsAsync(inputFilePath, CancellationToken.None);
                result.AddErrorMessage("An import is already queued or running.");
                return result;
            }

            result.ResultObject = MapRun(run);
            return result;
        }
        finally
        {
            if (bufferedStream != null)
            {
                await bufferedStream.DisposeAsync();
            }
        }
    }

    public async Task<CrudResult<ProductSyncRunDto>> StartExportAsync(
        StartProductExportDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductSyncRunDto>();
        request ??= new StartProductExportDto();

        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Please select a specific store before exporting products.");
            return result;
        }

        var run = runFactory.CreateExportRun(
            request.Profile,
            requestedByUserId,
            requestedByUserName,
            new ProductSyncExportRunOptions(),
            storeId: storeContext?.GetStampStoreId());

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.ProductSyncRuns.Add(run);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        result.ResultObject = MapRun(run);
        return result;
    }

    public async Task<ProductSyncRunPageDto> GetRunsAsync(
        ProductSyncDirection? direction,
        ProductSyncRunStatus? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ProductSyncRuns
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId);

            if (direction.HasValue)
            {
                query = query.Where(x => x.Direction == direction.Value);
            }

            if (status.HasValue)
            {
                query = query.Where(x => x.Status == status.Value);
            }

            var totalItems = await query.CountAsync(cancellationToken);
            var items = await query
                .OrderByDescending(x => x.DateCreatedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return (totalItems, items);
        });
        scope.Complete();

        var totalPages = Math.Max(1, (int)Math.Ceiling(data.totalItems / (double)pageSize));
        return new ProductSyncRunPageDto
        {
            Items = data.items.Select(MapRun).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalItems = data.totalItems,
            TotalPages = totalPages,
            HasPreviousPage = page > 1,
            HasNextPage = page < totalPages
        };
    }

    public async Task<ProductSyncRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        ProductSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductSyncRuns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == runId, cancellationToken));
            scope.Complete();
        }

        return run == null ? null : MapRun(run);
    }

    public async Task<ProductSyncIssuePageDto> GetIssuesAsync(
        Guid runId,
        ProductSyncIssueSeverity? severity,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 500);

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var runAccessible = await db.ProductSyncRuns
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .AnyAsync(x => x.Id == runId, cancellationToken);

            if (!runAccessible)
            {
                return (totalItems: 0, items: new List<ProductSyncIssue>());
            }

            var query = db.ProductSyncIssues
                .AsNoTracking()
                .Where(x => x.RunId == runId);

            if (severity.HasValue)
            {
                query = query.Where(x => x.Severity == severity.Value);
            }

            var totalItems = await query.CountAsync(cancellationToken);
            var items = await query
                .OrderByDescending(x => x.DateCreatedUtc)
                .ThenBy(x => x.RowNumber)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return (totalItems, items);
        });
        scope.Complete();

        var totalPages = Math.Max(1, (int)Math.Ceiling(data.totalItems / (double)pageSize));
        return new ProductSyncIssuePageDto
        {
            Items = data.items.Select(MapIssue).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalItems = data.totalItems,
            TotalPages = totalPages,
            HasPreviousPage = page > 1,
            HasNextPage = page < totalPages
        };
    }

    public async Task<(Stream Stream, string FileName, string ContentType)?> OpenExportArtifactAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        ProductSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductSyncRuns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == runId, cancellationToken));
            scope.Complete();
        }

        if (run == null ||
            run.Direction != ProductSyncDirection.Export ||
            run.Status != ProductSyncRunStatus.Completed ||
            string.IsNullOrWhiteSpace(run.OutputFilePath))
        {
            return null;
        }

        var stream = await artifactService.OpenReadAsync(run.OutputFilePath, cancellationToken);
        if (stream == null)
        {
            return null;
        }

        var fileName = string.IsNullOrWhiteSpace(run.OutputFileName)
            ? $"products-export-{run.Id:N}.csv"
            : run.OutputFileName!;

        return (stream, fileName, "text/csv");
    }

    public async Task<bool> TryProcessNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        await RecoverStaleRunsAsync(recoverAllRunning: false, cancellationToken);

        Guid? claimedRunId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            claimedRunId = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var queuedRuns = await db.ProductSyncRuns
                    .AsNoTracking()
                    .Where(x => x.Status == ProductSyncRunStatus.Queued)
                    .OrderBy(x => x.DateCreatedUtc)
                    .Select(x => new { x.Id, x.Direction })
                    .ToListAsync(cancellationToken);

                foreach (var queuedRun in queuedRuns)
                {
                    var claimQuery = db.ProductSyncRuns
                        .Where(x => x.Id == queuedRun.Id && x.Status == ProductSyncRunStatus.Queued);

                    if (queuedRun.Direction == ProductSyncDirection.Import)
                    {
                        claimQuery = claimQuery.Where(_ =>
                            !db.ProductSyncRuns.Any(x =>
                                x.Direction == ProductSyncDirection.Import &&
                                x.Status == ProductSyncRunStatus.Running));
                    }

                    var startedAtUtc = DateTime.UtcNow;
                    var affectedRows = await claimQuery.ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.Status, ProductSyncRunStatus.Running)
                            .SetProperty(x => x.StartedAtUtc, startedAtUtc)
                            .SetProperty(x => x.ErrorMessage, (string?)null),
                        cancellationToken);

                    if (affectedRows == 1)
                    {
                        return (Guid?)queuedRun.Id;
                    }
                }

                return (Guid?)null;
            });
            scope.Complete();
        }

        if (!claimedRunId.HasValue)
        {
            return false;
        }

        ProductSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductSyncRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == claimedRunId.Value, cancellationToken));
            scope.Complete();
        }

        if (run == null)
        {
            return false;
        }

        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, cancellationToken);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

        try
        {
            if (run.Direction == ProductSyncDirection.Import)
            {
                var importResult = await ProcessImportRunAsync(run, cancellationToken);
                await CompleteRunAsync(
                    run.Id,
                    importResult.Success,
                    importResult.ErrorMessage,
                    importResult.ItemsProcessed,
                    importResult.ItemsSucceeded,
                    importResult.ItemsFailed,
                    importResult.Issues,
                    outputFileName: null,
                    outputFilePath: null,
                    cancellationToken);
            }
            else
            {
                var exportResult = await ProcessExportRunAsync(run, cancellationToken);
                await CompleteRunAsync(
                    run.Id,
                    exportResult.Success,
                    exportResult.ErrorMessage,
                    exportResult.ItemsProcessed,
                    exportResult.ItemsSucceeded,
                    exportResult.ItemsFailed,
                    exportResult.Issues,
                    exportResult.OutputFileName,
                    exportResult.OutputFilePath,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Product sync run {RunId} was cancelled during shutdown; transitioning to Failed.", run.Id);
            var issue = issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.System,
                "run_cancelled",
                "Product sync run was interrupted by host shutdown.");

            try
            {
                await CompleteRunAsync(
                    run.Id,
                    success: false,
                    errorMessage: "Product sync run was interrupted by host shutdown.",
                    itemsProcessed: 0,
                    itemsSucceeded: 0,
                    itemsFailed: 1,
                    [issue],
                    outputFileName: null,
                    outputFilePath: null,
                    CancellationToken.None);
            }
            catch (Exception completeEx)
            {
                logger.LogError(completeEx, "Failed to persist cancelled state for interrupted product sync run {RunId}.", run.Id);
            }

            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Product sync run {RunId} failed unexpectedly.", run.Id);
            var issue = issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.System,
                "unexpected_error",
                ex.Message);

            await CompleteRunAsync(
                run.Id,
                success: false,
                errorMessage: ex.Message,
                itemsProcessed: 0,
                itemsSucceeded: 0,
                itemsFailed: 1,
                [issue],
                outputFileName: null,
                outputFilePath: null,
                CancellationToken.None);
        }

        return true;
    }

    public async Task<int> RecoverStaleRunsAsync(
        bool recoverAllRunning = false,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var staleCutoffUtc = now.AddMinutes(-Math.Max(15, _settings.StaleRunTimeoutMinutes));

        var recoveredCount = 0;
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var runningRuns = await db.ProductSyncRuns
                .Where(x => x.Status == ProductSyncRunStatus.Running)
                .ToListAsync(cancellationToken);

            var staleRuns = recoverAllRunning
                ? runningRuns
                : runningRuns
                    .Where(x => (x.StartedAtUtc ?? x.DateCreatedUtc) < staleCutoffUtc)
                    .ToList();

            if (staleRuns.Count == 0)
            {
                return false;
            }

            var code = recoverAllRunning ? "run_interrupted" : "run_timed_out";
            var message = recoverAllRunning
                ? "Product sync run was interrupted by an unexpected host restart and marked failed."
                : "Product sync run exceeded the maximum runtime lease and was marked failed.";

            foreach (var staleRun in staleRuns)
            {
                staleRun.Status = ProductSyncRunStatus.Failed;
                staleRun.CompletedAtUtc = now;
                staleRun.ErrorMessage = message;
                staleRun.ErrorCount = Math.Max(1, staleRun.ErrorCount);
                staleRun.ItemsFailed = Math.Max(1, staleRun.ItemsFailed);

                db.ProductSyncIssues.Add(issueFactory.Create(
                    staleRun.Id,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.System,
                    code,
                    message));
            }

            await db.SaveChangesAsync(cancellationToken);
            recoveredCount = staleRuns.Count;
            return true;
        });
        scope.Complete();

        if (recoveredCount > 0)
        {
            logger.LogWarning(
                "Recovered {RecoveredCount} stale running product sync run(s) (recoverAllRunning={RecoverAll}).",
                recoveredCount,
                recoverAllRunning);
        }

        return recoveredCount;
    }

    public async Task CleanupRunsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var runCutoffUtc = now.AddDays(-Math.Max(1, _settings.RunRetentionDays));
        var artifactCutoffUtc = now.AddDays(-Math.Max(1, _settings.ArtifactRetentionDays));

        List<(Guid Id, string? InputFilePath, string? OutputFilePath)> artifactRuns;
        List<(Guid Id, string? InputFilePath, string? OutputFilePath)> oldRuns;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (artifactRuns, oldRuns) = await scope.ExecuteWithContextAsync(async db =>
            {
                var artifactRows = await db.ProductSyncRuns
                    .Where(x => x.DateCreatedUtc < artifactCutoffUtc)
                    .Where(x => x.InputFilePath != null || x.OutputFilePath != null)
                    .Select(x => new ValueTuple<Guid, string?, string?>(x.Id, x.InputFilePath, x.OutputFilePath))
                    .ToListAsync(cancellationToken);

                var oldRunRows = await db.ProductSyncRuns
                    .Where(x => x.DateCreatedUtc < runCutoffUtc)
                    .Select(x => new ValueTuple<Guid, string?, string?>(x.Id, x.InputFilePath, x.OutputFilePath))
                    .ToListAsync(cancellationToken);

                return (artifactRows, oldRunRows);
            });
            scope.Complete();
        }

        var artifactPathsToDelete = artifactRuns
            .Concat(oldRuns)
            .SelectMany(x => new[] { x.InputFilePath, x.OutputFilePath })
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var path in artifactPathsToDelete)
        {
            await artifactService.DeleteIfExistsAsync(path, cancellationToken);
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                if (artifactRuns.Count > 0)
                {
                    var artifactRunIds = artifactRuns.Select(x => x.Id).Distinct().ToList();
                    foreach (var chunk in artifactRunIds.Chunk(MaxInClauseBatchSize))
                    {
                        var chunkIds = chunk.ToList();
                        var runs = await db.ProductSyncRuns
                            .Where(x => chunkIds.Contains(x.Id))
                            .ToListAsync(cancellationToken);

                        foreach (var run in runs)
                        {
                            run.InputFilePath = null;
                            run.OutputFilePath = null;
                        }
                    }
                }

                if (oldRuns.Count > 0)
                {
                    var oldRunIds = oldRuns.Select(x => x.Id).Distinct().ToList();
                    foreach (var chunk in oldRunIds.Chunk(MaxInClauseBatchSize))
                    {
                        var chunkIds = chunk.ToList();
                        var runs = await db.ProductSyncRuns
                            .Where(x => chunkIds.Contains(x.Id))
                            .ToListAsync(cancellationToken);

                        db.ProductSyncRuns.RemoveRange(runs);
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
    }

    private async Task<(
        bool Success,
        string? ErrorMessage,
        int ItemsProcessed,
        int ItemsSucceeded,
        int ItemsFailed,
        List<ProductSyncIssue> Issues)> ProcessImportRunAsync(
        ProductSyncRun run,
        CancellationToken cancellationToken)
    {
        var issues = new List<ProductSyncIssue>();
        var itemsProcessed = 0;
        var itemsSucceeded = 0;
        var itemsFailed = 0;

        var importOptions = DeserializeImportOptions(run.OptionsJson);

        var stream = await artifactService.OpenReadAsync(run.InputFilePath, cancellationToken);
        if (stream == null)
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.System,
                "input_artifact_missing",
                "Input CSV artifact could not be opened."));

            return (false, "Input CSV artifact could not be opened.", 0, 0, 1, issues);
        }

        await using (stream)
        {
            var document = await csvMapper.ParseAsync(stream, run.Profile, cancellationToken);
            var validation = await importValidator.ValidateAsync(
                document,
                run.Profile,
                Math.Max(1, _settings.MaxValidationIssuesReturned),
                cancellationToken);

            issues.AddRange(validation.Issues.Select(x => issueFactory.Create(
                run.Id,
                x.Severity,
                x.Stage,
                x.Code,
                x.Message,
                x.RowNumber,
                x.Handle,
                x.Sku,
                x.Field)));

            if (validation.TotalErrorCount > 0)
            {
                return (false, "Import blocked by validation errors.", 0, 0, validation.RowCount, issues);
            }

            var rowsByHandle = document.Rows
                .Where(x => !string.IsNullOrWhiteSpace(Normalize(x[ShopifyCsvSchema.Handle])))
                .GroupBy(x => Normalize(x[ShopifyCsvSchema.Handle])!, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var productTypes = await productTypeService.GetProductTypes(cancellationToken);
            var productTypeByName = productTypes
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var taxGroups = await taxService.GetTaxGroups(cancellationToken);
            var taxGroupByName = taxGroups
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var mediaFolderCache = new Dictionary<MediaFolderKey, int>();
            var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(run.StoreId, cancellationToken);

            foreach (var handleRows in rowsByHandle)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var handle = handleRows.Key;
                itemsProcessed++;

                try
                {
                    var imported = await ImportHandleAsync(
                        run,
                        handle,
                        handleRows.OrderBy(x => x.RowNumber).ToList(),
                        importOptions,
                        productTypeByName,
                        taxGroupByName,
                        mediaFolderCache,
                        allowedProductRootIds,
                        issues,
                        cancellationToken);

                    if (imported)
                    {
                        itemsSucceeded++;
                    }
                    else
                    {
                        itemsFailed++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Import failed for handle {Handle} in run {RunId}.", handle, run.Id);
                    itemsFailed++;
                    issues.Add(issueFactory.Create(
                        run.Id,
                        ProductSyncIssueSeverity.Error,
                        ProductSyncStage.Import,
                        "handle_import_failed",
                        ex.Message,
                        handle: handle));
                }
            }
        }

        return (itemsFailed == 0, itemsFailed == 0 ? null : "One or more handles failed to import.", itemsProcessed, itemsSucceeded, itemsFailed, issues);
    }

    private async Task<bool> ImportHandleAsync(
        ProductSyncRun run,
        string handle,
        List<ProductSyncCsvRow> rows,
        ProductSyncImportRunOptions importOptions,
        Dictionary<string, ProductType> productTypeByName,
        Dictionary<string, TaxGroup> taxGroupByName,
        Dictionary<MediaFolderKey, int> mediaFolderCache,
        HashSet<Guid>? allowedProductRootIds,
        List<ProductSyncIssue> issues,
        CancellationToken cancellationToken)
    {
        var existingRootId = await FindRootIdByHandleAsync(handle, cancellationToken);
        if (existingRootId.HasValue &&
            allowedProductRootIds != null &&
            !allowedProductRootIds.Contains(existingRootId.Value))
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Matching,
                "cross_store_handle_conflict",
                $"Handle '{handle}' already belongs to another store and cannot be modified from this store.",
                handle: handle));
            return false;
        }

        var rowSkus = rows.Select(x => Normalize(x[ShopifyCsvSchema.VariantSku]))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (rowSkus.Count > 0)
        {
            var skuMatchedRootIds = await FindRootIdsBySkusAsync(rowSkus, cancellationToken);
            if (allowedProductRootIds != null &&
                skuMatchedRootIds.Any(id => !allowedProductRootIds.Contains(id)))
            {
                issues.Add(issueFactory.Create(
                    run.Id,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Matching,
                    "cross_store_sku_conflict",
                    $"One or more SKUs on handle '{handle}' belong to another store and cannot be modified from this store.",
                    handle: handle));
                return false;
            }

            if (!existingRootId.HasValue)
            {
                if (skuMatchedRootIds.Count > 1)
                {
                    issues.Add(issueFactory.Create(
                        run.Id,
                        ProductSyncIssueSeverity.Error,
                        ProductSyncStage.Matching,
                        "ambiguous_sku_match",
                        "SKU fallback matched multiple product roots. Handle cannot be resolved.",
                        handle: handle));
                    return false;
                }

                if (skuMatchedRootIds.Count == 1)
                {
                    existingRootId = skuMatchedRootIds[0];
                }
            }
        }

        var existingRoot = existingRootId.HasValue
            ? await productService.GetProductRoot(existingRootId.Value, includeProducts: true, cancellationToken: cancellationToken)
            : null;

        var firstRow = rows[0];
        var resolvedTitle = Normalize(firstRow[ShopifyCsvSchema.Title]) ?? existingRoot?.RootName;
        var title = ResolveRequiredTitle(resolvedTitle, handle);
        var safeTitle = title ?? string.Empty;
        var rawBodyHtml = Normalize(firstRow[ShopifyCsvSchema.BodyHtml]) ?? string.Empty;
        var bodyHtml = SanitizeBodyHtml(rawBodyHtml);
        var vendor = Normalize(firstRow[ShopifyCsvSchema.Vendor]);
        var tags = Normalize(firstRow[ShopifyCsvSchema.Tags]);
        var productCategory = Normalize(firstRow[ShopifyCsvSchema.ProductCategory]);
        var typeName = Normalize(firstRow[ShopifyCsvSchema.Type]);
        var collectionName = Normalize(firstRow[ShopifyCsvSchema.Collection]);

        if (!string.IsNullOrWhiteSpace(collectionName))
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Warning,
                ProductSyncStage.Mapping,
                "collection_ignored",
                "Collection data is ignored in this import profile.",
                firstRow.RowNumber,
                handle: handle,
                field: ShopifyCsvSchema.Collection));
        }

        var productType = await ResolveProductTypeAsync(
            run.Id,
            handle,
            typeName,
            existingRoot?.ProductTypeId,
            productTypeByName,
            issues,
            cancellationToken);

        if (productType == null)
        {
            return false;
        }

        var taxCode = rows
            .Select(x => Normalize(x[ShopifyCsvSchema.VariantTaxCode]))
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        var taxGroup = await ResolveTaxGroupAsync(
            run.Id,
            handle,
            taxCode,
            existingRoot?.TaxGroupId,
            taxGroupByName,
            issues,
            cancellationToken);

        if (taxGroup == null)
        {
            return false;
        }

        var optionTypeMap = ParseOptionTypeMap(rows, run.Profile, run.Id, handle, issues);
        if (run.Profile == ProductSyncProfile.MerchelloExtended &&
            rows.Any(x => !string.IsNullOrWhiteSpace(Normalize(x[ShopifyCsvSchema.ExtendedVariantExtendedDataJson]))))
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Warning,
                ProductSyncStage.Mapping,
                "variant_extended_data_ignored",
                "Merchello:VariantExtendedDataJson is not supported by the current variant model and was ignored.",
                handle: handle,
                field: ShopifyCsvSchema.ExtendedVariantExtendedDataJson));
        }

        var rootImages = new List<Guid>();
        var variantImageByRowNumber = new Dictionary<int, List<Guid>>();
        var imageCache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);

        var rootImageUrls = rows
            .Select(x => Normalize(x[ShopifyCsvSchema.ImageSrc]))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var variantImageEntries = rows
            .Select(x => (RowNumber: x.RowNumber, Url: Normalize(x[ShopifyCsvSchema.VariantImage])))
            .Where(x => !string.IsNullOrWhiteSpace(x.Url))
            .ToList();

        if (rootImageUrls.Count > 0 || variantImageEntries.Count > 0)
        {
            var productMediaFolderId = global::Umbraco.Cms.Core.Constants.System.Root;
            if (!string.IsNullOrWhiteSpace(_settings.MediaImportRootFolderName))
            {
                var rootFolderId = GetOrCreateMediaFolder(
                    _settings.MediaImportRootFolderName,
                    global::Umbraco.Cms.Core.Constants.System.Root,
                    mediaFolderCache);
                productMediaFolderId = GetOrCreateMediaFolder(handle, rootFolderId, mediaFolderCache);
            }

            foreach (var imageUrl in rootImageUrls)
            {
                var mediaKey = await ImportImageAsync(
                    run.Id,
                    handle,
                    null,
                    ShopifyCsvSchema.ImageSrc,
                    imageUrl,
                    productMediaFolderId,
                    importOptions.ContinueOnImageFailure,
                    issues,
                    imageCache,
                    cancellationToken);

                if (mediaKey.HasValue)
                {
                    rootImages.Add(mediaKey.Value);
                }
                else if (!importOptions.ContinueOnImageFailure)
                {
                    return false;
                }
            }

            foreach (var (rowNumber, variantImageUrl) in variantImageEntries)
            {
                var mediaKey = await ImportImageAsync(
                    run.Id,
                    handle,
                    rowNumber,
                    ShopifyCsvSchema.VariantImage,
                    variantImageUrl!,
                    productMediaFolderId,
                    importOptions.ContinueOnImageFailure,
                    issues,
                    imageCache,
                    cancellationToken);

                if (mediaKey.HasValue)
                {
                    variantImageByRowNumber[rowNumber] = [mediaKey.Value];
                }
                else if (!importOptions.ContinueOnImageFailure)
                {
                    return false;
                }
            }
        }

        var publishedDefault = ParsePublished(firstRow[ShopifyCsvSchema.Published], fallback: true);
        var defaultPrice = ParseDecimal(firstRow[ShopifyCsvSchema.VariantPrice]) ?? 0m;
        var defaultCost = ParseDecimal(firstRow[ShopifyCsvSchema.CostPerItem]) ?? 0m;
        var defaultSku = Normalize(firstRow[ShopifyCsvSchema.VariantSku]);
        var defaultBarcode = Normalize(firstRow[ShopifyCsvSchema.VariantBarcode]);

        Guid productRootId;
        if (existingRoot == null)
        {
            var createResult = await productService.CreateProductRoot(
                new CreateProductRootDto
                {
                    RootName = safeTitle,
                    TaxGroupId = taxGroup.Id,
                    ProductTypeId = productType.Id,
                    RootImages = rootImages,
                    DefaultVariant = new CreateVariantDto
                    {
                        Name = safeTitle,
                        Price = defaultPrice,
                        CostOfGoods = defaultCost,
                        Sku = defaultSku,
                        Gtin = defaultBarcode,
                        AvailableForPurchase = publishedDefault,
                        CanPurchase = publishedDefault
                    }
                },
                cancellationToken);

            if (!createResult.Success || createResult.ResultObject == null)
            {
                var error = createResult.Messages.FirstOrDefault(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error)?.Message
                            ?? "Unknown create product error.";
                issues.Add(issueFactory.Create(
                    run.Id,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Import,
                    "create_product_root_failed",
                    error,
                    handle: handle));
                return false;
            }

            productRootId = createResult.ResultObject.Id;
            allowedProductRootIds?.Add(productRootId);
        }
        else
        {
            productRootId = existingRoot.Id;
        }

        var variantOptions = BuildVariantOptions(rows, optionTypeMap, existingRoot);
        List<SaveProductOptionDto> addonOptions;
        if (run.Profile == ProductSyncProfile.ShopifyStrict)
        {
            addonOptions = MapExistingAddonOptions(existingRoot);
        }
        else
        {
            var (addonSuccess, parsedAddons) = ParseExtendedAddonOptions(run.Id, handle, rows, issues);
            if (!addonSuccess)
            {
                return false;
            }

            addonOptions = parsedAddons;
        }

        var parsedImportTags = tags != null
            ? tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : null;
        var updateRootResult = await productService.UpdateProductRoot(
            productRootId,
            new UpdateProductRootDto
            {
                RootName = safeTitle,
                RootUrl = handle,
                Description = ToTipTapJson(bodyHtml),
                RootImages = rootImages.Count > 0 ? rootImages : null,
                Vendor = vendor,
                Tags = parsedImportTags,
                ShoppingFeedBrand = vendor,
                ProductTypeId = productType.Id,
                TaxGroupId = taxGroup.Id
            },
            cancellationToken);

        if (!updateRootResult.Success)
        {
            var error = updateRootResult.Messages.FirstOrDefault(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error)?.Message
                        ?? "Unknown update product error.";
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Import,
                "update_product_root_failed",
                error,
                handle: handle));
            return false;
        }

        var optionsToSave = variantOptions
            .Concat(addonOptions)
            .ToList();

        var saveOptionsResult = await productService.SaveProductOptions(productRootId, optionsToSave, cancellationToken);
        if (!saveOptionsResult.Success)
        {
            var error = saveOptionsResult.Messages.FirstOrDefault(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error)?.Message
                        ?? "Unknown save options error.";
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Import,
                "save_options_failed",
                error,
                handle: handle));
            return false;
        }

        var refreshedRoot = await productService.GetProductRoot(productRootId, includeProducts: true, cancellationToken: cancellationToken);
        if (refreshedRoot == null)
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Import,
                "refresh_product_failed",
                "The product could not be reloaded after saving options.",
                handle: handle));
            return false;
        }

        var variantGeneratingOptions = refreshedRoot.ProductOptions
            .Where(x => x.IsVariant)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToList();

        var variantRows = rows
            .Where(HasVariantRowData)
            .ToList();

        if (variantRows.Count == 0)
        {
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Mapping,
                "missing_variant_rows",
                "No variant rows were found for this handle. Include at least one row with variant data.",
                handle: handle));
            return false;
        }

        var rowFailures = 0;
        foreach (var row in variantRows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var variant = ResolveVariantForRow(refreshedRoot, variantGeneratingOptions, row, run.Id, handle, issues);
            if (variant == null)
            {
                rowFailures++;
                continue;
            }

            var variantName = BuildVariantName(row, safeTitle);
            var sku = Normalize(row[ShopifyCsvSchema.VariantSku]);
            var gtin = Normalize(row[ShopifyCsvSchema.VariantBarcode]) ?? Normalize(row[ShopifyCsvSchema.VariantBarcodes]);
            var price = ParseDecimal(row[ShopifyCsvSchema.VariantPrice]);
            var compareAt = ParseDecimal(row[ShopifyCsvSchema.VariantCompareAtPrice]);
            var cost = ParseDecimal(row[ShopifyCsvSchema.CostPerItem]);
            var published = ParsePublished(row[ShopifyCsvSchema.Published], fallback: publishedDefault);

            var resolvedPrice = price ?? variant.Price;
            var isOnSale = compareAt.HasValue && compareAt.Value > resolvedPrice;

            var updateVariantResult = await productService.UpdateVariant(
                productRootId,
                variant.Id,
                new UpdateVariantDto
                {
                    Name = variantName,
                    Sku = sku,
                    Gtin = gtin,
                    Price = price,
                    CostOfGoods = cost,
                    AvailableForPurchase = published,
                    CanPurchase = published,
                    OnSale = isOnSale,
                    PreviousPrice = isOnSale ? compareAt : null,
                    ClearPreviousPrice = !isOnSale,
                    ClearSaleStartUtc = true,
                    ClearSaleEndUtc = true,
                    Images = variantImageByRowNumber.TryGetValue(row.RowNumber, out var imageKeys)
                        ? imageKeys
                        : null
                },
                cancellationToken);

            if (!updateVariantResult.Success)
            {
                rowFailures++;
                var error = updateVariantResult.Messages.FirstOrDefault(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error)?.Message
                            ?? "Unknown variant update error.";
                issues.Add(issueFactory.Create(
                    run.Id,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Import,
                    "update_variant_failed",
                    error,
                    row.RowNumber,
                    handle,
                    variant.Sku,
                    ShopifyCsvSchema.VariantSku));
            }
        }

        var rootExtendedData = ParseRootExtendedData(rows, run.Profile);
        await ApplyRootExtendedDataAsync(
            productRootId,
            run.Profile,
            rootExtendedData,
            handle,
            vendor,
            tags,
            typeName,
            productCategory,
            collectionName,
            cancellationToken);

        return rowFailures == 0;
    }

    private (bool Success, List<SaveProductOptionDto> Options) ParseExtendedAddonOptions(
        Guid runId,
        string handle,
        List<ProductSyncCsvRow> rows,
        List<ProductSyncIssue> issues)
    {
        var addonJson = rows
            .Select(x => Normalize(x[ShopifyCsvSchema.ExtendedAddonOptionsJson]))
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        if (string.IsNullOrWhiteSpace(addonJson))
        {
            return (true, []);
        }

        try
        {
            using var document = JsonDocument.Parse(addonJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                issues.Add(issueFactory.Create(
                    runId,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Mapping,
                    "invalid_addon_options_json",
                    "Merchello:AddonOptionsJson must be a JSON array.",
                    handle: handle,
                    field: ShopifyCsvSchema.ExtendedAddonOptionsJson));
                return (false, []);
            }

            var parsed = JsonSerializer.Deserialize<List<SaveProductOptionDto>>(addonJson, JsonOptions) ?? [];
            foreach (var option in parsed)
            {
                option.IsVariant = false;
                option.Id = null;
                foreach (var value in option.Values)
                {
                    value.Id = null;
                }
            }

            return (true, parsed);
        }
        catch (Exception)
        {
            issues.Add(issueFactory.Create(
                runId,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Mapping,
                "invalid_addon_options_json",
                "Merchello:AddonOptionsJson could not be parsed.",
                handle: handle,
                field: ShopifyCsvSchema.ExtendedAddonOptionsJson));
            return (false, []);
        }
    }

    private Dictionary<string, object>? ParseRootExtendedData(List<ProductSyncCsvRow> rows, ProductSyncProfile profile)
    {
        if (profile != ProductSyncProfile.MerchelloExtended)
        {
            return null;
        }

        var json = rows
            .Select(x => Normalize(x[ShopifyCsvSchema.ExtendedRootExtendedDataJson]))
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                result[property.Name] = ConvertJsonElement(property.Value) ?? string.Empty;
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    internal int ExportBatchSize { get; set; } = 500;

    private async Task<(
        bool Success,
        string? ErrorMessage,
        int ItemsProcessed,
        int ItemsSucceeded,
        int ItemsFailed,
        List<ProductSyncIssue> Issues,
        string? OutputFileName,
        string? OutputFilePath)> ProcessExportRunAsync(
        ProductSyncRun run,
        CancellationToken cancellationToken)
    {
        var issues = new List<ProductSyncIssue>();
        var storeWebsiteUrl = await ResolveStoreWebsiteUrlAsync(cancellationToken);
        var counters = new int[3]; // [0] processed, [1] succeeded, [2] failed

        var suggestedName = $"products-export-{DateTime.UtcNow:yyyyMMddHHmmss}.csv";
        var (outputFileName, outputFilePath, outputStream) = await artifactService.CreateExportArtifactAsync(suggestedName, cancellationToken);

        try
        {
            await using (outputStream)
            {
                await csvMapper.WriteAsync(
                    outputStream,
                    run.Profile,
                    StreamProductExportRowsAsync(run, storeWebsiteUrl, issues, counters, cancellationToken),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            await artifactService.DeleteIfExistsAsync(outputFilePath, CancellationToken.None);
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Export,
                "export_write_failed",
                ex.Message));
            return (false, ex.Message, counters[0], counters[1], Math.Max(counters[2], 1), issues, null, null);
        }

        var itemsProcessed = counters[0];
        var itemsSucceeded = counters[1];
        var itemsFailed = counters[2];
        return (itemsFailed == 0, itemsFailed == 0 ? null : "One or more products failed to export.", itemsProcessed, itemsSucceeded, itemsFailed, issues, outputFileName, outputFilePath);
    }

    private async IAsyncEnumerable<ProductSyncCsvRow> StreamProductExportRowsAsync(
        ProductSyncRun run,
        string? storeWebsiteUrl,
        List<ProductSyncIssue> issues,
        int[] counters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(run.StoreId, cancellationToken);
        if (allowedProductRootIds != null && allowedProductRootIds.Count == 0)
        {
            yield break;
        }

        var batchSize = Math.Max(1, ExportBatchSize);
        var exportImageCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var nextRowNumber = 2;
        Guid? lastId = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<ProductRoot> productRoots;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                productRoots = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.RootProducts
                        .AsNoTracking()
                        .Include(x => x.ProductType)
                        .Include(x => x.TaxGroup)
                        .Include(x => x.ProductRootTags)
                            .ThenInclude(prt => prt.ProductTag)
                        .Include(x => x.Products)
                        .AsSplitQuery();

                    if (allowedProductRootIds != null)
                    {
                        query = query.Where(x => allowedProductRootIds.Contains(x.Id));
                    }

                    if (lastId.HasValue)
                    {
                        var cursor = lastId.Value;
                        query = query.Where(x => x.Id.CompareTo(cursor) > 0);
                    }

                    return await query
                        .OrderBy(x => x.Id)
                        .Take(batchSize)
                        .ToListAsync(cancellationToken);
                });
                scope.Complete();
            }

            if (productRoots.Count == 0)
            {
                yield break;
            }

            // Keep image cache bounded on very large catalogs
            if (exportImageCache.Count > 50_000)
            {
                exportImageCache.Clear();
            }

            foreach (var root in productRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                counters[0]++;

                List<ProductSyncCsvRow>? rootRows = null;
                try
                {
                    var variants = root.Products
                        .OrderByDescending(x => x.Default)
                        .ThenBy(x => x.Name)
                        .ToList();

                    if (variants.Count == 0)
                    {
                        issues.Add(issueFactory.Create(
                            run.Id,
                            ProductSyncIssueSeverity.Warning,
                            ProductSyncStage.Export,
                            "product_without_variants",
                            "Product root has no variants and was skipped.",
                            handle: root.RootUrl));
                        continue;
                    }

                    var variantOptions = root.ProductOptions
                        .Where(x => x.IsVariant)
                        .OrderBy(x => x.SortOrder)
                        .ThenBy(x => x.Id)
                        .ToList();

                    if (variantOptions.Count > 3)
                    {
                        issues.Add(issueFactory.Create(
                            run.Id,
                            ProductSyncIssueSeverity.Warning,
                            ProductSyncStage.Export,
                            "variant_options_truncated",
                            $"Product '{root.RootName}' has {variantOptions.Count} variant options. Export truncated to first 3 for Shopify compatibility.",
                            handle: root.RootUrl));
                    }

                    var exportOptions = variantOptions.Take(3).ToList();
                    var optionTypeMap = exportOptions
                        .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                        .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            g => g.Key,
                            g => g.First().OptionTypeAlias ?? InferOptionTypeAlias(g.Key),
                            StringComparer.OrdinalIgnoreCase);

                    var handle = Normalize(root.RootUrl) ?? string.Empty;
                    var rootImageUrls = root.RootImages
                        .Select(img => ResolveImageReference(img, exportImageCache, storeWebsiteUrl))
                        .Where(url => !string.IsNullOrWhiteSpace(url))
                        .Cast<string>()
                        .ToList();

                    rootRows = new List<ProductSyncCsvRow>(variants.Count + Math.Max(0, rootImageUrls.Count - 1));

                    for (var variantIndex = 0; variantIndex < variants.Count; variantIndex++)
                    {
                        var variant = variants[variantIndex];
                        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                        var row = new ProductSyncCsvRow(nextRowNumber++, values);

                        row[ShopifyCsvSchema.Handle] = handle;
                        row[ShopifyCsvSchema.Title] = root.RootName;
                        row[ShopifyCsvSchema.BodyHtml] = ExtractTipTapMarkup(root.Description);
                        var exportTags = root.ProductRootTags
                            .Where(prt => prt.ProductTag != null && !string.IsNullOrWhiteSpace(prt.ProductTag.Name))
                            .Select(prt => prt.ProductTag.Name)
                            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        row[ShopifyCsvSchema.Vendor] = root.Vendor ?? root.ShoppingFeedBrand ?? ReadExtendedString(root.ExtendedData, ShopifyVendorKey);
                        row[ShopifyCsvSchema.ProductCategory] = ReadExtendedString(root.ExtendedData, ShopifyProductCategoryKey);
                        row[ShopifyCsvSchema.Type] = root.ProductType?.Name;
                        row[ShopifyCsvSchema.Tags] = exportTags.Count > 0
                            ? string.Join(", ", exportTags)
                            : ReadExtendedString(root.ExtendedData, ShopifyTagsKey);
                        row[ShopifyCsvSchema.Published] = variant.AvailableForPurchase ? "TRUE" : "FALSE";
                        row[ShopifyCsvSchema.Status] = variant.AvailableForPurchase ? "active" : "draft";
                        row[ShopifyCsvSchema.VariantSku] = variant.Sku;
                        var exportSale = variant.GetEffectiveSalePricing();
                        row[ShopifyCsvSchema.VariantPrice] = FormatDecimal(exportSale.EffectivePrice);
                        row[ShopifyCsvSchema.VariantCompareAtPrice] = exportSale.IsOnSale && exportSale.CompareAtPrice.HasValue
                            ? FormatDecimal(exportSale.CompareAtPrice.Value)
                            : null;
                        row[ShopifyCsvSchema.VariantInventoryQty] = null;
                        row[ShopifyCsvSchema.VariantBarcode] = variant.Gtin;
                        row[ShopifyCsvSchema.VariantTaxCode] = root.TaxGroup?.Name;
                        row[ShopifyCsvSchema.CostPerItem] = FormatDecimal(variant.CostOfGoods);

                        if (variantIndex == 0 && rootImageUrls.Count > 0)
                        {
                            row[ShopifyCsvSchema.ImageSrc] = rootImageUrls[0];
                            row[ShopifyCsvSchema.ImagePosition] = "1";
                        }
                        else
                        {
                            row[ShopifyCsvSchema.ImageSrc] = null;
                        }

                        row[ShopifyCsvSchema.VariantImage] = ResolveImageReference(variant.Images.FirstOrDefault(), exportImageCache, storeWebsiteUrl);

                        var variantOptionValueIds = ParseVariantOptionsKey(variant.VariantOptionsKey);
                        for (var optionIndex = 0; optionIndex < exportOptions.Count; optionIndex++)
                        {
                            var option = exportOptions[optionIndex];
                            var optionValueId = optionIndex < variantOptionValueIds.Count
                                ? variantOptionValueIds[optionIndex]
                                : Guid.Empty;

                            var valueName = option.ProductOptionValues
                                .FirstOrDefault(x => x.Id == optionValueId)
                                ?.Name;

                            row[$"Option{optionIndex + 1} Name"] = option.Name;
                            row[$"Option{optionIndex + 1} Value"] = valueName;
                        }

                        if (run.Profile == ProductSyncProfile.MerchelloExtended)
                        {
                            row[ShopifyCsvSchema.ExtendedAddonOptionsJson] = JsonSerializer.Serialize(
                                MapAddonOptionsForExport(root),
                                JsonOptions);
                            row[ShopifyCsvSchema.ExtendedOptionTypeMapJson] = JsonSerializer.Serialize(optionTypeMap, JsonOptions);
                            row[ShopifyCsvSchema.ExtendedRootExtendedDataJson] = JsonSerializer.Serialize(root.ExtendedData, JsonOptions);
                            row[ShopifyCsvSchema.ExtendedVariantExtendedDataJson] = null;
                        }

                        rootRows.Add(row);
                    }

                    // Emit secondary root gallery images as Shopify image continuation rows
                    for (var imageIndex = 1; imageIndex < rootImageUrls.Count; imageIndex++)
                    {
                        var continuationValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                        var continuationRow = new ProductSyncCsvRow(nextRowNumber++, continuationValues);
                        continuationRow[ShopifyCsvSchema.Handle] = handle;
                        continuationRow[ShopifyCsvSchema.ImageSrc] = rootImageUrls[imageIndex];
                        continuationRow[ShopifyCsvSchema.ImagePosition] = (imageIndex + 1).ToString(CultureInfo.InvariantCulture);
                        rootRows.Add(continuationRow);
                    }

                    counters[1]++;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Export failed for product root {ProductRootId}", root.Id);
                    counters[2]++;
                    issues.Add(issueFactory.Create(
                        run.Id,
                        ProductSyncIssueSeverity.Error,
                        ProductSyncStage.Export,
                        "export_product_failed",
                        ex.Message,
                        handle: root.RootUrl));
                }

                if (rootRows != null)
                {
                    foreach (var row in rootRows)
                    {
                        yield return row;
                    }
                }
            }

            lastId = productRoots[^1].Id;
            if (productRoots.Count < batchSize)
            {
                yield break;
            }
        }
    }

    private async Task CompleteRunAsync(
        Guid runId,
        bool success,
        string? errorMessage,
        int itemsProcessed,
        int itemsSucceeded,
        int itemsFailed,
        List<ProductSyncIssue> issues,
        string? outputFileName,
        string? outputFilePath,
        CancellationToken cancellationToken)
    {
        var warnings = issues.Count(x => x.Severity == ProductSyncIssueSeverity.Warning);
        var errors = issues.Count(x => x.Severity == ProductSyncIssueSeverity.Error);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var run = await db.ProductSyncRuns.FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
            if (run == null)
            {
                return false;
            }

            run.Status = success ? ProductSyncRunStatus.Completed : ProductSyncRunStatus.Failed;
            run.ItemsProcessed = itemsProcessed;
            run.ItemsSucceeded = itemsSucceeded;
            run.ItemsFailed = itemsFailed;
            run.WarningCount = warnings;
            run.ErrorCount = errors;
            run.CompletedAtUtc = DateTime.UtcNow;
            run.ErrorMessage = errorMessage;
            run.OutputFileName = outputFileName;
            run.OutputFilePath = outputFilePath;

            if (issues.Count > 0)
            {
                db.ProductSyncIssues.AddRange(issues);
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private static string BuildVariantName(ProductSyncCsvRow row, string fallbackTitle)
    {
        var optionValues = new[]
            {
                Normalize(row[ShopifyCsvSchema.Option1Value]),
                Normalize(row[ShopifyCsvSchema.Option2Value]),
                Normalize(row[ShopifyCsvSchema.Option3Value])
            }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .ToList();

        if (optionValues.Count == 0)
        {
            return fallbackTitle;
        }

        return string.Join(" - ", optionValues);
    }

    internal static string SanitizeBodyHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var sanitizer = CreateHtmlSanitizer();
        return sanitizer.Sanitize(html);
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

    private static string ToTipTapJson(string? html)
    {
        var document = new Dictionary<string, object?>
        {
            ["markup"] = html ?? string.Empty,
            ["blocks"] = null
        };

        return JsonSerializer.Serialize(document, JsonOptions);
    }

    private static string ExtractTipTapMarkup(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(description);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("markup", out var markup) &&
                markup.ValueKind == JsonValueKind.String)
            {
                return markup.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // Not tiptap JSON, return raw value.
        }

        return description;
    }

    private async Task<Guid?> FindRootIdByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return null;
        }

        var normalized = handle.Trim().ToLowerInvariant();

        using var scope = efCoreScopeProvider.CreateScope();
        var rootId = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts
                .AsNoTracking()
                .Where(x => x.RootUrl != null && x.RootUrl.ToLower() == normalized)
                .Select(x => (Guid?)x.Id)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();

        return rootId;
    }

    private async Task<List<Guid>> FindRootIdsBySkusAsync(List<string> skus, CancellationToken cancellationToken)
    {
        if (skus.Count == 0)
        {
            return [];
        }

        var normalizedSkus = skus
            .Select(x => x.Trim().ToLowerInvariant())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalizedSkus.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Where(x => x.Sku != null && normalizedSkus.Contains(x.Sku.ToLower()))
                .Select(x => x.ProductRootId)
                .Distinct()
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    private async Task<ProductType?> ResolveProductTypeAsync(
        Guid runId,
        string handle,
        string? typeName,
        Guid? existingProductTypeId,
        Dictionary<string, ProductType> productTypeByName,
        List<ProductSyncIssue> issues,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            if (productTypeByName.TryGetValue(typeName!, out var productType))
            {
                return productType;
            }

            var createResult = await productTypeService.CreateProductType(typeName!, cancellationToken);
            if (!createResult.Success || createResult.ResultObject == null)
            {
                issues.Add(issueFactory.Create(
                    runId,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Matching,
                    "create_product_type_failed",
                    $"Could not create product type '{typeName}'.",
                    handle: handle,
                    field: ShopifyCsvSchema.Type));
                return null;
            }

            productTypeByName[typeName!] = createResult.ResultObject;
            return createResult.ResultObject;
        }

        if (existingProductTypeId.HasValue)
        {
            var cachedType = productTypeByName.Values.FirstOrDefault(x => x.Id == existingProductTypeId.Value);
            if (cachedType != null)
            {
                return cachedType;
            }

            var types = await productTypeService.GetProductTypes(cancellationToken);
            var existingType = types.FirstOrDefault(x => x.Id == existingProductTypeId.Value);
            if (existingType != null)
            {
                if (!string.IsNullOrWhiteSpace(existingType.Name))
                {
                    productTypeByName[existingType.Name!] = existingType;
                }

                return existingType;
            }
        }

        var fallback = productTypeByName.Values.FirstOrDefault();
        if (fallback != null)
        {
            return fallback;
        }

        var fallbackCreate = await productTypeService.CreateProductType("Default", cancellationToken);
        if (!fallbackCreate.Success || fallbackCreate.ResultObject == null)
        {
            issues.Add(issueFactory.Create(
                runId,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Matching,
                "no_product_type_available",
                "No product type was available and fallback type creation failed.",
                handle: handle));
            return null;
        }

        productTypeByName[fallbackCreate.ResultObject.Name ?? "Default"] = fallbackCreate.ResultObject;
        return fallbackCreate.ResultObject;
    }

    private async Task<TaxGroup?> ResolveTaxGroupAsync(
        Guid runId,
        string handle,
        string? taxCode,
        Guid? existingTaxGroupId,
        Dictionary<string, TaxGroup> taxGroupByName,
        List<ProductSyncIssue> issues,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(taxCode))
        {
            if (taxGroupByName.TryGetValue(taxCode!, out var taxGroup))
            {
                return taxGroup;
            }

            var noTax = await EnsureNoTaxGroupAsync(runId, handle, taxGroupByName, issues, cancellationToken);
            if (noTax != null)
            {
                issues.Add(issueFactory.Create(
                    runId,
                    ProductSyncIssueSeverity.Warning,
                    ProductSyncStage.Matching,
                    "tax_group_fallback_no_tax",
                    $"Tax code '{taxCode}' was not found. Assigned '{NoTaxGroupName}'.",
                    handle: handle,
                    field: ShopifyCsvSchema.VariantTaxCode));
            }

            return noTax;
        }

        if (existingTaxGroupId.HasValue)
        {
            var cachedTax = taxGroupByName.Values.FirstOrDefault(x => x.Id == existingTaxGroupId.Value);
            if (cachedTax != null)
            {
                return cachedTax;
            }

            var taxGroups = await taxService.GetTaxGroups(cancellationToken);
            var existingTax = taxGroups.FirstOrDefault(x => x.Id == existingTaxGroupId.Value);
            if (existingTax != null)
            {
                if (!string.IsNullOrWhiteSpace(existingTax.Name))
                {
                    taxGroupByName[existingTax.Name!] = existingTax;
                }

                return existingTax;
            }
        }

        return await EnsureNoTaxGroupAsync(runId, handle, taxGroupByName, issues, cancellationToken);
    }

    private async Task<TaxGroup?> EnsureNoTaxGroupAsync(
        Guid runId,
        string handle,
        Dictionary<string, TaxGroup> taxGroupByName,
        List<ProductSyncIssue> issues,
        CancellationToken cancellationToken)
    {
        if (taxGroupByName.TryGetValue(NoTaxGroupName, out var noTaxGroup))
        {
            return noTaxGroup;
        }

        var createResult = await taxService.CreateTaxGroup(NoTaxGroupName, 0m, cancellationToken);
        if (!createResult.Success || createResult.ResultObject == null)
        {
            issues.Add(issueFactory.Create(
                runId,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Matching,
                "create_no_tax_group_failed",
                $"The '{NoTaxGroupName}' tax group could not be created automatically.",
                handle: handle));
            return null;
        }

        taxGroupByName[NoTaxGroupName] = createResult.ResultObject;
        return createResult.ResultObject;
    }

    private List<SaveProductOptionDto> BuildVariantOptions(
        List<ProductSyncCsvRow> rows,
        Dictionary<string, string> optionTypeMap,
        ProductRoot? existingRoot)
    {
        var existingVariantOptions = existingRoot?.ProductOptions?.Where(o => o.IsVariant).ToList() ?? [];
        var options = new List<SaveProductOptionDto>();
        for (var optionIndex = 1; optionIndex <= 3; optionIndex++)
        {
            var optionNameColumn = $"Option{optionIndex} Name";
            var optionValueColumn = $"Option{optionIndex} Value";

            var optionName = rows
                .Select(x => Normalize(x[optionNameColumn]))
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

            if (string.IsNullOrWhiteSpace(optionName))
            {
                continue;
            }

            var values = rows
                .Select(x => Normalize(x[optionValueColumn]))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (values.Count == 0)
            {
                continue;
            }

            if (string.Equals(optionName, "Title", StringComparison.OrdinalIgnoreCase) &&
                values.All(v => string.Equals(v, "Default Title", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var existingOption = existingVariantOptions.FirstOrDefault(o =>
                string.Equals(o.Name, optionName, StringComparison.OrdinalIgnoreCase));

            var optionTypeAlias = optionTypeMap.TryGetValue(optionName, out var mappedType)
                ? mappedType
                : InferOptionTypeAlias(optionName);

            var optionUiAlias = string.Equals(optionTypeAlias, "colour", StringComparison.OrdinalIgnoreCase)
                ? "colour"
                : "dropdown";

            options.Add(new SaveProductOptionDto
            {
                Id = existingOption?.Id,
                Name = optionName,
                Alias = ProductInputValidation.IsValidOptionAlias(existingOption?.Alias)
                    ? existingOption!.Alias!.Trim()
                    : ProductInputValidation.SlugifyOptionAlias(optionName),
                SortOrder = optionIndex - 1,
                OptionTypeAlias = existingOption?.OptionTypeAlias ?? optionTypeAlias,
                OptionUiAlias = existingOption?.OptionUiAlias ?? optionUiAlias,
                IsVariant = true,
                IsMultiSelect = false,
                IsRequired = false,
                Values = values
                    .Select((valueName, valueIndex) =>
                    {
                        var existingValue = existingOption?.ProductOptionValues?.FirstOrDefault(v =>
                            string.Equals(v.Name, valueName, StringComparison.OrdinalIgnoreCase));

                        return new SaveOptionValueDto
                        {
                            Id = existingValue?.Id,
                            Name = valueName,
                            FullName = $"{optionName}: {valueName}",
                            SortOrder = valueIndex,
                            HexValue = existingValue?.HexValue,
                            MediaKey = existingValue?.MediaKey
                        };
                    })
                    .ToList()
            });
        }

        return options;
    }

    private List<SaveProductOptionDto> MapExistingAddonOptions(ProductRoot? existingRoot)
    {
        if (existingRoot?.ProductOptions == null)
        {
            return [];
        }

        return existingRoot.ProductOptions
            .Where(x => !x.IsVariant)
            .OrderBy(x => x.SortOrder)
            .Select(option => new SaveProductOptionDto
            {
                Id = option.Id,
                Name = option.Name ?? string.Empty,
                Alias = option.Alias,
                SortOrder = option.SortOrder,
                OptionTypeAlias = option.OptionTypeAlias,
                OptionUiAlias = option.OptionUiAlias,
                IsVariant = false,
                IsMultiSelect = option.IsMultiSelect,
                IsRequired = option.IsRequired,
                Values = option.ProductOptionValues
                    .OrderBy(x => x.SortOrder)
                    .Select(value => new SaveOptionValueDto
                    {
                        Id = value.Id,
                        Name = value.Name ?? string.Empty,
                        FullName = value.FullName,
                        SortOrder = value.SortOrder,
                        HexValue = value.HexValue,
                        MediaKey = value.MediaKey,
                        PriceAdjustment = value.PriceAdjustment,
                        CostAdjustment = value.CostAdjustment,
                        SkuSuffix = value.SkuSuffix,
                        WeightKg = value.WeightKg
                    })
                    .ToList()
            })
            .ToList();
    }

    private Dictionary<string, string> ParseOptionTypeMap(
        List<ProductSyncCsvRow> rows,
        ProductSyncProfile profile,
        Guid runId,
        string handle,
        List<ProductSyncIssue> issues)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (profile != ProductSyncProfile.MerchelloExtended)
        {
            return map;
        }

        var json = rows
            .Select(x => Normalize(x[ShopifyCsvSchema.ExtendedOptionTypeMapJson]))
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? [];
            foreach (var (key, value) in parsed)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                {
                    map[key.Trim()] = value.Trim();
                }
            }
        }
        catch
        {
            issues.Add(issueFactory.Create(
                runId,
                ProductSyncIssueSeverity.Warning,
                ProductSyncStage.Mapping,
                "invalid_option_type_map",
                "Merchello:OptionTypeMapJson could not be parsed and inference was used.",
                handle: handle,
                field: ShopifyCsvSchema.ExtendedOptionTypeMapJson));
        }

        return map;
    }

    private Product? ResolveVariantForRow(
        ProductRoot root,
        List<ProductOption> variantOptions,
        ProductSyncCsvRow row,
        Guid runId,
        string handle,
        List<ProductSyncIssue> issues)
    {
        if (root.Products.Count == 0)
        {
            return null;
        }

        if (variantOptions.Count == 0)
        {
            return root.Products.FirstOrDefault(x => x.Default) ?? root.Products.FirstOrDefault();
        }

        var optionValueIds = new List<Guid>();
        for (var optionIndex = 0; optionIndex < variantOptions.Count; optionIndex++)
        {
            var option = variantOptions[optionIndex];
            var valueColumn = $"Option{optionIndex + 1} Value";
            var valueName = Normalize(row[valueColumn]);

            if (string.IsNullOrWhiteSpace(valueName))
            {
                issues.Add(issueFactory.Create(
                    runId,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Mapping,
                    "missing_option_value",
                    $"{valueColumn} is required to resolve variant.",
                    row.RowNumber,
                    handle,
                    field: valueColumn));
                return null;
            }

            var optionValue = option.ProductOptionValues
                .FirstOrDefault(x => string.Equals(x.Name, valueName, StringComparison.OrdinalIgnoreCase));

            if (optionValue == null)
            {
                issues.Add(issueFactory.Create(
                    runId,
                    ProductSyncIssueSeverity.Error,
                    ProductSyncStage.Mapping,
                    "unknown_option_value",
                    $"Option value '{valueName}' was not found for option '{option.Name}'.",
                    row.RowNumber,
                    handle,
                    field: valueColumn));
                return null;
            }

            optionValueIds.Add(optionValue.Id);
        }

        var key = string.Join(",", optionValueIds);
        var variant = root.Products.FirstOrDefault(x => x.VariantOptionsKey == key);
        if (variant == null)
        {
            issues.Add(issueFactory.Create(
                runId,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Mapping,
                "variant_not_found",
                "Generated variant key did not match any variant.",
                row.RowNumber,
                handle));
        }

        return variant;
    }

    private int GetOrCreateMediaFolder(
        string name,
        int parentId,
        Dictionary<MediaFolderKey, int> folderCache)
    {
        var normalizedName = Normalize(name) ?? "Imported";
        var cacheKey = new MediaFolderKey(parentId, normalizedName.ToLowerInvariant());
        if (folderCache.TryGetValue(cacheKey, out var cachedId))
        {
            return cachedId;
        }

        const int pageSize = 500;
        long total;
        var pageIndex = 0L;

        do
        {
            var page = mediaService.GetPagedChildren(parentId, pageIndex, pageSize, out total)
                .Where(m => m.ContentType.Alias == FolderMediaTypeAlias);

            var existing = page.FirstOrDefault(m =>
                string.Equals(m.Name, normalizedName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                folderCache[cacheKey] = existing.Id;
                return existing.Id;
            }

            pageIndex++;
        } while (pageIndex * pageSize < total);

        var createdId = mediaService.CreateMediaWithIdentity(normalizedName, parentId, FolderMediaTypeAlias).Id;
        folderCache[cacheKey] = createdId;
        return createdId;
    }

    private readonly record struct MediaFolderKey(int ParentId, string NormalizedName);

    private async Task<Guid?> ImportImageAsync(
        Guid runId,
        string handle,
        int? rowNumber,
        string field,
        string imageUrl,
        int parentMediaId,
        bool continueOnImageFailure,
        List<ProductSyncIssue> issues,
        Dictionary<string, Guid?> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(imageUrl, out var cached))
        {
            return cached;
        }

        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(imageUrl, requireHttps: false, out var safeUri, out var validationError))
        {
            var severity = continueOnImageFailure ? ProductSyncIssueSeverity.Warning : ProductSyncIssueSeverity.Error;
            issues.Add(issueFactory.Create(
                runId,
                severity,
                ProductSyncStage.Images,
                "invalid_image_url",
                $"Image URL '{imageUrl}' was rejected: {validationError}",
                rowNumber,
                handle,
                field: field));
            cache[imageUrl] = null;
            return null;
        }

        if (safeUri == null)
        {
            var severity = continueOnImageFailure ? ProductSyncIssueSeverity.Warning : ProductSyncIssueSeverity.Error;
            issues.Add(issueFactory.Create(
                runId,
                severity,
                ProductSyncStage.Images,
                "invalid_image_url",
                $"Image URL '{imageUrl}' was rejected.",
                rowNumber,
                handle,
                field: field));
            cache[imageUrl] = null;
            return null;
        }

        try
        {
            var maxImageBytes = Math.Max(1024, _settings.MaxImageBytes);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _settings.ImageDownloadTimeoutSeconds)));
            var token = timeoutCts.Token;

            var client = httpClientFactory.CreateClient(nameof(ProductSyncService));
            using var response = await SendImageRequestFollowingRedirectsAsync(client, safeUri, token);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode} when downloading image.");
            }

            var finalRequestUri = response.RequestMessage?.RequestUri ?? safeUri;
            if (!UrlSecurityValidator.TryValidatePublicHttpUrl(finalRequestUri.ToString(), requireHttps: false, out var finalSafeUri, out var finalValidationError) ||
                finalSafeUri == null)
            {
                throw new InvalidOperationException($"Final image URL '{finalRequestUri}' was rejected: {finalValidationError}");
            }

            var resolvedFinalUri = finalSafeUri;

            var mediaType = Normalize(response.Content.Headers.ContentType?.MediaType);
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Downloaded content type '{mediaType}' is not an image.");
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > maxImageBytes)
            {
                throw new InvalidOperationException(
                    $"Image exceeded max size ({contentLength.Value} bytes > {maxImageBytes} bytes).");
            }

            await using var sourceStream = await response.Content.ReadAsStreamAsync(token);
            var bytes = await ReadStreamWithLimitAsync(sourceStream, maxImageBytes, token);
            if (bytes == null)
            {
                throw new InvalidOperationException($"Image exceeded max size ({maxImageBytes} bytes).");
            }

            if (!TryDetectImageFileExtension(bytes, out var detectedFileExtension))
            {
                throw new InvalidOperationException("Downloaded content is not a supported image format.");
            }

            var fileName = BuildImageFileName(resolvedFinalUri, detectedFileExtension);
            var mediaName = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrWhiteSpace(mediaName))
            {
                mediaName = $"imported-image-{DateTime.UtcNow:yyyyMMddHHmmss}";
            }

            var media = mediaService.CreateMedia(
                mediaName,
                parentMediaId,
                ImageMediaTypeAlias);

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

            mediaService.Save(media);
            cache[imageUrl] = media.Key;
            return media.Key;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var severity = continueOnImageFailure ? ProductSyncIssueSeverity.Warning : ProductSyncIssueSeverity.Error;
            issues.Add(issueFactory.Create(
                runId,
                severity,
                ProductSyncStage.Images,
                "image_import_failed",
                $"Failed to import image '{imageUrl}': {ex.Message}",
                rowNumber,
                handle,
                field: field));
            cache[imageUrl] = null;
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendImageRequestFollowingRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        CancellationToken cancellationToken)
    {
        var maxRedirects = Math.Max(0, _settings.MaxImageRedirects);
        var visitedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            initialUri.AbsoluteUri
        };

        var currentUri = initialUri;
        for (var redirectCount = 0; ; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirectStatusCode(response.StatusCode))
            {
                return response;
            }

            if (redirectCount >= maxRedirects)
            {
                response.Dispose();
                throw new InvalidOperationException($"Image download exceeded max redirects ({maxRedirects}).");
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location == null)
            {
                throw new InvalidOperationException("Image redirect response did not include a Location header.");
            }

            var redirectedUri = location.IsAbsoluteUri
                ? location
                : new Uri(currentUri, location);

            if (!UrlSecurityValidator.TryValidatePublicHttpUrl(redirectedUri.ToString(), requireHttps: false, out var safeRedirectUri, out var redirectValidationError) ||
                safeRedirectUri == null)
            {
                throw new InvalidOperationException(
                    $"Image redirect URL '{redirectedUri}' was rejected: {redirectValidationError}");
            }

            if (!visitedUris.Add(safeRedirectUri.AbsoluteUri))
            {
                throw new InvalidOperationException("Image download encountered a redirect loop.");
            }

            currentUri = safeRedirectUri;
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool TryDetectImageFileExtension(byte[] bytes, out string extension)
    {
        extension = ".jpg";
        if (bytes.Length >= 3 &&
            bytes[0] == 0xFF &&
            bytes[1] == 0xD8 &&
            bytes[2] == 0xFF)
        {
            extension = ".jpg";
            return true;
        }

        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 &&
            bytes[1] == 0x50 &&
            bytes[2] == 0x4E &&
            bytes[3] == 0x47 &&
            bytes[4] == 0x0D &&
            bytes[5] == 0x0A &&
            bytes[6] == 0x1A &&
            bytes[7] == 0x0A)
        {
            extension = ".png";
            return true;
        }

        if (bytes.Length >= 6 &&
            bytes[0] == 0x47 &&
            bytes[1] == 0x49 &&
            bytes[2] == 0x46 &&
            bytes[3] == 0x38 &&
            (bytes[4] == 0x37 || bytes[4] == 0x39) &&
            bytes[5] == 0x61)
        {
            extension = ".gif";
            return true;
        }

        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 &&
            bytes[1] == 0x49 &&
            bytes[2] == 0x46 &&
            bytes[3] == 0x46 &&
            bytes[8] == 0x57 &&
            bytes[9] == 0x45 &&
            bytes[10] == 0x42 &&
            bytes[11] == 0x50)
        {
            extension = ".webp";
            return true;
        }

        if (bytes.Length >= 2 &&
            bytes[0] == 0x42 &&
            bytes[1] == 0x4D)
        {
            extension = ".bmp";
            return true;
        }

        if (bytes.Length >= 4 &&
            ((bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00) ||
             (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A)))
        {
            extension = ".tif";
            return true;
        }

        if (bytes.Length >= 12 &&
            bytes[4] == 0x66 &&
            bytes[5] == 0x74 &&
            bytes[6] == 0x79 &&
            bytes[7] == 0x70 &&
            bytes[8] == 0x61 &&
            bytes[9] == 0x76 &&
            bytes[10] == 0x69 &&
            bytes[11] == 0x66)
        {
            extension = ".avif";
            return true;
        }

        return false;
    }

    private async Task<byte[]?> ReadStreamWithLimitAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        await using var memory = new MemoryStream();
        var buffer = new byte[81920];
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

            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return memory.ToArray();
    }

    private async Task ApplyRootExtendedDataAsync(
        Guid productRootId,
        ProductSyncProfile profile,
        Dictionary<string, object>? rootExtendedData,
        string handle,
        string? vendor,
        string? tags,
        string? type,
        string? productCategory,
        string? collection,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var root = await db.RootProducts.FirstOrDefaultAsync(x => x.Id == productRootId, cancellationToken);
            if (root == null)
            {
                return false;
            }

            if (profile == ProductSyncProfile.MerchelloExtended && rootExtendedData is { Count: > 0 })
            {
                foreach (var kvp in rootExtendedData)
                {
                    root.ExtendedData[kvp.Key] = kvp.Value;
                }
            }

            root.ExtendedData[ShopifyHandleKey] = handle;
            root.ExtendedData[ShopifyVendorKey] = vendor ?? string.Empty;
            root.ExtendedData[ShopifyTagsKey] = tags ?? string.Empty;
            root.ExtendedData[ShopifyTypeKey] = type ?? string.Empty;
            root.ExtendedData[ShopifyProductCategoryKey] = productCategory ?? string.Empty;
            root.ExtendedData[ShopifyCollectionKey] = collection ?? string.Empty;

            db.Entry(root).Property(x => x.ExtendedData).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private string? ResolveImageReference(
        string? imageReference,
        Dictionary<string, string?> exportImageCache,
        string? storeWebsiteUrl)
    {
        if (string.IsNullOrWhiteSpace(imageReference))
        {
            return null;
        }

        var value = imageReference.Trim();
        if (exportImageCache.TryGetValue(value, out var cachedUrl))
        {
            return cachedUrl;
        }

        var resolved = ResolveImageReferenceCore(value, storeWebsiteUrl);
        exportImageCache[value] = resolved;
        return resolved;
    }

    private string? ResolveImageReferenceCore(string value, string? storeWebsiteUrl)
    {
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        if (!Guid.TryParse(value, out var mediaKey))
        {
            return value.StartsWith('/') ? BuildAbsoluteUrl(value, storeWebsiteUrl) : value;
        }

        var media = mediaService.GetById(mediaKey);
        if (media == null)
        {
            return null;
        }

        if (!mediaUrlGenerators.TryGetMediaPath(
                media.ContentType.Alias,
                media.GetValue<string>(ImagePropertyAlias),
                out var mediaPath))
        {
            return null;
        }

        return BuildAbsoluteUrl(mediaPath, storeWebsiteUrl);
    }

    private static string? BuildAbsoluteUrl(string? pathOrUrl, string? websiteUrl)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl))
        {
            return null;
        }

        var trimmed = pathOrUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            return absolute.ToString();
        }

        if (string.IsNullOrWhiteSpace(websiteUrl) ||
            !Uri.TryCreate(websiteUrl, UriKind.Absolute, out _))
        {
            return pathOrUrl;
        }

        // Umbraco media paths (/media/...) are host-rooted; storefront paths preserve store path prefixes (e.g. /eu).
        return trimmed.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            ? StoreUrlHelper.BuildOriginRootUrl(websiteUrl, trimmed)
            : StoreUrlHelper.BuildStorefrontUrl(websiteUrl, trimmed);
    }

    private async Task<string?> ResolveStoreWebsiteUrlAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            try
            {
                var runtimeUrl = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store?.WebsiteUrl;
                if (!string.IsNullOrWhiteSpace(runtimeUrl))
                {
                    return runtimeUrl;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to resolve runtime Store WebsiteUrl in ProductSyncService; falling back to appsettings.");
            }
        }

        return _storeWebsiteUrl;
    }

    private static string ReadExtendedString(Dictionary<string, object>? data, string key)
    {
        if (data == null || !data.TryGetValue(key, out var value))
        {
            return string.Empty;
        }

        return value.UnwrapJsonElement()?.ToString() ?? string.Empty;
    }

    private static List<Guid> ParseVariantOptionsKey(string? variantOptionsKey)
    {
        if (string.IsNullOrWhiteSpace(variantOptionsKey))
        {
            return [];
        }

        return variantOptionsKey
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty)
            .Where(x => x != Guid.Empty)
            .ToList();
    }

    private static string InferOptionTypeAlias(string? optionName)
    {
        var normalized = Normalize(optionName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "dropdown";
        }

        if (normalized.Contains("color", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("colour", StringComparison.OrdinalIgnoreCase))
        {
            return "colour";
        }

        if (normalized.Contains("size", StringComparison.OrdinalIgnoreCase))
        {
            return "size";
        }

        if (normalized.Contains("material", StringComparison.OrdinalIgnoreCase))
        {
            return "material";
        }

        if (normalized.Contains("pattern", StringComparison.OrdinalIgnoreCase))
        {
            return "pattern";
        }

        return normalized.ToLowerInvariant().Replace(" ", "-");
    }

    private static decimal? ParseDecimal(string? value)
    {
        var normalized = Normalize(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool ParsePublished(string? value, bool fallback)
    {
        var normalized = Normalize(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return fallback;
        }

        if (normalized.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalized.Equals("FALSE", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("0", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return bool.TryParse(normalized, out var parsed)
            ? parsed
            : fallback;
    }

    internal static bool HasVariantRowData(ProductSyncCsvRow row)
    {
        return !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Option1Value])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Option2Value])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Option3Value])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantSku])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantPrice])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantCompareAtPrice])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.CostPerItem])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantBarcode])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.Published])) ||
               !string.IsNullOrWhiteSpace(Normalize(row[ShopifyCsvSchema.VariantImage]));
    }

    private static string FormatDecimal(decimal value)
        => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ResolveRequiredTitle(string? resolvedTitle, string handle)
    {
        if (resolvedTitle is null)
        {
            return handle;
        }

        return string.IsNullOrWhiteSpace(resolvedTitle) ? handle : resolvedTitle;
    }

    private ProductSyncImportRunOptions DeserializeImportOptions(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
        {
            return new ProductSyncImportRunOptions();
        }

        try
        {
            return JsonSerializer.Deserialize<ProductSyncImportRunOptions>(optionsJson, JsonOptions) ??
                   new ProductSyncImportRunOptions();
        }
        catch
        {
            return new ProductSyncImportRunOptions();
        }
    }

    private static string BuildImageFileName(Uri safeUri, string fileExtension)
    {
        var fileName = Path.GetFileName(safeUri.LocalPath);
        fileName = string.IsNullOrWhiteSpace(fileName)
            ? $"image-{DateTime.UtcNow:yyyyMMddHHmmss}"
            : fileName;

        var safeBaseName = SanitizeFileName(Path.GetFileNameWithoutExtension(fileName));
        if (string.IsNullOrWhiteSpace(safeBaseName))
        {
            safeBaseName = $"image-{DateTime.UtcNow:yyyyMMddHHmmss}";
        }

        var extension = Normalize(fileExtension) ?? ".jpg";
        if (!extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        return $"{safeBaseName}{extension.ToLowerInvariant()}";
    }

    private static string SanitizeFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(fileName.Length);
        foreach (var c in fileName)
        {
            builder.Append(invalid.Contains(c) ? '_' : c);
        }

        var sanitized = builder.ToString();
        return sanitized.Length > 180 ? sanitized[..180] : sanitized;
    }

    private static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(x => x.Name, x => ConvertJsonElement(x.Value) ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            JsonValueKind.Array => element.EnumerateArray()
                .Select(ConvertJsonElement)
                .ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var longValue)
                ? longValue
                : element.TryGetDecimal(out var decimalValue)
                    ? decimalValue
                    : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText()
        };
    }

    private static List<SaveProductOptionDto> MapAddonOptionsForExport(ProductRoot root)
    {
        return root.ProductOptions
            .Where(x => !x.IsVariant)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .Select(option => new SaveProductOptionDto
            {
                Name = option.Name ?? string.Empty,
                Alias = option.Alias,
                SortOrder = option.SortOrder,
                OptionTypeAlias = option.OptionTypeAlias,
                OptionUiAlias = option.OptionUiAlias,
                IsVariant = false,
                IsMultiSelect = option.IsMultiSelect,
                IsRequired = option.IsRequired,
                Values = option.ProductOptionValues
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.Name)
                    .Select(value => new SaveOptionValueDto
                    {
                        Name = value.Name ?? string.Empty,
                        FullName = value.FullName,
                        SortOrder = value.SortOrder,
                        HexValue = value.HexValue,
                        MediaKey = value.MediaKey,
                        PriceAdjustment = value.PriceAdjustment,
                        CostAdjustment = value.CostAdjustment,
                        SkuSuffix = value.SkuSuffix,
                        WeightKg = value.WeightKg
                    })
                    .ToList()
            })
            .ToList();
    }

    private void EnsureCsvSize(Stream csvStream, string fileName)
    {
        if (!csvStream.CanSeek)
        {
            return;
        }

        if (csvStream.Length <= _settings.MaxCsvBytes)
        {
            return;
        }

        throw new InvalidOperationException(
            $"CSV '{fileName}' exceeded the maximum allowed size of {_settings.MaxCsvBytes} bytes.");
    }

    private static async Task<MemoryStream> BufferStreamWithLimitAsync(
        Stream source,
        int maxBytes,
        string fileName,
        CancellationToken cancellationToken)
    {
        var memory = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            long totalRead = 0;

            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new InvalidOperationException(
                        $"CSV '{fileName}' exceeded the maximum allowed size of {maxBytes} bytes.");
                }

                await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            memory.Position = 0;
            return memory;
        }
        catch
        {
            await memory.DisposeAsync();
            throw;
        }
    }

    private sealed class BoundedCsvReadStream(Stream inner, int maxBytes, string fileName) : Stream
    {
        private long _totalBytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            AccountBytes(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            AccountBytes(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            AccountBytes(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void AccountBytes(int bytesRead)
        {
            if (bytesRead <= 0)
            {
                return;
            }

            _totalBytesRead += bytesRead;
            if (_totalBytesRead > maxBytes)
            {
                throw new InvalidOperationException(
                    $"CSV '{fileName}' exceeded the maximum allowed size of {maxBytes} bytes.");
            }
        }
    }

    private static ProductSyncRunDto MapRun(ProductSyncRun run)
    {
        var (label, cssClass) = run.Status switch
        {
            ProductSyncRunStatus.Queued => ("Queued", "default"),
            ProductSyncRunStatus.Running => ("Running", "warning"),
            ProductSyncRunStatus.Completed => ("Completed", "positive"),
            ProductSyncRunStatus.Failed => ("Failed", "danger"),
            _ => (run.Status.ToString(), "default")
        };

        return new ProductSyncRunDto
        {
            Id = run.Id,
            StoreId = run.StoreId,
            Direction = run.Direction,
            Profile = run.Profile,
            Status = run.Status,
            StatusLabel = label,
            StatusCssClass = cssClass,
            RequestedByUserId = run.RequestedByUserId,
            RequestedByUserName = run.RequestedByUserName,
            InputFileName = run.InputFileName,
            OutputFileName = run.OutputFileName,
            ItemsProcessed = run.ItemsProcessed,
            ItemsSucceeded = run.ItemsSucceeded,
            ItemsFailed = run.ItemsFailed,
            WarningCount = run.WarningCount,
            ErrorCount = run.ErrorCount,
            StartedAtUtc = run.StartedAtUtc,
            CompletedAtUtc = run.CompletedAtUtc,
            DateCreatedUtc = run.DateCreatedUtc,
            ErrorMessage = run.ErrorMessage
        };
    }

    private static ProductSyncIssueDto MapIssue(ProductSyncIssue issue)
    {
        return new ProductSyncIssueDto
        {
            Id = issue.Id,
            RunId = issue.RunId,
            Severity = issue.Severity,
            Stage = issue.Stage,
            Code = issue.Code,
            Message = issue.Message,
            RowNumber = issue.RowNumber,
            Handle = issue.Handle,
            Sku = issue.Sku,
            Field = issue.Field,
            DateCreatedUtc = issue.DateCreatedUtc
        };
    }

    private async Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(Guid? runStoreId, CancellationToken cancellationToken)
    {
        if (multiStoreService == null)
        {
            return null;
        }

        Guid? targetStoreId = runStoreId;
        if (!targetStoreId.HasValue || targetStoreId.Value == Guid.Empty)
        {
            if (storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty)
            {
                targetStoreId = storeContext.CurrentStoreId;
            }
            else if (storeContext == null || storeContext.IsDefaultStore)
            {
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                targetStoreId = defaultStore?.Id;
            }
        }

        if (!targetStoreId.HasValue || targetStoreId.Value == Guid.Empty)
        {
            return null;
        }

        return await multiStoreService.GetAllowedProductRootIdsAsync(targetStoreId.Value, cancellationToken);
    }
}
