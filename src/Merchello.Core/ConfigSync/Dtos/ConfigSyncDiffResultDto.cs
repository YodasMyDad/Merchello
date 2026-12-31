namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncDiffResultDto
{
    public bool DryRun { get; set; } = true;
    public int CreateCount { get; set; }
    public int UpdateCount { get; set; }
    public int UnchangedCount { get; set; }
    public List<string> Warnings { get; set; } = [];

    /// <summary>Why the import is refused. Empty when the import can run. An import with errors changes nothing.</summary>
    public List<string> Errors { get; set; } = [];

    public List<ConfigSyncDiffItemDto> Items { get; set; } = [];
}
