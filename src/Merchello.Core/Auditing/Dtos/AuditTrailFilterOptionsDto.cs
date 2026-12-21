namespace Merchello.Core.Auditing.Dtos;

public class AuditTrailFilterOptionsDto
{
    public List<string> EntityTypes { get; set; } = [];
    public List<string> Sources { get; set; } = [];
}
