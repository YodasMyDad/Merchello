using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class DataSyncApiController(
    IDataSyncService dataSyncService,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    private const long MaxUploadRequestBytes = 60_000_000;

    [HttpGet("data-sync/overview")]
    [ProducesResponseType<DataSyncMigrationOverviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetOverview(CancellationToken cancellationToken = default)
    {
        if (!HasAnyDataSyncReadPermission())
        {
            return Forbid();
        }

        var overview = await dataSyncService.GetOverviewAsync(cancellationToken);
        if (!CanReadEntityType(DataSyncEntityType.Products))
        {
            overview.ProductRootCount = 0;
            overview.VariantCount = 0;
        }

        if (!CanReadEntityType(DataSyncEntityType.Products) && !CanReadEntityType(DataSyncEntityType.Shipping))
        {
            overview.WarehouseCount = 0;
            overview.DefaultWarehouseId = null;
        }

        if (!CanReadEntityType(DataSyncEntityType.Customers))
        {
            overview.CustomerCount = 0;
            overview.CustomerAddressCount = 0;
        }

        if (!CanReadEntityType(DataSyncEntityType.Orders))
        {
            overview.TotalInvoiceCount = 0;
            overview.ImportedInvoiceCount = 0;
        }

        if (!CanReadEntityType(DataSyncEntityType.Shipping))
        {
            overview.ShippingOptionCount = 0;
        }

        if (!CanReadEntityType(DataSyncEntityType.Reviews))
        {
            overview.ReviewCount = 0;
        }

        overview.RecentRuns = overview.RecentRuns
            .Where(r => CanReadEntityType(r.EntityType))
            .ToList();

        if (overview.ActiveRun != null && !CanReadEntityType(overview.ActiveRun.EntityType))
        {
            overview.ActiveRun = overview.RecentRuns.FirstOrDefault(r =>
                r.Status is DataSyncRunStatus.Running or DataSyncRunStatus.Queued);
        }

        return Ok(overview);
    }

    [HttpGet("data-sync/adapters")]
    [ProducesResponseType<List<DataSyncSourceAdapterDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public IActionResult GetAdapters()
    {
        if (!HasAnyDataSyncReadPermission())
        {
            return Forbid();
        }

        return Ok(dataSyncService.GetAdapters());
    }

    [HttpPost("data-sync/sessions/upload")]
    [RequestSizeLimit(MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadRequestBytes)]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> UploadSession(
        IFormFile? file,
        [FromForm] DataSyncEntityType? entityType = null,
        [FromForm] string? sourceAdapterAlias = null,
        CancellationToken cancellationToken = default)
    {
        if (entityType.HasValue ? !CanImportEntityType(entityType.Value) : !HasAnyDataSyncWritePermission())
        {
            return Forbid();
        }

        if (file == null || file.Length == 0)
        {
            return BadRequest("A CSV/TSV file is required.");
        }

        var allowedEntityTypes = Enum.GetValues<DataSyncEntityType>()
            .Where(CanImportEntityType)
            .ToHashSet();

        var (userId, userName) = GetCurrentUser();
        await using var stream = file.OpenReadStream();

        var result = await dataSyncService.CreateSessionFromUploadAsync(
            new CreateDataSyncUploadSessionParameters
            {
                Content = stream,
                FileName = file.FileName,
                EntityType = entityType,
                SourceAdapterAlias = sourceAdapterAlias,
                RequestedByUserId = userId,
                RequestedByUserName = userName,
                AllowedEntityTypes = allowedEntityTypes
            },
            cancellationToken);

        if (!result.Success &&
            result.Messages.Any(m => m.Message?.StartsWith("FORBIDDEN:", StringComparison.OrdinalIgnoreCase) == true))
        {
            return Forbid();
        }

        if (result.Success && result.ResultObject != null && !CanImportEntityType(result.ResultObject.EntityType))
        {
            return Forbid();
        }

        return MapCrudResult(result);
    }

    [HttpPost("data-sync/sessions/shopify-api")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> PullFromShopifyApi(
        [FromBody] ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!CanImportEntityType(request.EntityType))
        {
            return Forbid();
        }

        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.CreateSessionFromShopifyApiAsync(request, userId, userName, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/sessions/{sessionId:guid}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSession(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanReadEntityType(session.EntityType))
        {
            return Forbid();
        }

        return Ok(session);
    }

    [HttpPut("data-sync/sessions/{sessionId:guid}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSession(
        Guid sessionId,
        [FromBody] UpdateDataSyncSessionDto request,
        CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanImportEntityType(session.EntityType))
        {
            return Forbid();
        }

        if (request.EntityType.HasValue && !CanImportEntityType(request.EntityType.Value))
        {
            return Forbid();
        }

        var result = await dataSyncService.UpdateSessionAsync(sessionId, request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPatch("data-sync/sessions/{sessionId:guid}/cells")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PatchSessionCells(
        Guid sessionId,
        [FromBody] PatchDataSyncCellsDto request,
        CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanImportEntityType(session.EntityType))
        {
            return Forbid();
        }

        var result = await dataSyncService.PatchSessionCellsAsync(sessionId, request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPost("data-sync/sessions/{sessionId:guid}/auto-fix/{autoFixCode}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApplyAutoFix(
        Guid sessionId,
        string autoFixCode,
        CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanImportEntityType(session.EntityType))
        {
            return Forbid();
        }

        var result = await dataSyncService.ApplyAutoFixAsync(sessionId, autoFixCode, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/sessions/{sessionId:guid}/grid")]
    [ProducesResponseType<DataSyncGridPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSessionGrid(
        Guid sessionId,
        [FromQuery] string filter = "all",
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanReadEntityType(session.EntityType))
        {
            return Forbid();
        }

        var grid = await dataSyncService.GetSessionGridPageAsync(
            new DataSyncGridQueryParameters
            {
                SessionId = sessionId,
                Filter = filter,
                Search = search,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);

        return grid == null ? NotFound() : Ok(grid);
    }

    /// <summary>
    /// Starts the import. The body is optional: without it, the import never clears values or removes records. With the
    /// fingerprint of the session that was checked, the answer is 409 when someone changed the session since then.
    /// </summary>
    [HttpPost("data-sync/sessions/{sessionId:guid}/commit")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CommitSession(
        Guid sessionId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CommitDataSyncSessionDto? request = null,
        CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return NotFound();
        }

        if (!CanImportEntityType(session.EntityType))
        {
            return Forbid();
        }

        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.CommitSessionAsync(
            new CommitDataSyncSessionParameters
            {
                SessionId = sessionId,
                RequestedByUserId = userId,
                RequestedByUserName = userName,
                ClearBlankValues = request?.ClearBlankValues == true,
                ClearFingerprint = request?.ClearFingerprint,
                SessionFingerprint = request?.SessionFingerprint
            },
            cancellationToken);
        if (!result.Success &&
            result.Messages.Any(m => m.Message == DataSyncService.SessionChangedMessage ||
                                     m.Message?.Contains("already been committed", StringComparison.OrdinalIgnoreCase) == true))
        {
            return Conflict(string.Join("; ", result.Messages.Select(m => m.Message)));
        }

        return MapCrudResult(result);
    }

    [HttpPost("data-sync/exports/start")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> StartExport(
        [FromBody] StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        if (!CanExportEntityType(request.EntityType))
        {
            return Forbid();
        }

        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.StartExportAsync(request, userId, userName, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/runs")]
    [ProducesResponseType<DataSyncRunPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetRuns(
        [FromQuery] DataSyncEntityType? entityType = null,
        [FromQuery] DataSyncDirection? direction = null,
        [FromQuery] DataSyncRunStatus? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (entityType.HasValue ? !CanReadEntityType(entityType.Value) : !HasAnyDataSyncReadPermission())
        {
            return Forbid();
        }

        var runs = await dataSyncService.GetRunsAsync(
            new DataSyncRunQueryParameters
            {
                EntityType = entityType,
                Direction = direction,
                Status = status,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);

        // When querying across all entity types, filter out runs belonging to domains the user cannot read.
        if (!entityType.HasValue)
        {
            runs.Items = runs.Items.Where(r => CanReadEntityType(r.EntityType)).ToList();
        }

        return Ok(runs);
    }

    [HttpGet("data-sync/runs/{runId:guid}")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        if (run == null)
        {
            return NotFound();
        }

        if (!CanReadEntityType(run.EntityType))
        {
            return Forbid();
        }

        return Ok(run);
    }

    [HttpGet("data-sync/runs/{runId:guid}/issues")]
    [ProducesResponseType<DataSyncIssuePageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRunIssues(
        Guid runId,
        [FromQuery] DataSyncIssueSeverity? severity = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        if (run == null)
        {
            return NotFound();
        }

        if (!CanReadEntityType(run.EntityType))
        {
            return Forbid();
        }

        var issues = await dataSyncService.GetRunIssuesAsync(
            new DataSyncIssueQueryParameters
            {
                RunId = runId,
                Severity = severity,
                Page = page,
                PageSize = pageSize
            },
            cancellationToken);
        return Ok(issues);
    }

    [HttpPost("data-sync/runs/{runId:guid}/cancel")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        if (run == null)
        {
            return NotFound();
        }

        var allowed = run.Direction == DataSyncDirection.Export
            ? CanExportEntityType(run.EntityType)
            : CanImportEntityType(run.EntityType);
        if (!allowed)
        {
            return Forbid();
        }

        var result = await dataSyncService.CancelRunAsync(runId, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPost("data-sync/runs/{runId:guid}/revert")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevertRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        if (run == null)
        {
            return NotFound();
        }

        if (!CanRevertEntityType(run.EntityType))
        {
            return Forbid();
        }

        var result = await dataSyncService.RevertRunAsync(runId, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/runs/{runId:guid}/artifacts/{artifactKind}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadRunArtifact(
        Guid runId,
        string artifactKind,
        CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        if (run == null)
        {
            return NotFound("Run not found.");
        }

        // Downloading any run artifact for Customers or Orders exposes PII and requires export permission.
        if (!CanExportEntityType(run.EntityType))
        {
            return Forbid();
        }

        var artifact = await dataSyncService.OpenRunArtifactAsync(runId, artifactKind, cancellationToken);
        if (artifact == null)
        {
            return NotFound(DescribeMissingArtifact(await dataSyncService.GetRunAsync(runId, cancellationToken), artifactKind));
        }

        return File(artifact.Value.Stream, artifact.Value.ContentType, artifact.Value.FileName);
    }

    /// <summary>
    /// The check that refused the download notes its reason on the run, so the run is read again.
    /// </summary>
    private static string DescribeMissingArtifact(DataSyncRunDto? run, string artifactKind)
    {
        if (run == null)
        {
            return "Run not found.";
        }

        var hasFile = artifactKind.Trim().ToLowerInvariant() switch
        {
            "export" => run.HasExportArtifact,
            "errors" => run.HasErrorReport,
            "redirects" => run.HasRedirectMap,
            _ => false
        };
        if (hasFile && run.StageMessage?.Contains(DataSyncMarkedFileChecker.NotDownloadableMessage, StringComparison.Ordinal) == true)
        {
            return DataSyncMarkedFileChecker.NotDownloadableMessage;
        }

        return "This file is not available. It may be on another server, or it was deleted because it was too old or held a customer whose data was erased or deleted.";
    }

    [HttpGet("data-sync/presets")]
    [ProducesResponseType<List<DataSyncMappingPresetDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetPresets(
        [FromQuery] DataSyncEntityType? entityType = null,
        CancellationToken cancellationToken = default)
    {
        if (entityType.HasValue ? !CanReadEntityType(entityType.Value) : !HasAnyDataSyncReadPermission())
        {
            return Forbid();
        }

        var presets = await dataSyncService.GetMappingPresetsAsync(entityType, cancellationToken);
        if (!entityType.HasValue)
        {
            presets = presets.Where(p => CanReadEntityType(p.EntityType)).ToList();
        }

        return Ok(presets);
    }

    [HttpPost("data-sync/presets")]
    [ProducesResponseType<DataSyncMappingPresetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [WithoutGlobalAuthorization("A preset belongs to one store: DataSyncService keeps the store in the stored name and only finds presets of the current store.")]
    public async Task<IActionResult> SavePreset(
        [FromBody] SaveDataSyncMappingPresetDto request,
        CancellationToken cancellationToken = default)
    {
        if (!CanImportEntityType(request.EntityType))
        {
            return Forbid();
        }

        var result = await dataSyncService.SaveMappingPresetAsync(request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpDelete("data-sync/presets/{presetId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [WithoutGlobalAuthorization("A preset belongs to one store: DataSyncService keeps the store in the stored name and only finds presets of the current store.")]
    public async Task<IActionResult> DeletePreset(Guid presetId, CancellationToken cancellationToken = default)
    {
        if (!HasAnyDataSyncWritePermission())
        {
            return Forbid();
        }

        var presets = await dataSyncService.GetMappingPresetsAsync(entityType: null, cancellationToken);
        var preset = presets.FirstOrDefault(p => p.Id == presetId);
        if (preset == null)
        {
            return NotFound("Mapping preset not found.");
        }

        if (!CanImportEntityType(preset.EntityType))
        {
            return Forbid();
        }

        var result = await dataSyncService.DeleteMappingPresetAsync(presetId, cancellationToken);
        return result.Success ? NoContent() : NotFound(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    [HttpGet("data-sync/templates/{entityType}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DownloadTemplate(DataSyncEntityType entityType, CancellationToken cancellationToken = default)
    {
        if (!CanReadEntityType(entityType))
        {
            return Forbid();
        }

        var (bytes, fileName) = await dataSyncService.GenerateTemplateCsvAsync(entityType, cancellationToken);
        return File(bytes, "text/csv; charset=utf-8", fileName);
    }

    private bool HasAnyDataSyncReadPermission() =>
        currentUserPermissionService != null &&
        currentUserPermissionService.HasAnyPermission(
            MerchelloPermissions.Catalog.Read,
            MerchelloPermissions.Customers.Read,
            MerchelloPermissions.Orders.Read,
            MerchelloPermissions.Settings.Read,
            MerchelloPermissions.Reviews.Read);

    private bool HasAnyDataSyncWritePermission() =>
        currentUserPermissionService != null &&
        currentUserPermissionService.HasAnyPermission(
            MerchelloPermissions.Catalog.Write,
            MerchelloPermissions.Customers.Write,
            MerchelloPermissions.Orders.Write,
            MerchelloPermissions.Settings.Write,
            MerchelloPermissions.Reviews.Write);

    private bool CanReadEntityType(DataSyncEntityType entityType) =>
        currentUserPermissionService != null &&
        entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Catalog.Read),
            DataSyncEntityType.Customers =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Read),
            DataSyncEntityType.Orders =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Orders.Read),
            DataSyncEntityType.Shipping =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Settings.Read),
            DataSyncEntityType.Reviews =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Reviews.Read),
            _ => false
        };

    private bool CanImportEntityType(DataSyncEntityType entityType) =>
        currentUserPermissionService != null &&
        entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Catalog.Write),
            DataSyncEntityType.Customers =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Write),
            DataSyncEntityType.Orders =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Orders.Write),
            DataSyncEntityType.Shipping =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Settings.Write),
            DataSyncEntityType.Reviews =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Reviews.Write),
            _ => false
        };

    private bool CanExportEntityType(DataSyncEntityType entityType) =>
        currentUserPermissionService != null &&
        entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Catalog.Write),
            DataSyncEntityType.Customers =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Export),
            DataSyncEntityType.Orders =>
                currentUserPermissionService.HasAllPermissions(
                    MerchelloPermissions.Orders.Read,
                    MerchelloPermissions.Customers.Export),
            DataSyncEntityType.Shipping =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Settings.Read),
            DataSyncEntityType.Reviews =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Reviews.Read),
            _ => false
        };

    private bool CanRevertEntityType(DataSyncEntityType entityType) =>
        currentUserPermissionService != null &&
        entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Catalog.Delete),
            DataSyncEntityType.Customers =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Erase),
            DataSyncEntityType.Orders =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Orders.Delete),
            DataSyncEntityType.Shipping =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Settings.Write),
            DataSyncEntityType.Reviews =>
                currentUserPermissionService.HasPermission(MerchelloPermissions.Reviews.Write),
            _ => false
        };

    private (string? UserId, string? UserName) GetCurrentUser()
    {
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        return (currentUser?.Key.ToString(), currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name);
    }

    private IActionResult MapCrudResult<T>(CrudResult<T> result)
    {
        if (result.Success && result.ResultObject != null)
        {
            return Ok(result.ResultObject);
        }

        var message = string.Join("; ", result.Messages.Select(m => m.Message));
        return BadRequest(string.IsNullOrWhiteSpace(message) ? "Request failed." : message);
    }
}
