using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.uSync.HealthChecks;

/// <summary>
/// Shows config files that an import would refuse, and failures of the last import on this server. An import at start-up
/// has no result list that anybody sees, so this is where its failures become visible, and that it left Merchello's files out.
/// </summary>
public class MerchelloUSyncHealthCheck(
    IMerchelloUSyncService uSyncService,
    MerchelloUSyncImportStatus importStatus,
    IOptions<MerchelloUSyncOptions> options,
    ILogger<MerchelloUSyncHealthCheck> logger) : IHealthCheck
{
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "usync-store-configuration",
        Name = "uSync Store Configuration Files",
        Description = "Checks that Merchello's uSync files are complete and unchanged since the export, and that the last import succeeded.",
        Icon = "icon-infinity",
        SortOrder = 70
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var (failures, skipped) = await GetProblemsAsync(ct);
        var explanation = skipped.Count == 0 ? null : MerchelloUSyncSkippedImport.Explain(importStatus.SkippedStartupImport);
        var error = failures.Count switch
        {
            0 => null,
            1 => failures[0].Error,
            _ => $"{failures.Count} problems with Merchello's uSync files."
        };

        return new HealthCheckResult
        {
            Status = error != null ? HealthCheckStatus.Error : explanation != null ? HealthCheckStatus.Warning : HealthCheckStatus.Success,
            Summary = error == null && explanation == null
                ? "Merchello's uSync files have no problems."
                : string.Join(" ", new[] { error, explanation }.Where(x => x != null)),
            AffectedCount = failures.Count + skipped.Count
        };
    }

    public async Task<HealthCheckDetailPage> GetDetailPageAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var (failures, skipped) = await GetProblemsAsync(ct);
        var items = failures
            .Select(x => (x.FileName, Description: x.Error))
            .Concat(skipped.Select(x => (x.FileName, Description: (string?)
                $"Not imported at start-up. An import creates {x.Diff!.CreateCount} and updates {x.Diff.UpdateCount} item(s).")))
            .Select((x, index) => new HealthCheckDetailItem { Id = $"{index}-{x.FileName}", Name = x.FileName, Description = x.Description })
            .ToList();
        return new HealthCheckDetailPage
        {
            Items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalItems = items.Count,
            TotalPages = (int)Math.Ceiling((double)items.Count / pageSize)
        };
    }

    /// <summary>Returns what is wrong, and the good files that the start-up import left out and that still differ.</summary>
    private async Task<(List<MerchelloUSyncFileResult> Failures, List<MerchelloUSyncFileResult> Skipped)> GetProblemsAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled)
        {
            return ([], []);
        }

        List<MerchelloUSyncFileResult> files = [];
        try
        {
            files = (await uSyncService.ReportFromFolderAsync(ct: ct)).Files;
        }
        catch (MerchelloUSyncException ex)
        {
            files = ex.Summary.Files;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Merchello could not check its uSync files.");
            files.Add(new MerchelloUSyncFileResult
            {
                FileName = "uSync",
                Error = $"Merchello's uSync folder could not be checked ({ex.GetType().Name}). The Umbraco log has the details."
            });
        }

        var failures = files.Where(x => !x.Success).ToList();

        // The last import can fail for a reason that the files do not show, such as a database error.
        failures.AddRange(importStatus.LastFailures
            .Where(x => failures.All(y => y.Error != x.Error))
            .Select(x => new MerchelloUSyncFileResult
            {
                FileName = x.FileName,
                Error = $"The last import on this server failed: {x.Error} Import again in uSync when it is solved."
            })
            .ToList());

        return (failures, importStatus.SkippedStartupImport == MerchelloUSyncStartupImport.None
            ? []
            : files.Where(x => x.Success && x.HasChanges).ToList());
    }
}
