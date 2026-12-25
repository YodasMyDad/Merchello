namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncCustomOrderStatusDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#3544B1";
    public string MappedOrderStatus { get; set; } = "Pending";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public string? TriggerEmailTopic { get; set; }
    public string? TriggerWebhookTopic { get; set; }
}
