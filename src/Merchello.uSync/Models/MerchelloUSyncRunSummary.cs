using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.uSync.Models;

/// <summary>
/// Summary of a Merchello uSync folder export, report, or import run (P6.1).
/// </summary>
public class MerchelloUSyncRunSummary
{
    public string FolderPath { get; set; } = string.Empty;

    /// <summary>Number of stores that were exported, reported or imported. Files that failed are not counted.</summary>
    public int StoresProcessed { get; set; }

    public List<string> WrittenFiles { get; set; } = [];
    public List<ConfigSyncDiffResultDto> StoreDiffs { get; set; } = [];

    /// <summary>Result of every config file of a report or import run.</summary>
    public List<MerchelloUSyncFileResult> Files { get; set; } = [];
}
