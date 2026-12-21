using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Services.Parameters;

public class AuditTrailExportParameters
{
    public ExportFormat Format { get; init; } = ExportFormat.Csv;
    public string? EntityType { get; init; }
    public Guid? EntityId { get; init; }
    public AuditAction? Action { get; init; }
    public Guid? UserId { get; init; }
    public string? Source { get; init; }
    public Guid? CorrelationId { get; init; }
    public string? SearchTerm { get; init; }
    public DateTime? FromDate { get; init; }
    public DateTime? ToDate { get; init; }
    public int MaxRows { get; init; } = 10_000;
}
