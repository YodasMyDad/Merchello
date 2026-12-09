namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncDiffItemDto
{
    public string EntityType { get; set; } = string.Empty;
    public string EntityKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ChangeType { get; set; } = "Unchanged"; // Create | Update | Unchanged
    public string? Summary { get; set; }
}
