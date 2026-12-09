namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncDiffResultDto
{
    public bool DryRun { get; set; } = true;
    public int CreateCount { get; set; }
    public int UpdateCount { get; set; }
    public int UnchangedCount { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<ConfigSyncDiffItemDto> Items { get; set; } = [];
}
