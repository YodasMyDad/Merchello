using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Dtos;

public class AuditTrailExportRequestDto
{
    public ExportFormat Format { get; set; } = ExportFormat.Csv;
    public string? EntityType { get; set; }
    public Guid? EntityId { get; set; }
    public AuditAction? Action { get; set; }
    public Guid? UserId { get; set; }
    public string? Source { get; set; }
    public Guid? CorrelationId { get; set; }
    public string? SearchTerm { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}
