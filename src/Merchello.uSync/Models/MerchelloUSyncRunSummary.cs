using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.uSync.Models;

/// <summary>
/// Summary of a Merchello uSync folder export, report, or import run (P6.1).
/// </summary>
public class MerchelloUSyncRunSummary
{
    public string FolderPath { get; set; } = string.Empty;
    public int StoresProcessed { get; set; }
    public List<string> WrittenFiles { get; set; } = [];
    public List<ConfigSyncDiffResultDto> StoreDiffs { get; set; } = [];
}
