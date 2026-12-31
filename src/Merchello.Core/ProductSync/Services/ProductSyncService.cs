using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ganss.Xss;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Processors;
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
using Merchello.Core.Shared.Services;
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

public partial class ProductSyncService(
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

    /// <summary>
    /// The columns this importer reads, by the field names of the shared import readers. It ignores the others.
    /// </summary>
    private static readonly Dictionary<string, string> ColumnByField = new()
    {
        ["Handle"] = ShopifyCsvSchema.Handle,
        ["Title"] = ShopifyCsvSchema.Title,
        ["BodyHtml"] = ShopifyCsvSchema.BodyHtml,
        ["Vendor"] = ShopifyCsvSchema.Vendor,
        ["ProductCategory"] = ShopifyCsvSchema.ProductCategory,
        ["Type"] = ShopifyCsvSchema.Type,
        ["Tags"] = ShopifyCsvSchema.Tags,
        ["Published"] = ShopifyCsvSchema.Published,
        ["Option1Name"] = ShopifyCsvSchema.Option1Name,
        ["Option1Value"] = ShopifyCsvSchema.Option1Value,
        ["Option2Name"] = ShopifyCsvSchema.Option2Name,
        ["Option2Value"] = ShopifyCsvSchema.Option2Value,
        ["Option3Name"] = ShopifyCsvSchema.Option3Name,
        ["Option3Value"] = ShopifyCsvSchema.Option3Value,
        ["VariantSku"] = ShopifyCsvSchema.VariantSku,
        ["VariantPrice"] = ShopifyCsvSchema.VariantPrice,
        ["VariantCompareAtPrice"] = ShopifyCsvSchema.VariantCompareAtPrice,
        ["VariantBarcode"] = ShopifyCsvSchema.VariantBarcode,
        ["VariantImage"] = ShopifyCsvSchema.VariantImage,
        ["VariantTaxCode"] = ShopifyCsvSchema.VariantTaxCode,
        ["CostPerItem"] = ShopifyCsvSchema.CostPerItem,
        ["ImageSrc"] = ShopifyCsvSchema.ImageSrc,
        ["ImagePosition"] = ShopifyCsvSchema.ImagePosition
    };

    // The same column can be called "Variant Barcodes", with a list in each cell
    private static readonly Dictionary<string, string> ColumnByFieldWithBarcodes = new(ColumnByField)
    {
        ["VariantBarcode"] = ShopifyCsvSchema.VariantBarcodes
    };

    // Leaves out something the row asks for, so the handle counts as failed
    private static readonly HashSet<string> FailingProblems = ["variant_not_matched", "product_option_not_added"];

    private readonly ProductSyncSettings _settings = options.Value;
    private readonly string? _storeWebsiteUrl = merchelloOptions.Value.Store?.WebsiteUrl;

    /// <summary>
    /// How often a run shows that it is alive. Tests shorten it.
    /// </summary>
    internal TimeSpan HeartbeatInterval { get; init; } = DataSyncRunHeartbeat.DefaultInterval;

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
                await SyncImportClaim.LockAsync(db, cancellationToken);

                var queuedRuns = await db.ProductSyncRuns
                    .AsNoTracking()
                    .Where(x => x.Status == ProductSyncRunStatus.Queued)
                    .OrderBy(x => x.DateCreatedUtc)
                    .Select(x => new { x.Id, x.Direction })
                    .ToListAsync(cancellationToken);
                if (queuedRuns.Count == 0)
                {
                    return (Guid?)null;
                }

                var importBlocker = await SyncImportClaim.FindImportBlockerAsync(db, cancellationToken);
                foreach (var queuedRun in queuedRuns.Where(x => x.Direction == ProductSyncDirection.Export || importBlocker == null))
                {
                    // CompletedAtUtc is the first sign of life. See DataSyncRunHeartbeat.
                    var startedAtUtc = DateTime.UtcNow;
                    var affectedRows = await db.ProductSyncRuns
                        .Where(x => x.Id == queuedRun.Id && x.Status == ProductSyncRunStatus.Queued)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.Status, ProductSyncRunStatus.Running)
                            .SetProperty(x => x.StartedAtUtc, startedAtUtc)
                            .SetProperty(x => x.CompletedAtUtc, _ => DateTime.UtcNow)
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

        // From here the run must always reach an end state: while it is running, no other import can start.
        var runId = claimedRunId.Value;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var heartbeat = new ProductSyncRunHeartbeat(efCoreScopeProvider, runId, HeartbeatInterval, runCts, logger);
        try
        {
            await ExecuteClaimedRunAsync(runId, heartbeat, runCts.Token);
        }
        catch (Exception) when (heartbeat.IsLost)
        {
            logger.LogWarning("Product sync run {RunId} stopped here, because another server had ended it.", runId);
        }
        catch (Exception ex) when (DatabaseCancellation.IsCausedBy(ex, cancellationToken))
        {
            logger.LogWarning("Product sync run {RunId} was cancelled during shutdown; transitioning to Failed.", runId);
            await EndFailedRunAsync(runId, "run_cancelled", "Product sync run was interrupted by host shutdown.");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Product sync run {RunId} failed unexpectedly.", runId);
            await EndFailedRunAsync(runId, "unexpected_error", ex.Message);
        }

        return true;
    }

    private async Task ExecuteClaimedRunAsync(Guid runId, ProductSyncRunHeartbeat heartbeat, CancellationToken ct)
    {
        ProductSyncRun? run;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            run = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductSyncRuns
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == runId, ct));
            scope.Complete();
        }

        if (run == null)
        {
            return;
        }

        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(run.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

        if (run.Direction == ProductSyncDirection.Import)
        {
            var importResult = await ProcessImportRunAsync(run, heartbeat, ct);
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
                ct);
            return;
        }

        var exportResult = await ProcessExportRunAsync(run, ct);
        var isSaved = false;
        try
        {
            isSaved = await CompleteRunAsync(
                run.Id,
                exportResult.Success,
                exportResult.ErrorMessage,
                exportResult.ItemsProcessed,
                exportResult.ItemsSucceeded,
                exportResult.ItemsFailed,
                exportResult.Issues,
                exportResult.OutputFileName,
                exportResult.OutputFilePath,
                ct);
        }
        finally
        {
            if (!isSaved)
            {
                // Nothing points at the file, so nobody would ever delete it
                await artifactService.DeleteIfExistsAsync(exportResult.OutputFilePath, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Ends a run that stopped, also while the site is stopping. If even this cannot be written, the missing signs of life
    /// end the run later.
    /// </summary>
    private async Task EndFailedRunAsync(Guid runId, string code, string message)
    {
        try
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => CompleteRunAsync(
                    runId,
                    success: false,
                    errorMessage: message,
                    itemsProcessed: 0,
                    itemsSucceeded: 0,
                    itemsFailed: 1,
                    [issueFactory.Create(runId, ProductSyncIssueSeverity.Error, ProductSyncStage.System, code, message)],
                    outputFileName: null,
                    outputFilePath: null,
                    CancellationToken.None),
                logger,
                "product sync run end",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record that product sync run {RunId} ended. It is marked as failed later.", runId);
        }
    }

    /// <summary>
    /// A run that an older version started shows no signs of life, so it gets longer.
    /// </summary>
    private const int MinUnmonitoredRunTimeoutMinutes = 120;

    [CrossStoreQuery("A dead run of any store blocks the imports of every store. Only a count reaches the caller.")]
    public async Task<int> RecoverStaleRunsAsync(
        bool recoverAllRunning = false,
        CancellationToken cancellationToken = default)
    {
        // The database's own time is used throughout, so servers with different clocks agree.
        var timeoutMinutes = Math.Max(5, _settings.StaleRunTimeoutMinutes);
        var unmonitoredTimeoutMinutes = Math.Max(MinUnmonitoredRunTimeoutMinutes, timeoutMinutes);
        IQueryable<ProductSyncRun> StaleRuns(MerchelloDbContext db) => db.ProductSyncRuns
            .Where(x => x.Status == ProductSyncRunStatus.Running &&
                        (recoverAllRunning ||
                         (x.CompletedAtUtc != null
                             ? x.CompletedAtUtc < DateTime.UtcNow.AddMinutes(-timeoutMinutes)
                             : (x.StartedAtUtc ?? x.DateCreatedUtc) < DateTime.UtcNow.AddMinutes(-unmonitoredTimeoutMinutes))));

        List<(Guid Id, ProductSyncDirection Direction)> staleRuns;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            staleRuns = await readScope.ExecuteWithContextAsync(db =>
                StaleRuns(db).Select(x => new ValueTuple<Guid, ProductSyncDirection>(x.Id, x.Direction)).ToListAsync(cancellationToken));
            readScope.Complete();
        }

        var recovered = 0;
        foreach (var (runId, direction) in staleRuns)
        {
            var message = direction == ProductSyncDirection.Import
                ? "The import was interrupted because the server that ran it stopped. What was imported until then is saved. Import the file again to add the rest."
                : "The export was interrupted because the server that ran it stopped. No file was created. Start the export again.";
            using var scope = efCoreScopeProvider.CreateScope();
            var isEnded = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Asks again in the same statement: the run may have shown a sign of life or ended since.
                var ended = await StaleRuns(db)
                    .Where(x => x.Id == runId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, ProductSyncRunStatus.Failed)
                        .SetProperty(x => x.CompletedAtUtc, _ => DateTime.UtcNow)
                        .SetProperty(x => x.ErrorMessage, message)
                        .SetProperty(x => x.ErrorCount, x => x.ErrorCount < 1 ? 1 : x.ErrorCount)
                        .SetProperty(x => x.ItemsFailed, x => x.ItemsFailed < 1 ? 1 : x.ItemsFailed), cancellationToken);
                if (ended == 0)
                {
                    return false;
                }

                db.ProductSyncIssues.Add(issueFactory.Create(
                    runId, ProductSyncIssueSeverity.Error, ProductSyncStage.System, "run_interrupted", message));
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();

            if (isEnded)
            {
                recovered++;
                logger.LogWarning("Product sync run {RunId} showed no sign of life and was marked as failed.", runId);
            }
        }

        return recovered;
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
        ProductSyncRunHeartbeat heartbeat,
        CancellationToken cancellationToken)
    {
        var issues = new List<ProductSyncIssue>();
        var itemsProcessed = 0;
        var succeededHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                .GroupBy(x => DataSyncCellEscaping.Unescape(Normalize(x[ShopifyCsvSchema.Handle])!), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var state = await LoadImportStateAsync(run, importOptions, rowsByHandle.Select(x => x.Key), issues, cancellationToken);

            foreach (var handleRows in rowsByHandle)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await heartbeat.EnsureStillRunningAsync(cancellationToken);

                var handle = handleRows.Key;
                itemsProcessed++;

                try
                {
                    var imported = await ImportHandleAsync(
                        state,
                        handle,
                        handleRows.OrderBy(x => x.RowNumber).Select(ToMappedRow).ToList(),
                        cancellationToken);

                    if (imported)
                    {
                        succeededHandles.Add(handle);
                    }
                }
                catch (Exception ex) when (DatabaseCancellation.IsCausedBy(ex, cancellationToken))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AddUnexpectedFailure(handle, ex);
                }
            }

            // The new products can need a SKU that a waiting variant gives up, and the other way round
            await SaveWaitingVariantsAsync(state, canWait: state.HandlesWaitingForSku.Count > 0);
            foreach (var (handle, rows) in state.HandlesWaitingForSku.ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await heartbeat.EnsureStillRunningAsync(cancellationToken);
                try
                {
                    if (await ImportHandleAsync(state, handle, rows, cancellationToken, canWait: false))
                    {
                        succeededHandles.Add(handle);
                    }
                }
                catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, cancellationToken))
                {
                    AddUnexpectedFailure(handle, ex);
                }
            }

            await SaveWaitingVariantsAsync(state, canWait: false);
        }

        var itemsSucceeded = succeededHandles.Count;
        var itemsFailed = itemsProcessed - itemsSucceeded;

        return (itemsFailed == 0, itemsFailed == 0 ? null : "One or more handles failed to import.", itemsProcessed, itemsSucceeded, itemsFailed, issues);

        async Task SaveWaitingVariantsAsync(ImportState state, bool canWait)
        {
            var waiting = SkuMoveOrder.Sort(state.VariantsWaitingForSku, w => w.Variant.Sku, w => w.Fields.Sku);
            state.VariantsWaitingForSku.Clear();
            foreach (var (handle, rootId, variant, fields, rowNumber) in waiting)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await heartbeat.EnsureStillRunningAsync(cancellationToken);
                try
                {
                    if (!await SaveVariantAsync(state, handle, rootId, variant, fields, rowNumber, cancellationToken, canWait))
                    {
                        succeededHandles.Remove(handle);
                    }
                }
                catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, cancellationToken))
                {
                    succeededHandles.Remove(handle);
                    AddUnexpectedFailure(handle, ex);
                }
            }
        }

        void AddUnexpectedFailure(string handle, Exception ex)
        {
            logger.LogError(ex, "Import failed for handle {Handle} in run {RunId}.", handle, run.Id);
            issues.Add(issueFactory.Create(
                run.Id,
                ProductSyncIssueSeverity.Error,
                ProductSyncStage.Import,
                "handle_import_failed",
                ex.Message,
                handle: handle));
        }
    }

    private async Task<ImportState> LoadImportStateAsync(
        ProductSyncRun run,
        ProductSyncImportRunOptions importOptions,
        IEnumerable<string> handles,
        List<ProductSyncIssue> issues,
        CancellationToken cancellationToken)
    {
        var productTypes = await productTypeService.GetProductTypes(cancellationToken);
        var taxGroups = await taxService.GetTaxGroups(cancellationToken);
        var storeWebsiteUrl = await ResolveStoreWebsiteUrlAsync(cancellationToken);
        var imageUrlCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        return new ImportState
        {
            Run = run,
            Options = importOptions,
            Issues = issues,
            Handles = handles.ToHashSet(StringComparer.OrdinalIgnoreCase),
            ProductTypeByName = productTypes
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
            TaxGroupByName = taxGroups
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
            NameTies = new ProductNameTies(taxGroups.Select(x => x.Name), productTypes.Select(x => x.Name), []),
            AllowedProductRootIds = await ResolveAllowedProductRootIdsAsync(run.StoreId, cancellationToken),
            ProductsWithoutUrl = (await LoadProductsWithoutUrlAsync(allowedRootIds: null, cancellationToken))
                .ToLookup(x => x.Handle, x => (x.Id, x.Name), StringComparer.OrdinalIgnoreCase),
            ReaderSettings = new ProductImportSettings
            {
                // There is no step where a person confirms what a file clears, so nothing is ever cleared or removed. The
                // plan of each product only collects what was asked, to tell what was kept.
                Options = new DataSyncImportOptionsDto
                {
                    UpdateMode = DataSyncUpdateMode.PatchNonEmpty,
                    TaxPriceMode = DataSyncTaxPriceMode.NetExcludingTax
                },
                Plan = new DataSyncImportPlan(),
                TaxGroups = taxGroups,
                CollectionNames = [],
                AllowedWarehouseIds = null,
                OnHandAtStart = new Dictionary<(Guid, Guid), int>(),
                MarketPriceColumns = [],
                MarketPrices = new Dictionary<(Guid, Guid), Markets.Models.PriceListEntry>(),
                ImageUrl = image => ResolveImageReference(image, imageUrlCache, storeWebsiteUrl),
                IsImportedImage = IsImportedImage,
                PriceConversion = _ => null,
                Round = (price, _) => price,
                NormalizeOptionValue = null,
                TruncatesText = false,
                IsOwnFile = false,
                IsPartialFile = false
            }
        };
    }

    /// <summary>
    /// Gives a row to the shared import readers, without the columns that this importer ignores.
    /// </summary>
    private static DataSyncMappedRow ToMappedRow(ProductSyncCsvRow row)
    {
        var columns = Normalize(row[ShopifyCsvSchema.VariantBarcode]) == null && row.Values.ContainsKey(ShopifyCsvSchema.VariantBarcodes)
            ? ColumnByFieldWithBarcodes
            : ColumnByField;
        var values = columns.Values
            .Append(ShopifyCsvSchema.ExtendedAddonOptionsJson)
            .Append(ShopifyCsvSchema.ExtendedOptionTypeMapJson)
            .Append(ShopifyCsvSchema.ExtendedRootExtendedDataJson)
            .Append(ShopifyCsvSchema.ExtendedVariantExtendedDataJson)
            .Append(ShopifyCsvSchema.Collection)
            .Concat(ProductExportCells.ProductSyncHeaders)
            .Where(row.Values.ContainsKey)
            .ToDictionary(column => column, column => row[column]);
        return new DataSyncMappedRow(new DataSyncTableRow(row.RowNumber, values), columns);
    }

    private async Task<bool> ImportHandleAsync(
        ImportState state,
        string handle,
        List<DataSyncMappedRow> rows,
        CancellationToken cancellationToken,
        bool canWait = true)
    {
        var (isResolved, existingRootId, isMatchedBySku) = await FindExistingRootAsync(state, handle, rows, canWait, cancellationToken);
        if (!isResolved)
        {
            return false;
        }

        if (rows.FirstOrDefault(x => x.GetFromColumn(ShopifyCsvSchema.Collection) != null) is { } collectionRow)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Mapping, "collection_ignored",
                "Collection data is ignored in this import profile.", collectionRow.RowNumber, ShopifyCsvSchema.Collection);
        }

        if (rows.Any(x => x.GetFromColumn(ShopifyCsvSchema.ExtendedVariantExtendedDataJson) != null))
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Mapping, "variant_extended_data_ignored",
                "Merchello:VariantExtendedDataJson is not supported by the current variant model and was ignored.",
                field: ShopifyCsvSchema.ExtendedVariantExtendedDataJson);
        }

        return existingRootId.HasValue
            ? await UpdateProductAsync(state, handle, existingRootId.Value, isMatchedBySku, rows, cancellationToken)
            : await CreateProductAsync(state, handle, rows, cancellationToken);
    }

    /// <param name="canWait">Tries again after the last product when the SKU is of a product that the file can give another one.</param>
    private async Task<(bool IsResolved, Guid? RootId, bool IsMatchedBySku)> FindExistingRootAsync(
        ImportState state,
        string handle,
        List<DataSyncMappedRow> rows,
        bool canWait,
        CancellationToken cancellationToken)
    {
        var allowedRootIds = state.AllowedProductRootIds;
        var handleRootIds = await FindRootIdsByHandleAsync(handle, cancellationToken);
        if (handleRootIds.Count == 0)
        {
            var titles = rows.Select(x => x.Get("Title")).OfType<string>().ToList();
            handleRootIds = state.ProductsWithoutUrl[handle.Trim()]
                .Where(x => titles.Count == 0 || titles.Any(title => DataSyncCellComparer.SameText(title, x.Name)))
                .Select(x => x.Id)
                .ToList();
        }

        var ownRootIds = handleRootIds.Where(id => allowedRootIds?.Contains(id) != false).ToList();
        if (ownRootIds.Count == 0 && handleRootIds.Count > 0)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Matching, "cross_store_handle_conflict",
                $"Handle '{handle}' already belongs to another store and cannot be modified from this store.");
            return default;
        }

        if (ownRootIds.Count > 1)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Matching, "ambiguous_handle_match",
                $"{ownRootIds.Count} products have the handle '{handle}', so the file does not say which one it means. Give each its own URL and import the file again.");
            return default;
        }

        var rowSkus = rows.Select(x => x.Get("VariantSku")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var skuMatchedRootIds = await FindRootIdsBySkusAsync(rowSkus, cancellationToken);
        if (skuMatchedRootIds.Any(id => allowedRootIds?.Contains(id) == false))
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Matching, "cross_store_sku_conflict",
                $"One or more SKUs on handle '{handle}' belong to another store and cannot be modified from this store.");
            return default;
        }

        if (ownRootIds.Count == 1)
        {
            return (true, ownRootIds[0], false);
        }

        if (canWait && await HasProductOfTheFileAsync(state, skuMatchedRootIds, cancellationToken))
        {
            state.HandlesWaitingForSku.Add((handle, rows));
            return default;
        }

        if (skuMatchedRootIds.Count > 1)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Matching, "ambiguous_sku_match",
                "SKU fallback matched multiple product roots. Handle cannot be resolved.");
            return default;
        }

        return skuMatchedRootIds.Count == 1 ? (true, skuMatchedRootIds[0], true) : (true, null, false);
    }

    /// <summary>
    /// True when one of the products has rows of its own in the file.
    /// </summary>
    private async Task<bool> HasProductOfTheFileAsync(ImportState state, List<Guid> rootIds, CancellationToken cancellationToken)
    {
        foreach (var rootId in rootIds)
        {
            if (state.ImportedRootIds.Contains(rootId) ||
                (await LoadRootAsync(rootId, cancellationToken) is { } root && state.Handles.Contains(ExportHandle(root))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes only what is different in the file. A missing column or a blank cell says nothing.
    /// </summary>
    private async Task<bool> UpdateProductAsync(
        ImportState state,
        string handle,
        Guid rootId,
        bool isMatchedBySku,
        List<DataSyncMappedRow> rows,
        CancellationToken cancellationToken)
    {
        var root = await LoadRootAsync(rootId, cancellationToken) ??
                   throw new InvalidOperationException($"Product '{handle}' was deleted during the import.");
        // The product belongs to the handle that is its URL, wherever that is in the file
        if ((isMatchedBySku && root.RootUrl != null && state.Handles.Contains(root.RootUrl)) || !state.ImportedRootIds.Add(rootId))
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Matching, "duplicate_product_match",
                $"Handle '{handle}' has a SKU of '{root.RootName}', which another handle in this file updates, so it was skipped.");
            return false;
        }

        if (state.NameTies.Find(root, rows) is { } tie)
        {
            return AddProblem(state, handle, tie);
        }

        var plan = new DataSyncImportPlan { UpdateMode = DataSyncUpdateMode.CreateAndUpdate };
        var update = new ProductImportReader(state.ReaderSettings with { Plan = plan }).Read(root, new ProductRowGroup(handle, null, rows));
        var isComplete = update.Problems.Aggregate(true, (complete, problem) => AddProblem(state, handle, problem) && complete);
        AddKeptValues(state, handle, plan.Left, rows[0]);

        var taxCode = rows.Select(x => x.Get("VariantTaxCode")).FirstOrDefault(x => x != null);
        if (taxCode != null && !state.TaxGroupByName.ContainsKey(taxCode))
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Matching, "tax_group_not_found",
                $"Tax code '{taxCode}' was not found, so the product keeps its tax group.", field: ShopifyCsvSchema.VariantTaxCode);
        }

        if (update.TypeName != null)
        {
            var productType = await ResolveProductTypeAsync(
                state.Run.Id, handle, update.TypeName, state.ProductTypeByName, state.Issues, cancellationToken);
            if (productType == null)
            {
                return false;
            }

            if (productType.Id != root.ProductTypeId)
            {
                update.Edit().ProductTypeId = productType.Id;
            }
        }

        // The file still has the old name in the Handle column
        if (update.Fields?.RootName != null && string.IsNullOrWhiteSpace(root.RootUrl) &&
            !root.ExtendedData.ContainsKey(ProductExportCells.ShopifyHandleKey) &&
            string.Equals(ExportHandle(root), handle, StringComparison.OrdinalIgnoreCase))
        {
            update.ExtendedData[ProductExportCells.ShopifyHandleKey] = handle;
        }

        // DataSync writes the last part of the URL, or the name of a product without one. That is no new URL.
        if (isMatchedBySku && !string.Equals(ExportHandle(root), handle, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ProductExportCells.Handle(root).Trim(), handle, StringComparison.OrdinalIgnoreCase))
        {
            update.Edit().RootUrl = handle;
            update.Edit().KeepUrlWhenRefused = true;
            if (root.ExtendedData.ContainsKey(ProductExportCells.ShopifyHandleKey))
            {
                update.ExtendedData[ProductExportCells.ShopifyHandleKey] = handle;
            }
        }

        if (update.DescriptionHtml != null && SanitizeBodyHtml(update.DescriptionHtml) is var html && !string.IsNullOrWhiteSpace(html) &&
            !DataSyncCellComparer.SameText(html, ProductExportCells.DescriptionMarkup(root.Description)))
        {
            update.Edit().Description = ProductDataSyncProcessor.ReplaceTipTapMarkup(root.Description, html);
        }

        // All pictures are fetched first, so that one that fails can still stop the whole product
        var newVariantImages = new Dictionary<int, List<Guid>>();
        if (update.Images != null)
        {
            var (canContinue, images) = await SaveImagesAsync(state, handle, ShopifyCsvSchema.ImageSrc, update.Images, root.RootImages, cancellationToken);
            if (!canContinue)
            {
                return false;
            }

            if (images != null)
            {
                update.Edit().RootImages = images;
            }
        }

        foreach (var variant in update.Variants.Where(x => x.FirstImage != null))
        {
            List<ProductImageSource> sources = [variant.FirstImage!, .. variant.Variant.Images.Skip(1).Select(x => new ProductImageSource(x))];
            var (canContinue, images) = await SaveImagesAsync(state, handle, ShopifyCsvSchema.VariantImage, sources, variant.Variant.Images, cancellationToken);
            if (!canContinue)
            {
                return false;
            }

            if (images != null)
            {
                variant.Edit().Images = images;
            }
        }

        foreach (var row in update.NewVariantRows.Where(x => x.Get("VariantImage") != null))
        {
            var image = await ImportImageAsync(state, handle, row.RowNumber, ShopifyCsvSchema.VariantImage, row.Get("VariantImage")!, cancellationToken);
            if (image.HasValue)
            {
                newVariantImages[row.RowNumber] = [image.Value];
            }
            else if (!state.Options.ContinueOnImageFailure)
            {
                return false;
            }
        }

        if (update.Fields != null)
        {
            var updateRootResult = await productService.UpdateProductRoot(rootId, update.Fields, cancellationToken);
            if (!updateRootResult.Success)
            {
                return AddFailure(state, handle, "update_product_root_failed", updateRootResult.Messages, "Unknown update product error.");
            }

            AddUrlWarnings(state, handle, updateRootResult);
        }

        if (update.Options != null)
        {
            var saveOptionsResult = await productService.SaveProductOptions(rootId, update.Options, cancellationToken);
            if (!saveOptionsResult.Success)
            {
                return AddFailure(state, handle, "save_options_failed", saveOptionsResult.Messages, "Unknown save options error.");
            }
        }

        foreach (var variant in update.Variants.Where(x => x.Fields != null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            isComplete &= await SaveVariantAsync(state, handle, rootId, variant.Variant, variant.Fields!, variant.Row.RowNumber, cancellationToken);
        }

        foreach (var variant in update.UnlistedVariants)
        {
            var fields = new UpdateVariantDto { AvailableForPurchase = false, CanPurchase = false };
            isComplete &= await SaveVariantAsync(state, handle, rootId, variant, fields, rows[0].RowNumber, cancellationToken);
        }

        if (update.NewVariantRows.Count > 0)
        {
            var knownIds = root.Products.Select(x => x.Id).ToHashSet();
            var current = await LoadRootAsync(rootId, cancellationToken) ?? root;
            var newVariants = current.Products.Where(x => !knownIds.Contains(x.Id)).ToList();
            isComplete &= await WriteNewVariantsAsync(
                state, handle, current, rows, update.NewVariantRows, newVariants, newVariantImages, fallbackTitle: null,
                row => update.NewVariantsAreAvailable && (row.GetBool("Published") ?? true), cancellationToken);
        }

        if (update.ExtendedData.Count > 0)
        {
            await SaveExtendedDataAsync(rootId, update.ExtendedData, cancellationToken);
        }

        return isComplete;
    }

    private async Task<bool> CreateProductAsync(
        ImportState state,
        string handle,
        List<DataSyncMappedRow> rows,
        CancellationToken cancellationToken)
    {
        var firstRow = rows[0];
        var title = firstRow.Get("Title") ?? handle;
        var vendor = firstRow.Get("Vendor");
        var tags = firstRow.Get("Tags");
        var typeName = firstRow.Get("Type");

        var variantRows = rows.Where(x => HasVariantRowData(new ProductSyncCsvRow(x.RowNumber, x.RawRow.Values))).ToList();
        if (variantRows.Count == 0)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Mapping, "missing_variant_rows",
                "No variant rows were found for this handle. Include at least one row with variant data.");
            return false;
        }

        if (state.NameTies.Find(null, rows) is { } tie)
        {
            return AddProblem(state, handle, tie);
        }

        var problems = new List<ProductImportProblem>();
        var optionsToSave = BuildVariantOptions(rows);
        ProductExtendedReader.ApplyOptionTypes(optionsToSave, rows, problems);
        ProductExtendedReader.ApplyAddonOptions(optionsToSave, rows, problems);
        var extendedData = ProductExtendedReader.ReadExtendedData(new Dictionary<string, object>(), isDigital: false, rows, problems);
        if (!problems.Aggregate(true, (isComplete, problem) => AddProblem(state, handle, problem) && isComplete))
        {
            return false;
        }

        var productType = await ResolveProductTypeAsync(
            state.Run.Id, handle, typeName, state.ProductTypeByName, state.Issues, cancellationToken);
        if (productType == null)
        {
            return false;
        }

        var taxCode = rows.Select(x => x.Get("VariantTaxCode")).FirstOrDefault(x => x != null);
        var taxGroup = await ResolveTaxGroupAsync(
            state.Run.Id, handle, taxCode, state.TaxGroupByName, state.Issues, cancellationToken);
        if (taxGroup == null)
        {
            return false;
        }

        var rootImages = new List<Guid>();
        foreach (var row in rows.Where(x => x.Get("ImageSrc") != null).DistinctBy(x => x.Get("ImageSrc"), StringComparer.OrdinalIgnoreCase))
        {
            var image = await ImportImageAsync(state, handle, null, ShopifyCsvSchema.ImageSrc, row.Get("ImageSrc")!, cancellationToken);
            if (image.HasValue)
            {
                rootImages.Add(image.Value);
            }
            else if (!state.Options.ContinueOnImageFailure)
            {
                return false;
            }
        }

        var variantImages = new Dictionary<int, List<Guid>>();
        foreach (var row in rows.Where(x => x.Get("VariantImage") != null))
        {
            var image = await ImportImageAsync(state, handle, row.RowNumber, ShopifyCsvSchema.VariantImage, row.Get("VariantImage")!, cancellationToken);
            if (image.HasValue)
            {
                variantImages[row.RowNumber] = [image.Value];
            }
            else if (!state.Options.ContinueOnImageFailure)
            {
                return false;
            }
        }

        var publishedDefault = firstRow.GetBool("Published") ?? true;
        var createResult = await productService.CreateProductRoot(
            new CreateProductRootDto
            {
                RootName = title,
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                RootImages = rootImages,
                DefaultVariant = new CreateVariantDto
                {
                    Name = title,
                    Price = firstRow.GetDecimal("VariantPrice") ?? 0m,
                    CostOfGoods = firstRow.GetDecimal("CostPerItem") ?? 0m,
                    Sku = firstRow.Get("VariantSku"),
                    Gtin = ProductImportReader.Barcode(firstRow),
                    AvailableForPurchase = publishedDefault,
                    CanPurchase = publishedDefault
                }
            },
            cancellationToken);
        if (!createResult.Success || createResult.ResultObject == null)
        {
            return AddFailure(state, handle, "create_product_root_failed", createResult.Messages, "Unknown create product error.");
        }

        var productRootId = createResult.ResultObject.Id;
        state.AllowedProductRootIds?.Add(productRootId);
        state.ImportedRootIds.Add(productRootId);

        var updateRootResult = await productService.UpdateProductRoot(
            productRootId,
            new UpdateProductRootDto
            {
                RootName = title,
                RootUrl = handle,
                KeepUrlWhenRefused = true,
                Description = ProductDataSyncProcessor.ReplaceTipTapMarkup(null, SanitizeBodyHtml(firstRow.Get("BodyHtml"))),
                RootImages = rootImages.Count > 0 ? rootImages : null,
                Vendor = vendor,
                Tags = tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                ShoppingFeedBrand = vendor,
                ProductTypeId = productType.Id,
                TaxGroupId = taxGroup.Id
            },
            cancellationToken);
        if (!updateRootResult.Success)
        {
            return AddFailure(state, handle, "update_product_root_failed", updateRootResult.Messages, "Unknown update product error.");
        }

        AddUrlWarnings(state, handle, updateRootResult);

        var saveOptionsResult = await productService.SaveProductOptions(productRootId, optionsToSave, cancellationToken);
        if (!saveOptionsResult.Success)
        {
            return AddFailure(state, handle, "save_options_failed", saveOptionsResult.Messages, "Unknown save options error.");
        }

        var root = await LoadRootAsync(productRootId, cancellationToken);
        if (root == null)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Import, "refresh_product_failed",
                "The product could not be reloaded after saving options.");
            return false;
        }

        var isComplete = await WriteNewVariantsAsync(
            state, handle, root, rows, variantRows, [.. root.Products], variantImages, title,
            row => row.GetBool("Published") ?? publishedDefault, cancellationToken);

        extendedData[ProductExportCells.ShopifyHandleKey] = handle;
        extendedData[ProductExportCells.ShopifyVendorKey] = vendor ?? string.Empty;
        extendedData[ProductExportCells.ShopifyTagsKey] = tags ?? string.Empty;
        extendedData[ProductDataSyncProcessor.ShopifyTypeKey] = typeName ?? string.Empty;
        extendedData[ProductExportCells.ShopifyProductCategoryKey] = firstRow.Get("ProductCategory") ?? string.Empty;
        extendedData[ProductDataSyncProcessor.ShopifyCollectionKey] = firstRow.GetFromColumn(ShopifyCsvSchema.Collection) ?? string.Empty;
        await SaveExtendedDataAsync(productRootId, extendedData, cancellationToken);

        return isComplete;
    }

    /// <summary>
    /// Fills in variants that the import just made.
    /// </summary>
    /// <param name="newVariants">The variants that the options of the file made. One without a row is taken off sale.</param>
    /// <param name="fallbackTitle">The name of a variant without options, or null to keep the names of the variants.</param>
    private async Task<bool> WriteNewVariantsAsync(
        ImportState state,
        string handle,
        ProductRoot root,
        List<DataSyncMappedRow> rows,
        List<DataSyncMappedRow> variantRows,
        List<Product> newVariants,
        Dictionary<int, List<Guid>> images,
        string? fallbackTitle,
        Func<DataSyncMappedRow, bool> isAvailable,
        CancellationToken cancellationToken)
    {
        var isComplete = true;
        var matches = new ProductOptionReader(root, rows, variantRows, normalizeValue: null).Matches;
        foreach (var row in variantRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!matches.TryGetValue(row, out var variant))
            {
                // A row that only has a picture or a price note of the product above it is not a variant
                isComplete &= !ProductDataSyncProcessor.IsVariantRow(row) || AddProblem(state, handle, new ProductImportProblem("variant_not_matched",
                    $"Could not match variant row {row.RowNumber} (SKU '{row.Get("VariantSku")}') on product '{handle}'.", row.RowNumber, "VariantSku"));
                continue;
            }

            var price = row.GetDecimal("VariantPrice");
            var compareAt = row.GetDecimal("VariantCompareAtPrice");
            var isOnSale = compareAt > (price ?? variant.Price);
            var available = isAvailable(row);
            var fields = new UpdateVariantDto
            {
                Name = fallbackTitle == null ? null : BuildVariantName(row, fallbackTitle),
                Sku = row.Get("VariantSku"),
                Gtin = ProductImportReader.Barcode(row),
                Price = price,
                CostOfGoods = row.GetDecimal("CostPerItem"),
                AvailableForPurchase = available,
                CanPurchase = available,
                OnSale = isOnSale,
                PreviousPrice = isOnSale ? compareAt : null,
                Images = images.GetValueOrDefault(row.RowNumber)
            };
            isComplete &= await SaveVariantAsync(state, handle, root.Id, variant, fields, row.RowNumber, cancellationToken, isNew: true);
        }

        foreach (var variant in newVariants.Where(x => !matches.Values.Any(m => m.Id == x.Id)))
        {
            var fields = new UpdateVariantDto { AvailableForPurchase = false, CanPurchase = false };
            isComplete &= await SaveVariantAsync(state, handle, root.Id, variant, fields, rows[0].RowNumber, cancellationToken);
        }

        return isComplete;
    }

    private async Task<bool> SaveVariantAsync(
        ImportState state,
        string handle,
        Guid rootId,
        Product variant,
        UpdateVariantDto fields,
        int rowNumber,
        CancellationToken cancellationToken,
        bool canWait = true,
        bool isNew = false)
    {
        var result = await productService.UpdateVariant(rootId, variant.Id, fields, cancellationToken);
        var sku = fields.Sku;
        if (!result.Success && canWait && sku != null)
        {
            if (isNew)
            {
                // It is in the shop already. Without this it has the price of another variant until it gets its SKU.
                fields.Sku = null;
                result = await productService.UpdateVariant(rootId, variant.Id, fields, cancellationToken);
                fields.Sku = sku;
            }

            if (!isNew || result.Success)
            {
                state.VariantsWaitingForSku.Add((handle, rootId, variant, fields, rowNumber));
                return true;
            }
        }

        return result.Success ||
               AddFailure(state, handle, "update_variant_failed", result.Messages, "Unknown variant update error.", rowNumber, variant.Sku, ShopifyCsvSchema.VariantSku);
    }

    /// <summary>
    /// Downloads the new pictures of a list. The keys are null when the list stays as it is.
    /// </summary>
    private async Task<(bool CanContinue, List<Guid>? Keys)> SaveImagesAsync(
        ImportState state,
        string handle,
        string field,
        IReadOnlyList<ProductImageSource> images,
        IReadOnlyList<string> current,
        CancellationToken cancellationToken)
    {
        var keys = new List<Guid>();
        foreach (var image in images)
        {
            if (image.Reference == null)
            {
                if (await ImportImageAsync(state, handle, image.RowNumber, field, image.Url!, cancellationToken) is { } key)
                {
                    keys.Add(key);
                }
                else if (!state.Options.ContinueOnImageFailure)
                {
                    return (false, null);
                }
                else if (images.Count == current.Count)
                {
                    // It would have replaced a picture, so that one stays
                    return (true, null);
                }
            }
            else if (Guid.TryParse(image.Reference, out var reference))
            {
                keys.Add(reference);
            }
            else
            {
                AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Images, "product_images_not_changed",
                    $"'{handle}' has a picture that is not in the media library, so its pictures were not changed. Pick the pictures again in the backoffice.",
                    field: field);
                return (true, null);
            }
        }

        keys = keys.Distinct().ToList();
        return (true, keys.Select(x => x.ToString()).SequenceEqual(current, StringComparer.OrdinalIgnoreCase) ? null : keys);
    }

    private Task<Guid?> ImportImageAsync(
        ImportState state,
        string handle,
        int? rowNumber,
        string field,
        string imageUrl,
        CancellationToken cancellationToken)
    {
        if (!state.ImageCaches.TryGetValue(handle, out var cache))
        {
            state.ImageCaches[handle] = cache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        }

        var folderId = global::Umbraco.Cms.Core.Constants.System.Root;
        if (!string.IsNullOrWhiteSpace(_settings.MediaImportRootFolderName))
        {
            var rootFolderId = GetOrCreateMediaFolder(_settings.MediaImportRootFolderName, folderId, state.MediaFolderCache);
            folderId = GetOrCreateMediaFolder(handle, rootFolderId, state.MediaFolderCache);
        }

        return ImportImageAsync(
            state.Run.Id, handle, rowNumber, field, imageUrl, folderId, state.Options.ContinueOnImageFailure, state.Issues, cache, cancellationToken);
    }

    /// <summary>
    /// Everything the export writes, which is also what the import compares with.
    /// </summary>
    private async Task<ProductRoot?> LoadRootAsync(Guid rootId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var roots = await scope.ExecuteWithContextAsync(async db =>
            await ProductDataSyncProcessor.WithExportData(db.RootProducts).Where(x => x.Id == rootId).ToListAsync(cancellationToken));
        scope.Complete();
        return roots.FirstOrDefault();
    }

    /// <summary>
    /// Adds the problem to the run and tells whether the handle can still count as imported.
    /// </summary>
    /// <summary>
    /// Tells what the product has and the file does not, because this import never removes anything.
    /// </summary>
    private void AddKeptValues(ImportState state, string handle, DataSyncLossSummary kept, DataSyncMappedRow row)
    {
        if (kept.IsEmpty)
        {
            return;
        }

        var message = $"The product has {kept.Describe()} that the file does not have. This import never removes anything, so they were kept.";
        if (kept.Values.Any(v => v.Column == ShopifyCsvSchema.VariantCompareAtPrice))
        {
            message += $" A variant with an empty \"{ShopifyCsvSchema.VariantCompareAtPrice}\" is still on sale. Fill in 0 to end the sale.";
        }

        if (kept.Removals.Any(r => r.Kind == DataSyncRemovalKind.Variant))
        {
            message += " Shoppers can still buy the variants that are not in the file. Switch these off in the backoffice.";
        }

        AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Mapping, "values_kept", message, row.RowNumber);
    }

    private bool AddProblem(ImportState state, string handle, ProductImportProblem problem)
    {
        var isFailure = problem.IsError || FailingProblems.Contains(problem.Code);
        AddIssue(
            state,
            handle,
            isFailure ? ProductSyncIssueSeverity.Error : ProductSyncIssueSeverity.Warning,
            ProductSyncStage.Mapping,
            problem.Code,
            problem.Message,
            problem.RowNumber,
            problem.Field == null ? null : ColumnByField.GetValueOrDefault(problem.Field, problem.Field));
        return !isFailure;
    }

    private bool AddFailure(
        ImportState state,
        string handle,
        string code,
        IEnumerable<ResultMessage> messages,
        string fallbackMessage,
        int? rowNumber = null,
        string? sku = null,
        string? field = null)
    {
        var message = messages.FirstOrDefault(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error)?.Message ?? fallbackMessage;
        AddIssue(state, handle, ProductSyncIssueSeverity.Error, ProductSyncStage.Import, code, message, rowNumber, field, sku);
        return false;
    }

    private void AddUrlWarnings(ImportState state, string handle, CrudResult<ProductRoot> saved)
    {
        foreach (var message in saved.Messages)
        {
            AddIssue(state, handle, ProductSyncIssueSeverity.Warning, ProductSyncStage.Import, "product_url_kept", message.Message ?? string.Empty);
        }
    }

    private void AddIssue(
        ImportState state,
        string handle,
        ProductSyncIssueSeverity severity,
        ProductSyncStage stage,
        string code,
        string message,
        int? rowNumber = null,
        string? field = null,
        string? sku = null) =>
        state.Issues.Add(issueFactory.Create(state.Run.Id, severity, stage, code, message, rowNumber, handle, sku, field));

    /// <summary>
    /// What the products of one import share.
    /// </summary>
    private sealed class ImportState
    {
        public required ProductSyncRun Run { get; init; }
        public required ProductSyncImportRunOptions Options { get; init; }
        public required List<ProductSyncIssue> Issues { get; init; }
        public required HashSet<string> Handles { get; init; }
        public required Dictionary<string, ProductType> ProductTypeByName { get; init; }
        public required Dictionary<string, TaxGroup> TaxGroupByName { get; init; }
        public required ProductNameTies NameTies { get; init; }
        public required HashSet<Guid>? AllowedProductRootIds { get; init; }

        /// <summary>
        /// Products that have no URL, by the handle that the export writes for them.
        /// </summary>
        public required ILookup<string, (Guid Id, string? Name)> ProductsWithoutUrl { get; init; }

        public required ProductImportSettings ReaderSettings { get; init; }
        public HashSet<Guid> ImportedRootIds { get; } = [];

        /// <summary>
        /// Variants that could not get their new SKU yet, because a product that is imported later may still have it.
        /// </summary>
        public List<(string Handle, Guid RootId, Product Variant, UpdateVariantDto Fields, int RowNumber)> VariantsWaitingForSku { get; } = [];

        /// <summary>
        /// Handles without a product of their own that have a SKU of another product in the file. That product can give it up.
        /// </summary>
        public List<(string Handle, List<DataSyncMappedRow> Rows)> HandlesWaitingForSku { get; } = [];
        public Dictionary<MediaFolderKey, int> MediaFolderCache { get; } = [];

        /// <summary>
        /// Downloaded pictures by handle, because every product has its own media folder.
        /// </summary>
        public Dictionary<string, Dictionary<string, Guid?>> ImageCaches { get; } = new(StringComparer.OrdinalIgnoreCase);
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
            if (DatabaseCancellation.IsCausedBy(ex, cancellationToken))
            {
                throw;
            }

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

        var withoutOwnHandle = await FindProductsWithoutOwnHandleAsync(allowedProductRootIds, cancellationToken);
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
                if (withoutOwnHandle.Contains(root.Id))
                {
                    issues.Add(issueFactory.Create(
                        run.Id,
                        ProductSyncIssueSeverity.Warning,
                        ProductSyncStage.Export,
                        "product_without_handle",
                        $"Product '{root.RootName}' was not exported. It has no URL, and its name does not tell it apart from another product. Give it a URL and export again."));
                    continue;
                }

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
                        .Where(x => !string.IsNullOrWhiteSpace(x.Name) && !string.IsNullOrWhiteSpace(x.OptionTypeAlias))
                        .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            g => g.Key,
                            g => g.First().OptionTypeAlias!,
                            StringComparer.OrdinalIgnoreCase);

                    var handle = ExportHandle(root);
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
                        row[ShopifyCsvSchema.BodyHtml] = ProductExportCells.DescriptionMarkup(root.Description);
                        row[ShopifyCsvSchema.Vendor] = ProductExportCells.Vendor(root);
                        row[ShopifyCsvSchema.ProductCategory] = ProductExportCells.GetExtendedString(root.ExtendedData, ProductExportCells.ShopifyProductCategoryKey);
                        row[ShopifyCsvSchema.Type] = root.ProductType?.Name;
                        row[ShopifyCsvSchema.Tags] = ProductExportCells.Tags(root);
                        row[ShopifyCsvSchema.Published] = root.Status == ProductStatus.Active && variant.AvailableForPurchase ? "TRUE" : "FALSE";
                        row[ShopifyCsvSchema.Status] = root.Status.ToString().ToLowerInvariant();
                        // Earlier releases left this empty, which tells their files apart. See ProductExportCells.IsOldProductSyncFile.
                        row[ProductExportCells.GiftCardHeader] = "FALSE";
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

                        // The order of the IDs in the key is the order the options had when the variant was made
                        var variantOptionValueIds = ProductExportCells.OptionValueIds(variant);
                        for (var optionIndex = 0; optionIndex < exportOptions.Count; optionIndex++)
                        {
                            var option = exportOptions[optionIndex];
                            row[$"Option{optionIndex + 1} Name"] = option.Name;
                            row[$"Option{optionIndex + 1} Value"] = ProductExportCells.OptionValue(option, variantOptionValueIds)?.Name;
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
                catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, cancellationToken))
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

    /// <summary>
    /// Returns false, and saves nothing, when another server had ended the run.
    /// </summary>
    private async Task<bool> CompleteRunAsync(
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

        var status = success ? ProductSyncRunStatus.Completed : ProductSyncRunStatus.Failed;

        using var scope = efCoreScopeProvider.CreateScope();
        var isSaved = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var ended = await db.ProductSyncRuns
                .Where(x => x.Id == runId && x.Status == ProductSyncRunStatus.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.CompletedAtUtc, _ => DateTime.UtcNow), cancellationToken);
            if (ended == 0)
            {
                return false;
            }

            var run = await db.ProductSyncRuns.FirstAsync(x => x.Id == runId, cancellationToken);
            run.ItemsProcessed = itemsProcessed;
            run.ItemsSucceeded = itemsSucceeded;
            run.ItemsFailed = itemsFailed;
            run.WarningCount = warnings;
            run.ErrorCount = errors;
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

        if (!isSaved)
        {
            logger.LogWarning("Product sync run {RunId} finished after another server had ended it. Its result was not changed.", runId);
        }

        return isSaved;
    }

    private static string BuildVariantName(DataSyncMappedRow row, string fallbackTitle)
    {
        var optionValues = new[] { row.Get("Option1Value"), row.Get("Option2Value"), row.Get("Option3Value") }.OfType<string>().ToList();
        return optionValues.Count == 0 ? fallbackTitle : string.Join(" - ", optionValues);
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

    private async Task<List<Guid>> FindRootIdsByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var normalized = handle.Trim().ToLowerInvariant();

        using var scope = efCoreScopeProvider.CreateScope();
        var rootIds = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts
                .AsNoTracking()
                .Where(x => x.RootUrl != null && x.RootUrl.ToLower() == normalized)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return rootIds;
    }

    /// <summary>
    /// The handle that the export writes: the whole URL, or else the handle that the product was imported with, or its name.
    /// </summary>
    private static string ExportHandle(ProductRoot root) =>
        Normalize(root.RootUrl) ??
        ProductExportCells.Handle(ProductExportCells.GetExtendedString(root.ExtendedData, ProductExportCells.ShopifyHandleKey), null, root.RootName).Trim();

    /// <summary>
    /// The products without a URL. The export writes the handle they were imported with, or their name.
    /// </summary>
    private async Task<List<(Guid Id, string? Name, string Handle)>> LoadProductsWithoutUrlAsync(
        HashSet<Guid>? allowedRootIds,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts
                .AsNoTracking()
                .Where(x => x.RootUrl == null || x.RootUrl.Trim() == string.Empty)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return products
            .Where(x => allowedRootIds?.Contains(x.Id) != false)
            .Select(x => (x.Id, x.RootName, ExportHandle(x)))
            .ToList();
    }

    /// <summary>
    /// The products without a URL whose handle another product of the file has too, or that have no name either.
    /// </summary>
    private async Task<HashSet<Guid>> FindProductsWithoutOwnHandleAsync(HashSet<Guid>? allowedRootIds, CancellationToken cancellationToken)
    {
        var products = await LoadProductsWithoutUrlAsync(allowedRootIds, cancellationToken);
        var takenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
        foreach (var handles in products.Select(x => x.Handle.ToLowerInvariant()).Distinct().Chunk(500))
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var urls = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Where(x => x.RootUrl != null && handles.Contains(x.RootUrl.ToLower()))
                    .Select(x => x.RootUrl!)
                    .ToListAsync(cancellationToken));
            scope.Complete();
            takenHandles.UnionWith(urls);
        }

        return products
            .GroupBy(x => x.Handle, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1 || takenHandles.Contains(g.Key))
            .SelectMany(g => g.Select(x => x.Id))
            .ToHashSet();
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

    private static List<SaveProductOptionDto> BuildVariantOptions(IReadOnlyList<DataSyncMappedRow> rows)
    {
        var options = new List<SaveProductOptionDto>();
        for (var optionIndex = 1; optionIndex <= ProductExportCells.MaxOptions; optionIndex++)
        {
            var optionName = rows.Select(x => x.Get($"Option{optionIndex}Name")).FirstOrDefault(x => x != null);
            var values = rows
                .Select(x => x.Get($"Option{optionIndex}Value"))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (optionName == null || values.Count == 0 || values.All(v => DataSyncHelpers.IsDefaultPlaceholderOption(optionName, v)))
            {
                continue;
            }

            var option = ProductOptionReader.CreateOption(optionName, optionIndex - 1);
            option.Values = values
                .Select((valueName, valueIndex) => new SaveOptionValueDto
                {
                    Name = valueName,
                    FullName = $"{optionName}: {valueName}",
                    SortOrder = valueIndex
                })
                .ToList();
            options.Add(option);
        }

        return options;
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

            // The name tells a later import that the product already has this picture
            var fileName = $"{DataSyncMediaService.BuildDeterministicMediaName(safeUri)}{detectedFileExtension}";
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
        catch (Exception ex) when (DatabaseCancellation.IsCausedBy(ex, cancellationToken))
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

    private async Task SaveExtendedDataAsync(Guid productRootId, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var root = await db.RootProducts.FirstOrDefaultAsync(x => x.Id == productRootId, cancellationToken);
            if (root == null)
            {
                return false;
            }

            foreach (var (key, value) in changes.Where(x => x.Value != null))
            {
                root.ExtendedData[key] = value!;
            }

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

    internal static string? BuildAbsoluteUrl(string? pathOrUrl, string? websiteUrl)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl))
        {
            return null;
        }

        var trimmed = pathOrUrl.Trim();
        // On Unix, Uri.TryCreate("/media/x.png", UriKind.Absolute, ...) parses as a file:// URI,
        // so only HTTP/HTTPS URLs are treated as already absolute.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             absolute.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return absolute.ToString();
        }

        if (string.IsNullOrWhiteSpace(websiteUrl) ||
            !Uri.TryCreate(websiteUrl, UriKind.Absolute, out var websiteUri) ||
            (!websiteUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !websiteUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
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
            var runtimeUrl = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store?.WebsiteUrl;
            if (!string.IsNullOrWhiteSpace(runtimeUrl))
            {
                return runtimeUrl;
            }
        }

        return _storeWebsiteUrl;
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

    /// <summary>
    /// Pictures that this importer downloaded in earlier releases only have the file name of the URL.
    /// </summary>
    private bool IsImportedImage(string? mediaUrl, string? sourceUrl)
    {
        if (DataSyncMediaService.IsImportedFrom(mediaUrl, sourceUrl))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(mediaUrl) || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var storedName = Path.GetFileNameWithoutExtension(mediaUrl.Split('?')[0]);
        var sourceName = Path.GetFileNameWithoutExtension(uri.LocalPath);
        return !string.IsNullOrWhiteSpace(sourceName) &&
               !ImportedMediaNameRegex().IsMatch(storedName) &&
               string.Equals(storedName, shortStringHelper.CleanStringForSafeFileName(sourceName), StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex("-[0-9a-f]{8}$", RegexOptions.IgnoreCase)]
    private static partial Regex ImportedMediaNameRegex();

    private static List<SaveProductOptionDto> MapAddonOptionsForExport(ProductRoot root)
    {
        return root.ProductOptions
            .Where(x => !x.IsVariant)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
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
                InputType = option.InputType,
                MaxLength = option.MaxLength,
                ValidationRegex = option.ValidationRegex,
                AllowedFileExtensions = option.AllowedFileExtensions,
                MaxFileSizeBytes = option.MaxFileSizeBytes,
                Values = option.ProductOptionValues
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.Name)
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
            // While it is running, this is its last sign of life
            CompletedAtUtc = run.Status is ProductSyncRunStatus.Completed or ProductSyncRunStatus.Failed ? run.CompletedAtUtc : null,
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
