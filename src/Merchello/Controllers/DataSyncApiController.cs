using Asp.Versioning;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class DataSyncApiController(
    IDataSyncService dataSyncService,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor) : MerchelloApiControllerBase
{
    private const long MaxUploadRequestBytes = 60_000_000;

    [HttpGet("data-sync/overview")]
    [ProducesResponseType<DataSyncMigrationOverviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOverview(CancellationToken cancellationToken = default)
    {
        var overview = await dataSyncService.GetOverviewAsync(cancellationToken);
        return Ok(overview);
    }

    [HttpGet("data-sync/adapters")]
    [ProducesResponseType<List<DataSyncSourceAdapterDto>>(StatusCodes.Status200OK)]
    public IActionResult GetAdapters() => Ok(dataSyncService.GetAdapters());

    [HttpPost("data-sync/sessions/upload")]
    [RequestSizeLimit(MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadRequestBytes)]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UploadSession(
        IFormFile? file,
        [FromForm] DataSyncEntityType? entityType = null,
        [FromForm] string? sourceAdapterAlias = null,
        CancellationToken cancellationToken = default)
    {
        if (file == null || file.Length == 0)
        {
            return BadRequest("A CSV/TSV file is required.");
        }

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
                RequestedByUserName = userName
            },
            cancellationToken);

        return MapCrudResult(result);
    }

    [HttpPost("data-sync/sessions/shopify-api")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PullFromShopifyApi(
        [FromBody] ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.CreateSessionFromShopifyApiAsync(request, userId, userName, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/sessions/{sessionId:guid}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSession(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var session = await dataSyncService.GetSessionAsync(sessionId, cancellationToken);
        return session == null ? NotFound() : Ok(session);
    }

    [HttpPut("data-sync/sessions/{sessionId:guid}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateSession(
        Guid sessionId,
        [FromBody] UpdateDataSyncSessionDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.UpdateSessionAsync(sessionId, request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPatch("data-sync/sessions/{sessionId:guid}/cells")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PatchSessionCells(
        Guid sessionId,
        [FromBody] PatchDataSyncCellsDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.PatchSessionCellsAsync(sessionId, request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPost("data-sync/sessions/{sessionId:guid}/auto-fix/{autoFixCode}")]
    [ProducesResponseType<DataSyncSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApplyAutoFix(
        Guid sessionId,
        string autoFixCode,
        CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.ApplyAutoFixAsync(sessionId, autoFixCode, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/sessions/{sessionId:guid}/grid")]
    [ProducesResponseType<DataSyncGridPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSessionGrid(
        Guid sessionId,
        [FromQuery] string filter = "all",
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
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

    [HttpPost("data-sync/sessions/{sessionId:guid}/commit")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CommitSession(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.CommitSessionAsync(sessionId, userId, userName, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPost("data-sync/exports/start")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> StartExport(
        [FromBody] StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var (userId, userName) = GetCurrentUser();
        var result = await dataSyncService.StartExportAsync(request, userId, userName, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/runs")]
    [ProducesResponseType<DataSyncRunPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRuns(
        [FromQuery] DataSyncEntityType? entityType = null,
        [FromQuery] DataSyncDirection? direction = null,
        [FromQuery] DataSyncRunStatus? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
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
        return Ok(runs);
    }

    [HttpGet("data-sync/runs/{runId:guid}")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await dataSyncService.GetRunAsync(runId, cancellationToken);
        return run == null ? NotFound() : Ok(run);
    }

    [HttpGet("data-sync/runs/{runId:guid}/issues")]
    [ProducesResponseType<DataSyncIssuePageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRunIssues(
        Guid runId,
        [FromQuery] DataSyncIssueSeverity? severity = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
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
    public async Task<IActionResult> CancelRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.CancelRunAsync(runId, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpPost("data-sync/runs/{runId:guid}/revert")]
    [ProducesResponseType<DataSyncRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RevertRun(Guid runId, CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.RevertRunAsync(runId, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpGet("data-sync/runs/{runId:guid}/artifacts/{artifactKind}")]
    public async Task<IActionResult> DownloadRunArtifact(
        Guid runId,
        string artifactKind,
        CancellationToken cancellationToken = default)
    {
        var artifact = await dataSyncService.OpenRunArtifactAsync(runId, artifactKind, cancellationToken);
        if (artifact == null)
        {
            return NotFound("Artifact is not available for this run.");
        }

        return File(artifact.Value.Stream, artifact.Value.ContentType, artifact.Value.FileName);
    }

    [HttpGet("data-sync/presets")]
    [ProducesResponseType<List<DataSyncMappingPresetDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPresets(
        [FromQuery] DataSyncEntityType? entityType = null,
        CancellationToken cancellationToken = default)
    {
        var presets = await dataSyncService.GetMappingPresetsAsync(entityType, cancellationToken);
        return Ok(presets);
    }

    [HttpPost("data-sync/presets")]
    [ProducesResponseType<DataSyncMappingPresetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SavePreset(
        [FromBody] SaveDataSyncMappingPresetDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.SaveMappingPresetAsync(request, cancellationToken);
        return MapCrudResult(result);
    }

    [HttpDelete("data-sync/presets/{presetId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePreset(Guid presetId, CancellationToken cancellationToken = default)
    {
        var result = await dataSyncService.DeleteMappingPresetAsync(presetId, cancellationToken);
        return result.Success ? NoContent() : NotFound(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    [HttpGet("data-sync/templates/{entityType}")]
    public IActionResult DownloadTemplate(DataSyncEntityType entityType)
    {
        var (bytes, fileName) = dataSyncService.GenerateTemplateCsv(entityType);
        return File(bytes, "text/csv; charset=utf-8", fileName);
    }

    private (string? UserId, string? UserName) GetCurrentUser()
    {
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        return (currentUser?.Key.ToString(), currentUser?.Name ?? currentUser?.Username);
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
