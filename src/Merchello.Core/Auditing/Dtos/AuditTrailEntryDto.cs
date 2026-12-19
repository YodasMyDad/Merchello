namespace Merchello.Core.Auditing.Dtos;

public class AuditTrailEntryDto : AuditTrailEntryListItemDto
{
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public List<FieldChangeDto> Changes { get; set; } = [];
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public Dictionary<string, object> ExtendedData { get; set; } = [];
}
